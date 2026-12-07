using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Transport;

namespace RelayLink.Server.Runtime;

public sealed class ProxyListenerService(ServerRuntime runtime, PendingConnectionRegistry pendingConnections, MetricsRegistry metrics, AuditService audit, ILogger<ProxyListenerService> logger) : BackgroundService
{
    private readonly SemaphoreSlim configurationLock = new(1, 1);
    private readonly Dictionary<string, ListenerBinding> bindings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> failedBindings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, ActiveProxyConnection> activeConnections = new();
    private readonly AdjustableConnectionLimit globalLimit = runtime.GlobalConnectionLimit;
    private readonly SemaphoreSlim globalPendingLimit = runtime.GlobalPendingLimit;
    private readonly SemaphoreSlim preAdmissionLimit = new(Math.Max(512, runtime.Configuration.Server.Limits.MaxConnections * 4));
    private long connectionTaskSequence;
    private int unexpectedListenerFailures;
    private int forcedAcceptFailures;
    private CancellationToken serviceStoppingToken;
    internal int UnexpectedListenerFailures => Volatile.Read(ref unexpectedListenerFailures);
    internal void FailNextAccepts(int count) => Volatile.Write(ref forcedAcceptFailures, count);

    public string GetListenerState(string clientId, ChannelConfiguration channel) =>
        channel.AuthorizedClientsOnly ? "peer-only"
        : !channel.Enabled ? "stopped"
        : failedBindings.TryGetValue($"{clientId}/{channel.ChannelId}", out var failed) && failed ? "failed"
        : "listening";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        serviceStoppingToken = stoppingToken;
        await ApplyConfigurationAsync(runtime.Configuration, stoppingToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
    }

    public async Task ApplyConfigurationAsync(LoadedConfiguration configuration, CancellationToken cancellationToken)
    {
        await configurationLock.WaitAsync(cancellationToken);
        try
        {
            var (previousConnectionLimits, previousPendingLimits) = runtime.SyncClientLimits(configuration.Clients.Values);
            foreach (var client in configuration.Clients.Values)
            {
                foreach (var channel in client.Channels) metrics.For(client.ClientId, channel.ChannelId);
            }
            var desired = configuration.Clients.Values.Where(client => client.Enabled).SelectMany(client => client.Channels.Where(channel => channel.Enabled && !channel.AuthorizedClientsOnly).Select(channel => new ListenerBinding(client, channel))).ToDictionary(binding => binding.Key, StringComparer.Ordinal);
            foreach (var existing in bindings.Values.Where(existing => existing.AcceptFailed && desired.ContainsKey(existing.Key)).ToArray())
                existing.Stop();
            var additions = desired.Values.Where(candidate => !bindings.TryGetValue(candidate.Key, out var existing) || !existing.HasSameListener(candidate) || existing.AcceptFailed).ToArray();
            var started = new List<ListenerBinding>();
            // A wildcard listener overlaps a loopback listener on the same port. Release only
            // listeners being replaced/removed; keep established connections alive.
            var retired = bindings.Values.Where(existing =>
                (!desired.TryGetValue(existing.Key, out var replacement) || !existing.HasSameListener(replacement)) &&
                additions.Any(candidate => EndpointsOverlap(existing.Channel, candidate.Channel))).ToArray();
            foreach (var binding in retired) binding.Stop();
            try { foreach (var binding in additions) { binding.Start(); started.Add(binding); } }
            catch (Exception exception)
            {
                foreach (var binding in started) binding.Stop();
                foreach (var binding in retired)
                {
                    var restored = new ListenerBinding(binding.Client, binding.Channel);
                    try
                    {
                        restored.Start();
                        bindings[binding.Key] = restored;
                        failedBindings[binding.Key] = false;
                        TrackAcceptLoop(restored);
                    }
                    catch (SocketException restoreException)
                    {
                        logger.LogCritical(restoreException, "Could not restore proxy listener for {ClientId}/{ChannelId}.", binding.Client.ClientId, binding.Channel.ChannelId);
                    }
                }
                runtime.RestoreClientLimits(previousConnectionLimits, previousPendingLimits);
                if (exception is SocketException) throw new ConfigurationException($"Unable to bind channel listener: {exception.Message}");
                throw;
            }

            foreach (var candidate in desired.Values)
            {
                if (bindings.TryGetValue(candidate.Key, out var existing) && existing.HasSameListener(candidate)) existing.Update(candidate.Client, candidate.Channel);
            }

            foreach (var binding in additions)
            {
                bindings.TryGetValue(binding.Key, out var replaced);
                bindings[binding.Key] = binding;
                failedBindings[binding.Key] = false;
                TrackAcceptLoop(binding);
                logger.LogInformation("Proxy listener started for {ClientId}/{ChannelId} at {Address}:{Port}.", binding.Client.ClientId, binding.Channel.ChannelId, binding.Channel.ListenAddress, binding.Channel.ListenPort);
                if (replaced is { Stopped: false }) replaced.Stop();
            }
            foreach (var obsolete in bindings.Values.Where(binding => !desired.ContainsKey(binding.Key)).ToArray())
            {
                bindings.Remove(obsolete.Key);
                failedBindings.TryRemove(obsolete.Key, out _);
                obsolete.Stop();
                logger.LogInformation("Proxy listener stopped for {ClientId}/{ChannelId}.", obsolete.Client.ClientId, obsolete.Channel.ChannelId);
            }
            runtime.IsReady = desired.Keys.All(key => bindings.TryGetValue(key, out var binding) && binding.IsHealthy);
        }
        finally { configurationLock.Release(); }
    }

    private static bool EndpointsOverlap(ChannelConfiguration first, ChannelConfiguration second)
    {
        if (first.TransportProtocol != second.TransportProtocol || first.ListenPort != second.ListenPort) return false;
        var left = IPAddress.Parse(first.ListenAddress);
        var right = IPAddress.Parse(second.ListenAddress);
        return left.AddressFamily == right.AddressFamily &&
            (left.Equals(right) || left.Equals(IPAddress.Any) || right.Equals(IPAddress.Any) ||
             left.Equals(IPAddress.IPv6Any) || right.Equals(IPAddress.IPv6Any));
    }

    private void TrackAcceptLoop(ListenerBinding binding)
    {
        var loop = AcceptLoopAsync(binding, serviceStoppingToken);
        binding.AttachAcceptLoop(loop);
        _ = ObserveAcceptLoopAsync(binding, loop);
    }

    private async Task ObserveAcceptLoopAsync(ListenerBinding binding, Task loop)
    {
        try
        {
            await loop;
            if (serviceStoppingToken.IsCancellationRequested || binding.Stopped) return;
            NoteAcceptLoopFailed(binding, null);
        }
        catch (Exception exception) when (serviceStoppingToken.IsCancellationRequested || binding.Stopped)
        {
            logger.LogDebug(exception, "Proxy listener for {ClientId}/{ChannelId} stopped.", binding.Client.ClientId, binding.Channel.ChannelId);
        }
        catch (Exception exception)
        {
            NoteAcceptLoopFailed(binding, exception);
        }
    }

    private void NoteAcceptLoopFailed(ListenerBinding binding, Exception? exception)
    {
        binding.MarkAcceptFailed();
        failedBindings[binding.Key] = true;
        Interlocked.Increment(ref unexpectedListenerFailures);
        logger.LogError(exception, "Proxy listener for {ClientId}/{ChannelId} stopped unexpectedly.", binding.Client.ClientId, binding.Channel.ChannelId);
        runtime.IsReady = false;
    }

    private bool ConsumeForcedAcceptFailure()
    {
        while (true)
        {
            var current = Volatile.Read(ref forcedAcceptFailures);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref forcedAcceptFailures, current - 1, current) == current) return true;
        }
    }

    internal TcpListener? ActiveTcpListener(string clientId, string channelId) =>
        bindings.TryGetValue($"{clientId}/{channelId}", out var binding) ? binding.Listener : null;

    private async Task AcceptLoopAsync(ListenerBinding binding, CancellationToken cancellationToken)
    {
        if (binding.UdpListener is { } udp)
        {
            await udp.RunAsync(binding.Channel.MaxConnections, source =>
                runtime.Sessions.TryGet(binding.Client.ClientId, out var session) && session is { IsReady: true } &&
                SecurityGroupMatcher.IsAllowed(binding.Channel, runtime.Configuration.Server, source.Address),
                datagram => TrackDatagramAsync(datagram, binding, cancellationToken), cancellationToken,
                exception => logger.LogError(exception, "UDP session handler failed for {ClientId}/{ChannelId}.", binding.Client.ClientId, binding.Channel.ChannelId),
                () => metrics.For(binding.Client.ClientId, binding.Channel.ChannelId).DatagramDropped());
            return;
        }
        var socketFailures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested && !binding.Stopped)
            {
                Socket caller;
                try
                {
                    if (ConsumeForcedAcceptFailure()) throw new SocketException((int)SocketError.ConnectionReset);
                    caller = await binding.Listener!.AcceptSocketAsync(cancellationToken);
                }
                catch (SocketException exception) when (!binding.Stopped && !cancellationToken.IsCancellationRequested && socketFailures < 3)
                {
                    socketFailures++;
                    logger.LogWarning(exception, "Proxy accept failed for {ClientId}/{ChannelId}; retry {Attempt} of 3.", binding.Client.ClientId, binding.Channel.ChannelId, socketFailures);
                    await Task.Delay(TimeSpan.FromMilliseconds(200L * socketFailures), cancellationToken);
                    continue;
                }
                socketFailures = 0;
                caller.NoDelay = true;
                TrackConnection(caller, binding, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (binding.Stopped || cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (binding.Stopped || cancellationToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ListenerBinding[] snapshot;
        await configurationLock.WaitAsync(cancellationToken);
        try
        {
            snapshot = bindings.Values.ToArray();
            foreach (var binding in snapshot) binding.Stop();
            failedBindings.Clear();
        }
        finally { configurationLock.Release(); }
        var active = activeConnections.Values.Select(connection => connection.Task).OfType<Task>().ToArray();
        if (active.Length > 0) await Task.WhenAny(Task.WhenAll(active), Task.Delay(TimeSpan.FromSeconds(30), cancellationToken));
        await base.StopAsync(cancellationToken);
    }

    public void RevokeChangedConnections(ClientConfiguration previous, ClientConfiguration updated)
    {
        foreach (var connection in activeConnections.Values)
        {
            if (connection.ClientId != previous.ClientId) continue;
            var current = updated.Channels.SingleOrDefault(channel => channel.ChannelId == connection.Channel.ChannelId);
            if (!connection.Channel.HasSameRuntimeSettings(current)) connection.Revoke();
        }
    }

    public void RevokeClientConnections(string clientId)
    {
        foreach (var connection in activeConnections.Values)
            if (connection.ClientId == clientId) connection.Revoke();
    }

    public ConnectionStatus[] ListConnections(string clientId, string channelId) => activeConnections.Values
        .Where(connection => connection.ClientId == clientId && connection.Channel.ChannelId == channelId && !connection.IsRevoked)
        .Select(connection => connection.Snapshot()).ToArray();

    public bool TryDisconnect(string clientId, string channelId, Guid connectionId)
    {
        var connection = activeConnections.Values.FirstOrDefault(connection => connection.ConnectionId == connectionId &&
            connection.ClientId == clientId && connection.Channel.ChannelId == channelId && !connection.IsRevoked);
        if (connection is null) return false;
        connection.Revoke("admin_disconnected");
        return true;
    }

    internal AdjustableConnectionLimit ClientConnectionLimit(string clientId) => runtime.ClientConnectionLimits[clientId];
    internal AdjustableConnectionLimit ClientPendingLimit(string clientId) => runtime.ClientPendingLimits[clientId];

    public void RevokeSecurityGroupConnections(string groupId, ServerConfiguration server)
    {
        foreach (var connection in activeConnections.Values)
            if (connection.Channel.SecurityGroupId == groupId && connection.SourceAddress is { } source &&
                !SecurityGroupMatcher.IsAllowed(connection.Channel, server, source)) connection.Revoke();
    }

    private async Task TrackDatagramAsync(DatagramSession datagram, ListenerBinding binding, CancellationToken token)
    {
        var id = Interlocked.Increment(ref connectionTaskSequence);
        using var connection = new ActiveProxyConnection(binding.Client.ClientId, binding.Channel, datagram.Source);
        activeConnections[id] = connection;
        try
        {
            connection.Task = HandleCallerAsync(null, binding, connection, token, datagram);
            await connection.Task;
        }
        finally { activeConnections.TryRemove(id, out _); }
    }

    private void TrackConnection(Socket caller, ListenerBinding binding, CancellationToken stoppingToken)
    {
        if (!preAdmissionLimit.Wait(0))
        {
            caller.Dispose();
            return;
        }
        var id = Interlocked.Increment(ref connectionTaskSequence);
        var connection = new ActiveProxyConnection(binding.Client.ClientId, binding.Channel, caller.RemoteEndPoint as IPEndPoint);
        activeConnections[id] = connection;
        connection.Task = HandleCallerAsync(caller, binding, connection, stoppingToken, preAdmissionHeld: true);
        _ = connection.Task.ContinueWith(completed =>
        {
            activeConnections.TryRemove(id, out ActiveProxyConnection? removed);
            connection.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task HandleCallerAsync(Socket? caller, ListenerBinding binding, ActiveProxyConnection connection, CancellationToken stoppingToken, DatagramSession? datagram = null, bool preAdmissionHeld = false)
    {
        using var connectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, connection.RevocationToken, datagram?.Token ?? CancellationToken.None);
        var cancellationToken = connectionCancellation.Token;
        var globalHeld = false; var clientHeld = false; var channelHeld = false; var globalPendingHeld = false; var clientPendingHeld = false;
        PendingConnection? pending = null; var relaying = false; var auditOpened = false; var relayCompletedNormally = false;
        var callerOwned = caller is not null;
        var started = Stopwatch.GetTimestamp();
        var phase = "accepted";
        var outcome = "rejected";
        long toAgentBytes = 0, toCallerBytes = 0;
        var lastToAgent = started;
        var lastToCaller = started;
        var client = binding.Client; var channel = connection.Channel;
        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["clientId"] = client.ClientId, ["channelId"] = channel.ChannelId });
        try
        {
            var channelMetrics = metrics.For(client.ClientId, channel.ChannelId);
            channelMetrics.Accepted();
            if (!runtime.Configuration.Clients.TryGetValue(client.ClientId, out var currentClient) || !currentClient.Enabled ||
                currentClient.Channels.SingleOrDefault(current => current.ChannelId == channel.ChannelId) is not { Enabled: true, AuthorizedClientsOnly: false } currentChannel)
            { outcome = "channel_unavailable"; return; }
            if (connection.SourceAddress is not { } source || !SecurityGroupMatcher.IsAllowed(currentChannel, runtime.Configuration.Server, source))
            { outcome = "security_group_denied"; return; }
            if (!runtime.Sessions.TryGet(client.ClientId, out var session) || session is not { IsReady: true }) { outcome = "agent_offline"; return; }
            if (channel.TransportProtocol == "udp" && session.ProtocolVersion < 4) { outcome = "udp_not_supported"; return; }
            if (channel.ApplicationProtocol == "http" && !session.IsHttpReady(channel)) { outcome = "http_unavailable"; return; }
            cancellationToken.ThrowIfCancellationRequested();
            globalHeld = globalLimit.TryAcquire(); if (!globalHeld) { return; }
            cancellationToken.ThrowIfCancellationRequested();
            clientHeld = runtime.ClientConnectionLimits[client.ClientId].TryAcquire(); if (!clientHeld) { return; }
            channelHeld = await binding.ChannelLimit.WaitAsync(0, cancellationToken); if (!channelHeld) { return; }
            globalPendingHeld = await globalPendingLimit.WaitAsync(0, cancellationToken); if (!globalPendingHeld) { return; }
            cancellationToken.ThrowIfCancellationRequested();
            clientPendingHeld = runtime.ClientPendingLimits[client.ClientId].TryAcquire(); if (!clientPendingHeld) { return; }
            pending = pendingConnections.Create(session, channel, caller, TimeSpan.FromSeconds(runtime.Configuration.Server.Limits.OpenTimeoutSeconds), connection.ConnectionId);
            callerOwned = false;
            phase = "open_sent";
            logger.LogInformation("Proxy {ConnectionId} opened for {ClientId}/{ChannelId}.", pending.ConnectionId, client.ClientId, channel.ChannelId);
            await session.SendAsync(new Frame(FrameType.Open, JsonProtocolSerializer.Serialize(new OpenMessage(session.SessionId, pending.ConnectionId, channel.ChannelId, session.ConfigVersion, pending.Token, runtime.Configuration.Server.Limits.OpenTimeoutSeconds * 1000, channel.ApplicationProtocol == "http" ? new HttpIngressContext("public", channel.Http!.PublicEntryScheme, connection.SourceAddress?.ToString(), PolicyHash: HttpProxyPolicy.Hash(ConfigurationSnapshotFactory.ToHttpSnapshot(channel))) : null), session.ProtocolVersion)), cancellationToken);
            using var openTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.LifetimeToken);
            openTimeout.CancelAfter(TimeSpan.FromSeconds(runtime.Configuration.Server.Limits.OpenTimeoutSeconds));
            var tunnel = await pending.WaitForTunnelAsync(openTimeout.Token);
            phase = "data_bound";
            logger.LogInformation("Proxy {ConnectionId} data bound after {ElapsedMs} ms.", pending.ConnectionId, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            var targetConnectMs = await pending.WaitForTargetReadyAsync(openTimeout.Token);
            phase = "target_ready";
            logger.LogInformation("Proxy {ConnectionId} target ready after {ElapsedMs} ms; target connect {TargetConnectMs} ms.", pending.ConnectionId, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, targetConnectMs);
            await audit.RecordAsync(new AuditEvent("proxy_connection_opened", "success")
            { ConnectionId = connection.ConnectionId, SessionId = session.SessionId, ClientId = client.ClientId, ChannelId = channel.ChannelId, RemoteIp = connection.SourceAddress?.ToString() }, openTimeout.Token);
            auditOpened = true;
            await session.SendAsync(new Frame(FrameType.Start, JsonProtocolSerializer.Serialize(new StartMessage(pending.ConnectionId))), openTimeout.Token);
            globalPendingLimit.Release(); globalPendingHeld = false; runtime.ClientPendingLimits[client.ClientId].Release(); clientPendingHeld = false;
            if (preAdmissionHeld) { preAdmissionLimit.Release(); preAdmissionHeld = false; }
            channelMetrics.Opened(); relaying = true; connection.MarkRelaying(); phase = "relaying";
            logger.LogInformation("Proxy {ConnectionId} relay started after {ElapsedMs} ms.", pending.ConnectionId, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.LifetimeToken);
            using var progressCancellation = new CancellationTokenSource();
            var writeTimeout = TimeSpan.FromSeconds(runtime.Configuration.Server.Limits.BlockedWriteTimeoutSeconds);
            var progress = ReportProgressAsync(pending.ConnectionId, started,
                () => (Interlocked.Read(ref toAgentBytes), Interlocked.Read(ref toCallerBytes), Interlocked.Read(ref lastToAgent), Interlocked.Read(ref lastToCaller)),
                progressCancellation.Token);
            try
            {
                if (datagram is not null)
                {
                    await datagram.RelayAsync(tunnel.Stream, channel.UdpIdleTimeoutSeconds, relayCancellation.Token,
                        count => { channelMetrics.AddToTarget(count); connection.AddToTarget(count); Interlocked.Add(ref toAgentBytes, count); Interlocked.Exchange(ref lastToAgent, Stopwatch.GetTimestamp()); },
                        count => { channelMetrics.AddToCaller(count); connection.AddToCaller(count); Interlocked.Add(ref toCallerBytes, count); Interlocked.Exchange(ref lastToCaller, Stopwatch.GetTimestamp()); },
                        runtime.Configuration.Server.Limits.BlockedWriteTimeoutSeconds);
                }
                else
                {
                    using var idle = new RelayIdleWatch(TimeSpan.FromSeconds(runtime.Configuration.Server.Limits.TcpIdleTimeoutSeconds), relayCancellation.Token);
                    TcpKeepAlive.Enable(caller!);
                    TcpKeepAlive.Enable(tunnel.Socket);
                    var toAgent = CopyDirectionAsync(pending.ConnectionId, "caller_to_agent", caller!, tunnel.Socket, idle.Token,
                        count => { channelMetrics.AddToTarget(count); connection.AddToTarget(count); Interlocked.Add(ref toAgentBytes, count); Interlocked.Exchange(ref lastToAgent, Stopwatch.GetTimestamp()); idle.Touch(); }, writeTimeout);
                    var toCaller = CopyDirectionAsync(pending.ConnectionId, "agent_to_caller", tunnel.Socket, caller!, idle.Token,
                        count => { channelMetrics.AddToCaller(count); connection.AddToCaller(count); Interlocked.Add(ref toCallerBytes, count); Interlocked.Exchange(ref lastToCaller, Stopwatch.GetTimestamp()); idle.Touch(); }, writeTimeout);
                    await RelayPump.CompleteBidirectionalAsync(toAgent, toCaller, () => { relayCancellation.Cancel(); caller?.Dispose(); tunnel.Socket.Dispose(); }, TimeSpan.FromSeconds(runtime.Configuration.Server.Limits.HalfCloseDrainTimeoutSeconds));
                }
                relayCompletedNormally = true;
                outcome = "completed";
            }
            finally { progressCancellation.Cancel(); await progress; }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { outcome = connection.RevocationReason ?? "service_stopping"; }
        catch (Exception exception)
        {
            outcome = exception switch
            {
                AuditUnavailableException => "audit_unavailable",
                TimeoutException => "timeout",
                OperationCanceledException => "cancelled",
                _ => "transport_error"
            };
            logger.LogWarning(exception, "Proxy {ConnectionId} failed in {Phase} for {ClientId}/{ChannelId}.", pending?.ConnectionId, phase, client.ClientId, channel.ChannelId);
        }
        finally
        {
            if (connection.RevocationReason is { } revokedReason) outcome = revokedReason;
            if (pending is not null)
                logger.LogInformation("Proxy {ConnectionId} ended: {Outcome}, phase {Phase}, to agent {ToAgentBytes} bytes, to caller {ToCallerBytes} bytes, elapsed {ElapsedMs} ms, idle {IdleAgentMs}/{IdleCallerMs} ms.",
                    pending.ConnectionId, outcome, phase, Interlocked.Read(ref toAgentBytes), Interlocked.Read(ref toCallerBytes),
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    (long)Stopwatch.GetElapsedTime(Interlocked.Read(ref lastToAgent)).TotalMilliseconds,
                    (long)Stopwatch.GetElapsedTime(Interlocked.Read(ref lastToCaller)).TotalMilliseconds);
            if (callerOwned) caller?.Dispose();
            if (pending is not null) { pending.Complete(); pendingConnections.Remove(pending); }
            var channelMetrics = metrics.For(client.ClientId, channel.ChannelId);
            if (relaying) channelMetrics.Closed(relayCompletedNormally); else channelMetrics.OpenFailed();
            if (preAdmissionHeld) preAdmissionLimit.Release();
            if (channelHeld) binding.ChannelLimit.Release(); if (clientHeld) runtime.ClientConnectionLimits[client.ClientId].Release(); if (globalHeld) globalLimit.Release(); if (clientPendingHeld) runtime.ClientPendingLimits[client.ClientId].Release(); if (globalPendingHeld) globalPendingLimit.Release();
            try
            {
                await audit.RecordAsync(new AuditEvent(auditOpened ? "proxy_connection_closed" : "proxy_connection_rejected", relaying && relayCompletedNormally ? "completed" : "aborted")
                {
                    ReasonCode = outcome, ConnectionId = connection.ConnectionId, ClientId = client.ClientId,
                    ChannelId = channel.ChannelId, RemoteIp = connection.SourceAddress?.ToString(),
                    DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    BytesToTarget = Interlocked.Read(ref toAgentBytes), BytesToCaller = Interlocked.Read(ref toCallerBytes)
                }, CancellationToken.None);
            }
            catch (AuditUnavailableException) when (!auditOpened) { /* Rejection throttling/storage already logged. */ }
            catch (Exception exception) { logger.LogError(exception, "Could not persist proxy termination audit for {ConnectionId}.", connection.ConnectionId); }
        }
    }

    private async Task ReportProgressAsync(Guid connectionId, long started,
        Func<(long ToAgentBytes, long ToCallerBytes, long LastToAgent, long LastToCaller)> snapshot, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var (toAgent, toCaller, lastToAgent, lastToCaller) = snapshot();
                logger.LogInformation("Proxy {ConnectionId} progress: to agent {ToAgentBytes} bytes, to caller {ToCallerBytes} bytes, elapsed {ElapsedMs} ms, idle {IdleAgentMs}/{IdleCallerMs} ms.",
                    connectionId, toAgent, toCaller, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    (long)Stopwatch.GetElapsedTime(lastToAgent).TotalMilliseconds,
                    (long)Stopwatch.GetElapsedTime(lastToCaller).TotalMilliseconds);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task CopyDirectionAsync(Guid connectionId, string direction, Socket source, Socket destination,
        CancellationToken cancellationToken, Action<int> bytesWritten, TimeSpan writeTimeout)
    {
        try
        {
            await RelayPump.CopySocketToSocketAsync(source, destination, cancellationToken, bytesWritten, writeTimeout);
            logger.LogInformation("Proxy {ConnectionId} direction {Direction} reached EOF and propagated half-close.", connectionId, direction);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Proxy {ConnectionId} direction {Direction} cancelled.", connectionId, direction);
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Proxy {ConnectionId} direction {Direction} failed.", connectionId, direction);
            throw;
        }
    }

    private sealed class ListenerBinding(ClientConfiguration client, ChannelConfiguration channel)
    {
        public string Key => $"{Client.ClientId}/{Channel.ChannelId}";
        public ClientConfiguration Client { get; private set; } = client;
        public ChannelConfiguration Channel { get; private set; } = channel;
        public TcpListener? Listener { get; } = channel.TransportProtocol == "tcp" ? new(channel.ListenEndPoint) : null;
        public DatagramListener? UdpListener { get; private set; }
        public SemaphoreSlim ChannelLimit { get; } = new(channel.MaxConnections);
        public bool Stopped { get; private set; }
        private int acceptFailed;
        private Task? acceptLoop;
        public bool AcceptFailed => Volatile.Read(ref acceptFailed) == 1;
        public bool IsHealthy => !Stopped && !AcceptFailed && Volatile.Read(ref acceptLoop) is { IsCompleted: false };
        public void MarkAcceptFailed() => Volatile.Write(ref acceptFailed, 1);
        public void AttachAcceptLoop(Task loop) => Volatile.Write(ref acceptLoop, loop);
        public void Start()
        {
            if (Channel.TransportProtocol == "tcp") Listener!.Start();
            else
            {
                var socket = new UdpClient(Channel.ListenEndPoint.AddressFamily);
                try { socket.Client.ExclusiveAddressUse = true; socket.Client.Bind(Channel.ListenEndPoint); UdpListener = new(socket); }
                catch { socket.Dispose(); throw; }
            }
        }
        public void Stop() { Stopped = true; Listener?.Stop(); UdpListener?.Stop(); }
        public bool HasSameListener(ListenerBinding other) => Channel.ListenAddress == other.Channel.ListenAddress && Channel.ListenPort == other.Channel.ListenPort && Channel.TransportProtocol == other.Channel.TransportProtocol && Channel.MaxConnections == other.Channel.MaxConnections;
        public void Update(ClientConfiguration client, ChannelConfiguration channel) { Client = client; Channel = channel; }
    }

    private sealed class ActiveProxyConnection(string clientId, ChannelConfiguration channel, IPEndPoint? sourceEndPoint) : IDisposable
    {
        private readonly CancellationTokenSource revocation = new();
        private int revoked;
        private int relaying;
        private long bytesToTarget;
        private long bytesToCaller;
        private string? revocationReason;
        public Guid ConnectionId { get; } = Guid.NewGuid();
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public string ClientId { get; } = clientId;
        public ChannelConfiguration Channel { get; } = channel;
        public IPAddress? SourceAddress { get; } = sourceEndPoint?.Address;
        public string Source { get; } = sourceEndPoint?.ToString() ?? "unknown";
        public Task? Task { get; set; }
        public CancellationToken RevocationToken => revocation.Token;
        public bool IsRevoked => Volatile.Read(ref revoked) == 1;
        public string? RevocationReason => Volatile.Read(ref revocationReason);
        public void MarkRelaying() => Volatile.Write(ref relaying, 1);
        public void AddToTarget(int count) => Interlocked.Add(ref bytesToTarget, count);
        public void AddToCaller(int count) => Interlocked.Add(ref bytesToCaller, count);
        public ConnectionStatus Snapshot() => new(ConnectionId, "proxy", Volatile.Read(ref relaying) == 1 ? "relaying" : "connecting", Source, StartedAtUtc, Interlocked.Read(ref bytesToTarget), Interlocked.Read(ref bytesToCaller));
        public void Revoke(string reason = "configuration_changed")
        {
            if (Interlocked.Exchange(ref revoked, 1) == 1) return;
            Volatile.Write(ref revocationReason, reason);
            try { revocation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        public void Dispose() => revocation.Dispose();
    }
}
