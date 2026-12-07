using System.Collections.Concurrent;
using System.Diagnostics;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Transport;

namespace RelayLink.Server.Runtime;

public sealed class SessionRegistry
{
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);

    public bool TryRegister(ClientConfiguration client, out Session session)
    {
        session = new Session(Guid.NewGuid(), client.ClientId, DateTimeOffset.UtcNow);
        if (sessions.TryAdd(client.ClientId, session)) return true;
        session.Abandon();
        return false;
    }

    public bool Remove(string clientId, Guid sessionId)
    {
        if (!sessions.TryGetValue(clientId, out var current) || current.SessionId != sessionId ||
            !sessions.TryRemove(new KeyValuePair<string, Session>(clientId, current))) return false;
        current.Close();
        return true;
    }
    public bool TryGet(string clientId, out Session? session) => sessions.TryGetValue(clientId, out session);
    public int Count => sessions.Count;
    public IReadOnlyList<Session> Snapshot() => sessions.Values.ToArray();
}

public sealed class Session(Guid sessionId, string clientId, DateTimeOffset connectedAtUtc)
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim configUpdateLock = new(1, 1);
    private HeartbeatSnapshot heartbeat = new(connectedAtUtc, null);
    private int ready;
    private int handshakeCompleted;
    public CancellationToken LifetimeToken => lifetime.Token;
    public bool IsReady => Volatile.Read(ref ready) == 1 && !lifetime.IsCancellationRequested;
    internal bool HasCompletedHandshake => Volatile.Read(ref handshakeCompleted) == 1;
    public void MarkReady() { Volatile.Write(ref handshakeCompleted, 1); Volatile.Write(ref ready, 1); }
    public void Close() { Volatile.Write(ref ready, 0); lifetime.Cancel(); }
    public Guid SessionId { get; } = sessionId;
    public string ClientId { get; } = clientId;
    public DateTimeOffset ConnectedAtUtc { get; } = connectedAtUtc;
    public HeartbeatSnapshot Heartbeat => Volatile.Read(ref heartbeat);
    public DateTimeOffset LastHeartbeatUtc => Heartbeat.Utc;
    public TimeSpan? LastHeartbeatRtt => Heartbeat.Rtt;
    public string? AgentVersion { get; set; }
    public bool UpdateCapability { get; internal set; }
    public bool LegacyUnversioned { get; internal set; }
    public AgentPlatformDescriptor? AgentPlatform { get; internal set; }
    private readonly object updateGate = new();
    private UpdatePreparation? preparingUpdate;
    private int checkingUpdate;
    private int activePreparationTasks;
    private int updateBusyReplies;

    internal UpdatePreparation? TryBeginUpdatePreparation(Guid requestId, out bool duplicate)
    {
        lock (updateGate)
        {
            duplicate = preparingUpdate?.RequestId == requestId;
            if (preparingUpdate is not null || activePreparationTasks == 2) return null;
            activePreparationTasks++;
            return preparingUpdate = new(requestId, LifetimeToken);
        }
    }

    internal int ActivePreparationCount { get { lock (updateGate) return activePreparationTasks; } }

    internal void CancelUpdatePreparation(Guid requestId)
    {
        lock (updateGate)
        {
            if (preparingUpdate is not { } current || current.RequestId != requestId) return;
            current.MarkCancelled();
            preparingUpdate = null;
            current.Cancelling = current.Cancellation.CancelAsync();
        }
    }

    internal bool IsPreparationActive(UpdatePreparation request)
    {
        lock (updateGate) return ReferenceEquals(preparingUpdate, request) && !request.IsCancelled;
    }

    internal bool TryBeginUpdateBusyReply()
    {
        lock (updateGate)
        {
            if (updateBusyReplies == 2) return false;
            updateBusyReplies++;
            return true;
        }
    }

    internal void EndUpdateBusyReply()
    {
        lock (updateGate) updateBusyReplies--;
    }

    internal async Task EndUpdatePreparationAsync(UpdatePreparation request)
    {
        lock (updateGate)
            if (ReferenceEquals(preparingUpdate, request)) preparingUpdate = null;
        try { await request.Cancelling; }
        finally
        {
            request.Cancellation.Dispose();
            lock (updateGate) activePreparationTasks--;
        }
    }

    internal sealed class UpdatePreparation
    {
        internal UpdatePreparation(Guid requestId, CancellationToken lifetime)
        {
            RequestId = requestId;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Token = Cancellation.Token;
        }
        private int cancelled;
        internal Guid RequestId { get; }
        internal bool IsCancelled => Volatile.Read(ref cancelled) != 0;
        internal void MarkCancelled() => Volatile.Write(ref cancelled, 1);
        internal CancellationTokenSource Cancellation { get; }
        internal CancellationToken Token { get; }
        internal Task Cancelling { get; set; } = Task.CompletedTask;
    }
    internal bool TryBeginUpdateCheck() => Interlocked.CompareExchange(ref checkingUpdate, 1, 0) == 0;
    internal void EndUpdateCheck() => Volatile.Write(ref checkingUpdate, 0);
    public byte ProtocolVersion { get; set; } = ProtocolConstants.Version;
    public bool RelayControlReady { get; internal set; }
    public bool PeerDirectLeaseAckReady { get; internal set; }
    public bool DirectAuthV2 { get; internal set; }
    public System.Net.IPAddress? ControlRemoteIp { get; internal set; }
    public bool PeerRoutingPolicySupported { get; internal set; }
    public bool PeerDirectQuicReady { get; internal set; }
    public bool PeerDirectPlainTcpReady { get; internal set; }
    public bool MappingEncryptionStatus { get; internal set; }
    private FrameWriter? ControlWriter { get; set; }
    private long expectedPongSequence;
    private long pingTimestamp;
    private string configVersion = string.Empty;
    private const int MaximumPendingConfigurations = 32;
    private readonly object configAckLock = new();
    private readonly Queue<string> pendingConfigVersions = new();
    private string queuedConfigVersion = string.Empty;
    public string ConfigVersionPendingOrCurrent
    {
        get
        {
            lock (configAckLock) return pendingConfigVersions.Count == 0 ? ConfigVersion : queuedConfigVersion;
        }
    }
    private IReadOnlyList<HttpChannelStatus> httpStates = [];
    public IReadOnlyList<HttpChannelStatus> HttpStates => Volatile.Read(ref httpStates);
    public void SetHttpStates(IReadOnlyList<HttpChannelStatus> states) => Volatile.Write(ref httpStates, states.ToArray());
    public bool IsHttpReady(ChannelConfiguration channel) => ProtocolVersion >= 5 && HttpStates.Any(state => state.ChannelId == channel.ChannelId && state.State == "ready" && state.PolicyHash == HttpProxyPolicy.Hash(ConfigurationSnapshotFactory.ToHttpSnapshot(channel)));
    private IReadOnlyList<PeerMappingAddress> peerAddresses = [];

    public void AttachControlWriter(FrameWriter writer) => ControlWriter = writer;
    public string ConfigVersion => Volatile.Read(ref configVersion);
    public void SetConfigVersion(string version)
    {
        Volatile.Write(ref peerAddresses, []);
        Volatile.Write(ref httpStates, []);
        Volatile.Write(ref configVersion, version);
    }
    public IReadOnlyList<PeerMappingAddress> PeerAddresses => Volatile.Read(ref peerAddresses);
    public void SetPeerAddresses(IReadOnlyList<PeerMappingAddress> addresses) => Volatile.Write(ref peerAddresses, addresses.ToArray());
    public async ValueTask SendConfigurationUpdateAsync(ClientConfigSnapshot snapshot, string version, CancellationToken cancellationToken)
    {
        await configUpdateLock.WaitAsync(cancellationToken);
        var queued = false;
        try
        {
            lock (configAckLock)
            {
                if (lifetime.IsCancellationRequested)
                    throw new InvalidOperationException("Control session is closed.");
                if (pendingConfigVersions.Count >= MaximumPendingConfigurations)
                    throw new ProtocolException("Too many unacknowledged configuration updates.");
                pendingConfigVersions.Enqueue(version);
                queuedConfigVersion = version;
                queued = true;
            }

            try
            {
                await SendAsync(new Frame(FrameType.ConfigUpdate, JsonProtocolSerializer.Serialize(new ConfigUpdateMessage(SessionId, version, snapshot), ProtocolVersion)), cancellationToken);
            }
            catch (FrameWriteException)
            {
                if (queued) RollbackPending(version);
                Close();
                throw;
            }
            catch
            {
                if (queued) RollbackPending(version);
                throw;
            }
        }
        finally { configUpdateLock.Release(); }
    }

    private void RollbackPending(string version)
    {
        lock (configAckLock)
        {
            if (pendingConfigVersions.Count == 0) return;
            var pending = pendingConfigVersions.ToArray();
            if (!string.Equals(pending[^1], version, StringComparison.Ordinal)) return;
            pendingConfigVersions.Clear();
            for (var index = 0; index < pending.Length - 1; index++) pendingConfigVersions.Enqueue(pending[index]);
            queuedConfigVersion = pending.Length > 1 ? pending[^2] : configVersion;
        }
    }
    public void ConfirmConfiguration(string version)
    {
        lock (configAckLock)
        {
            if (!pendingConfigVersions.TryPeek(out var expected) || !string.Equals(expected, version, StringComparison.Ordinal))
                throw new ProtocolException("Unexpected configuration acknowledgement.");
            pendingConfigVersions.Dequeue();
            SetConfigVersion(version);
        }
    }

    public void MarkPing(long sequence, long timestamp)
    {
        Interlocked.Exchange(ref pingTimestamp, timestamp);
        Interlocked.Exchange(ref expectedPongSequence, sequence);
    }

    public void TryMarkPong(long sequence, long timestamp)
    {
        if (sequence != Interlocked.Read(ref expectedPongSequence)) return;
        PublishHeartbeat(DateTimeOffset.UtcNow, Stopwatch.GetElapsedTime(Interlocked.Read(ref pingTimestamp), timestamp));
    }

    internal void PublishHeartbeat(DateTimeOffset utc, TimeSpan? rtt) =>
        Volatile.Write(ref heartbeat, new HeartbeatSnapshot(utc, rtt));

    public void Abandon()
    {
        Close();
        lifetime.Dispose();
        configUpdateLock.Dispose();
    }

    public ValueTask SendAsync(Frame frame, CancellationToken cancellationToken) => SendAsync(frame, cancellationToken, false);
    internal ValueTask SendPeerControlAsync(Frame frame, CancellationToken cancellationToken) => SendAsync(frame, cancellationToken, true);

    internal ValueTask SendPeerControlDrainedAsync(Frame frame, CancellationToken cancellationToken) =>
        SendAsync(frame, cancellationToken, peerControl: true, drainOnCancellation: true);

    internal ValueTask SendUpdatePreparationAsync(Frame frame, CancellationToken cancellationToken) =>
        SendPeerControlDrainedAsync(frame, cancellationToken);

    private async ValueTask SendAsync(Frame frame, CancellationToken cancellationToken, bool peerControl, bool drainOnCancellation = false)
    {
        var writer = ControlWriter ?? throw new InvalidOperationException("Control writer is not available.");
        try
        {
            if (drainOnCancellation) await writer.WriteControlDrainedAsync(frame, cancellationToken, LifetimeToken);
            else if (peerControl) await writer.WriteControlAsync(frame, cancellationToken, LifetimeToken);
            else await writer.WriteAsync(frame, cancellationToken);
        }
        catch (FrameWriteException)
        {
            Close();
            throw;
        }
    }
}

public sealed record HeartbeatSnapshot(DateTimeOffset Utc, TimeSpan? Rtt);
