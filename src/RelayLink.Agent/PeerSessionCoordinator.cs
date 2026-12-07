using System.Collections.Concurrent;
using System.Diagnostics;
using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using RelayLink.Protocol;
using RelayLink.Transport;

namespace RelayLink.Agent;

internal sealed class PeerSessionCoordinator(
    AgentConfiguration agent,
    AgentIdentity identity,
    Guid sessionId,
    FrameWriter controlWriter,
    ILogger logger,
    AgentConnectionQuota quota,
    CancellationToken sessionToken,
    HttpProxyRuntime? httpProxy = null,
    TimeSpan? halfCloseDrainTimeout = null,
    TimeSpan? tcpIdleTimeout = null,
    bool relayControlReady = false,
    bool directQuicReady = false,
    bool directPlainTcpReady = false,
    PeerDirectPolicySnapshot? serverDirectPolicy = null,
    ISuspendAwareClock? directClock = null,
    IPAddress? controlRemoteIp = null,
    PeerProbeBudgetTracker? existingProbeBudget = null,
    AgentStatus? status = null) : IAsyncDisposable
{
    internal sealed class CallerRequestSlot
    {
        public bool Removed;
        public PeerDirectAgentAttempt? Attempt;
        public readonly TaskCompletionSource<object> InitialResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<PeerOpenGrantedMessage> FallbackGrant = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, CallerRequestSlot> requests = new();
    private readonly ConcurrentDictionary<Guid, PeerRelayConfirmation> relayConfirmations = new();
    private readonly ConcurrentDictionary<Guid, PeerDirectAgentAttempt> directAttempts = new();
    private readonly ISuspendAwareClock clock = directClock ?? SystemSuspendAwareClock.Shared;
    private readonly PeerProbeBudgetTracker probeBudget = existingProbeBudget ?? new(
        serverDirectPolicy?.MaxProbesPerMinutePerPeer ?? 60,
        serverDirectPolicy?.MaxConcurrentProbesPerPeer ?? 8,
        serverDirectPolicy?.MaxProbesPerMinutePerDestIp ?? 30,
        serverDirectPolicy?.MaxConcurrentProbesPerDestIp ?? 4,
        (directClock ?? SystemSuspendAwareClock.Shared).IsSupported
            ? () => (directClock ?? SystemSuspendAwareClock.Shared).NowMilliseconds()
            : null);
    private readonly Dictionary<string, LocalBinding> listeners = new(StringComparer.Ordinal);
    private readonly AgentPortAllocator ports = new(agent.PortStatePath, agent.OutboundPortRangeStart, agent.OutboundPortRangeEnd);
    private readonly ConcurrentDictionary<long, Task> active = new();
    private readonly object quotaLock = new();
    private readonly Dictionary<string, int> targetCounts = new(StringComparer.Ordinal);
    private int openConnections;
    private ClientConfigSnapshot snapshot = null!;
    private long taskId;
    private long udpDropped;
    private long udpDropLogAt;
    internal static TimeSpan PeerSetupDeadline(int deliveredMilliseconds, int localTimeoutSeconds)
    {
        var delivered = deliveredMilliseconds > 0 ? TimeSpan.FromMilliseconds(deliveredMilliseconds) : TimeSpan.Zero;
        var local = localTimeoutSeconds > 0 ? TimeSpan.FromSeconds(localTimeoutSeconds) : TimeSpan.Zero;
        var chosen = delivered > local ? delivered : local;
        return chosen > TimeSpan.Zero ? chosen : TimeSpan.FromSeconds(20);
    }

    public IReadOnlyList<PeerMappingAddress> Addresses => listeners.Values
        .Select(binding => new PeerMappingAddress(binding.Mapping.MappingId, "127.0.0.1", binding.Port)).ToArray();

    internal static string? InvalidOutboundMappingReason(IReadOnlyList<OutboundMappingSnapshot> mappings)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in mappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.MappingId) || !ids.Add(mapping.MappingId))
                return "mapping id is empty or duplicated";
            if (mapping.LocalAddress != "127.0.0.1")
                return "local address must be 127.0.0.1";
            try
            {
                if (Convert.FromBase64String(mapping.AccessSecret).Length < 32)
                    return "access secret must contain at least 32 bytes";
            }
            catch (FormatException)
            {
                return "access secret is not valid Base64";
            }

            if (mapping.TransportProtocol is not ("tcp" or "udp"))
                return "transport protocol must be tcp or udp";
            if (mapping.ApplicationProtocol is not ("raw" or "http"))
                return "application protocol must be raw or http";
            if (mapping.ApplicationProtocol == "http")
            {
                if (mapping.TransportProtocol != "tcp" || mapping.Http is null)
                    return "http mappings require tcp and http options";
                if (mapping.Http.Scheme is not ("http" or "https"))
                    return "http mapping scheme must be http or https";
                var authorityHost = mapping.Http.AuthorityHost;
                if (string.IsNullOrWhiteSpace(authorityHost) ||
                    authorityHost.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                    Uri.CheckHostName(authorityHost) is not (UriHostNameType.Dns or UriHostNameType.IPv4))
                    return "http mapping authority host is invalid";
                try
                {
                    _ = HttpProxyPolicy.NormalizeAuthority(authorityHost, mapping.Http.Scheme);
                }
                catch (ArgumentException)
                {
                    return "http mapping authority host is invalid";
                }
                if (mapping.Http.PolicyHash is not { Length: 64 } || !mapping.Http.PolicyHash.All(Uri.IsHexDigit))
                    return "http mapping policy hash is invalid";
            }
            else if (mapping.Http is not null)
            {
                return "raw mappings cannot include http options";
            }
        }

        return null;
    }

    public void ApplyConfiguration(ClientConfigSnapshot configuration)
    {
        var reason = InvalidOutboundMappingReason(configuration.OutboundMappings);
        if (reason is not null)
        {
            logger.LogWarning("Rejected outbound mapping snapshot for profile {ProfileId}: {Reason}. Existing listeners were left unchanged.", agent.ProfileId, reason);
            throw new AgentPermanentException($"Server sent an invalid outbound mapping: {reason}.");
        }

        Volatile.Write(ref snapshot, configuration);
        foreach (var confirmation in relayConfirmations.Values) confirmation.CheckConfiguration(configuration);
        var wanted = configuration.OutboundMappings.Where(mapping => mapping.Enabled).ToDictionary(mapping => mapping.MappingId, StringComparer.Ordinal);
        foreach (var existing in listeners.Values.ToArray())
        {
            if (wanted.TryGetValue(existing.Mapping.MappingId, out var updated) && updated == existing.Mapping) continue;
            existing.Stop();
            listeners.Remove(existing.Mapping.MappingId);
        }
        foreach (var mapping in wanted.Values)
        {
            if (listeners.ContainsKey(mapping.MappingId)) continue;
            try
            {
                var binding = mapping.TransportProtocol == "udp"
                    ? new LocalBinding(mapping, null, new DatagramListener(ports.BindUdp(mapping.MappingId)))
                    : new LocalBinding(mapping, ports.Bind(mapping.MappingId), null);
                listeners.Add(mapping.MappingId, binding);
                Track(binding.Udp is { } udp
                    ? udp.RunAsync(configuration.MaxConnections, _ => true, datagram => HandleDatagramCallerAsync(datagram, mapping), sessionToken,
                        exception => logger.LogError(exception, "UDP peer handler failed for mapping {MappingId}.", mapping.MappingId),
                        NoteUdpDrop)
                    : AcceptLoopAsync(binding));
                logger.LogInformation("Peer loopback listener {MappingId} started on 127.0.0.1:{Port}.", mapping.MappingId, binding.Port);
            }
            catch (Exception exception) when (exception is SocketException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Peer loopback listener {MappingId} could not bind; other mappings continue.", mapping.MappingId);
            }
        }
    }

    public void ReceiveRelaySignal(FrameType type, PeerRelaySignal signal)
    {
        if (!relayControlReady || signal.Binding is null) throw new ProtocolException("Unexpected relay control signal.");
        if (relayConfirmations.TryGetValue(signal.Binding.ConnectionId, out var confirmation)) confirmation.Receive(type, signal);
    }

    private PeerRelayConfirmation? BeginRelaySetup(PeerRelayBinding? binding, bool target, Guid connectionId,
        string callerClient, string targetClient, string? mappingId, string channelId, string transport, bool encrypted,
        string application, CancellationTokenSource deadline, Func<ClientConfigSnapshot, bool> authorized)
    {
        if (binding is null) return null;
        if (!relayControlReady || application != "raw" || binding.ConnectionId != connectionId || binding.AttemptId == Guid.Empty ||
            binding.CallerSessionId == Guid.Empty || binding.TargetSessionId == Guid.Empty || binding.CallerSessionId == binding.TargetSessionId ||
            (target ? binding.TargetSessionId : binding.CallerSessionId) != sessionId || binding.CallerClientId != callerClient || binding.TargetClientId != targetClient ||
            string.IsNullOrWhiteSpace(binding.MappingId) || (mappingId is not null && binding.MappingId != mappingId) ||
            binding.ChannelId != channelId || binding.TransportProtocol != transport || binding.EndToEndEncryptionEnabled != encrypted)
            throw new ProtocolException("Relay binding does not match the authorized peer.");
        var confirmation = new PeerRelayConfirmation(binding, target, controlWriter, deadline, sessionToken, authorized,
            () => relayConfirmations.TryRemove(connectionId, out _));
        if (!relayConfirmations.TryAdd(connectionId, confirmation)) throw new ProtocolException("Duplicate relay attempt.");
        confirmation.CheckConfiguration(Volatile.Read(ref snapshot));
        return confirmation;
    }

    public void Grant(PeerOpenGrantedMessage response)
    {
        if (response.SessionId != sessionId) throw new ProtocolException("Peer grant has wrong session ID.");
        if (!requests.TryGetValue(response.RequestId, out var slot)) return;
        if (slot.InitialResponse.TrySetResult(response))
        {
            requests.TryRemove(response.RequestId, out _);
            return;
        }
        slot.FallbackGrant.TrySetResult(response);
        requests.TryRemove(response.RequestId, out _);
    }

    public void Reject(PeerOpenRejectedMessage response)
    {
        if (requests.TryRemove(response.RequestId, out var slot))
        {
            var err = new IOException($"Peer request was rejected: {response.ErrorCode}.");
            slot.InitialResponse.TrySetException(err);
            slot.FallbackGrant.TrySetException(err);
        }
    }

    public void Open(PeerOpenMessage open)
    {
        if (open.SessionId != sessionId) throw new ProtocolException("Peer open has wrong session ID.");
        var current = Volatile.Read(ref snapshot);
        var channel = current.Channels.SingleOrDefault(candidate => candidate.ChannelId == open.ChannelId && candidate.Enabled && candidate.AuthorizedClientsOnly);
        if (channel is null) return;
        var lease = quota.TryAcquirePending();
        if (lease is null)
        {
            logger.LogWarning("Peer target request for {ChannelId} exceeded profile {ProfileId} capacity.", open.ChannelId, agent.ProfileId);
            return;
        }
        lock (quotaLock)
        {
            if (openConnections >= current.MaxConnections || targetCounts.GetValueOrDefault(channel.ChannelId) >= channel.MaxConnections)
            {
                lease.Dispose();
                return;
            }
            openConnections++;
            targetCounts[channel.ChannelId] = targetCounts.GetValueOrDefault(channel.ChannelId) + 1;
        }
        Track(HandleTargetWithLeaseAsync(open, channel.ChannelId, lease));
    }

    private async Task HandleTargetWithLeaseAsync(PeerOpenMessage open, string channelId, AgentConnectionQuota.Lease lease)
    {
        using (lease)
        try { await HandleTargetAsync(open, lease); }
        finally
        {
            lock (quotaLock) { openConnections--; targetCounts[channelId]--; }
        }
    }

    private async Task AcceptLoopAsync(LocalBinding binding)
    {
        try
        {
            while (!sessionToken.IsCancellationRequested && !binding.Stopped)
            {
                var caller = await binding.Listener!.AcceptSocketAsync(sessionToken);
                caller.NoDelay = true;
                var lease = quota.TryAcquirePending();
                if (lease is null)
                {
                    caller.Dispose();
                    logger.LogWarning("Peer caller request for {MappingId} exceeded profile {ProfileId} capacity.", binding.Mapping.MappingId, agent.ProfileId);
                    continue;
                }
                lock (quotaLock)
                {
                    if (openConnections >= Volatile.Read(ref snapshot).MaxConnections) { lease.Dispose(); caller.Dispose(); continue; }
                    openConnections++;
                }
                Track(HandleCallerWithLeaseAsync(caller, binding.Mapping, lease));
            }
        }
        catch (OperationCanceledException) when (sessionToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (binding.Stopped) { }
        catch (SocketException) when (binding.Stopped) { }
    }

    private async Task HandleDatagramCallerAsync(DatagramSession datagram, OutboundMappingSnapshot mapping)
    {
        using var lease = quota.TryAcquirePending();
        if (lease is null) return;
        lock (quotaLock)
        {
            if (openConnections >= Volatile.Read(ref snapshot).MaxConnections) return;
            openConnections++;
        }
        try { await HandleCallerAsync(null, mapping, lease, datagram); }
        finally { lock (quotaLock) openConnections--; }
    }

    private async Task HandleCallerWithLeaseAsync(Socket caller, OutboundMappingSnapshot mapping, AgentConnectionQuota.Lease lease)
    {
        using (lease)
        try { await HandleCallerAsync(caller, mapping, lease); }
        finally { lock (quotaLock) openConnections--; }
    }

    private async Task HandleCallerAsync(Socket? caller, OutboundMappingSnapshot mapping, AgentConnectionQuota.Lease lease, DatagramSession? datagram = null)
    {
        using (caller)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, datagram?.Token ?? CancellationToken.None))
        {
            deadline.CancelAfter(PeerSetupDeadline(0, 0));
            var requestId = Guid.NewGuid();
            var slot = RegisterCallerRequest(requestId);
            try
            {
                await controlWriter.WriteControlAsync(new Frame(FrameType.PeerOpenRequest, JsonProtocolSerializer.Serialize(new PeerOpenRequestMessage(requestId, mapping.MappingId))), deadline.Token, sessionToken);
                var initial = await slot.InitialResponse.Task.WaitAsync(deadline.Token);
                PeerOpenGrantedMessage grant;
                if (initial is PeerDirectAgentAttempt attempt)
                {
                    (bool handled, bool fallbackRequired) result;
                    try { result = await TryRunCallerDirectAsync(attempt, mapping, caller, datagram, deadline, lease); }
                    finally { ReleaseCallerAttempt(slot); }
                    var (handled, fallbackRequired) = result;
                    if (handled) return;
                    if (!fallbackRequired) throw new AuthenticationException("Peer direct authentication failed.");
                    grant = await slot.FallbackGrant.Task.WaitAsync(deadline.Token);
                }
                else
                {
                    grant = (PeerOpenGrantedMessage)initial;
                }
                deadline.CancelAfter(PeerSetupDeadline(grant.SetupTimeoutMilliseconds, 0));
                if (mapping.EndToEndEncryptionEnabled is { } encrypted && encrypted != grant.EndToEndEncryptionEnabled)
                    throw new ProtocolException("Peer encryption mode changed; wait for updated configuration.");
                if (grant.TransportProtocol != mapping.TransportProtocol) throw new ProtocolException("Peer transport changed; wait for updated configuration.");
                await using var confirmation = BeginRelaySetup(grant.RelayBinding, false, grant.ConnectionId, agent.ClientId, mapping.TargetClientId,
                    mapping.MappingId, mapping.TargetChannelId, mapping.TransportProtocol, grant.EndToEndEncryptionEnabled, mapping.ApplicationProtocol, deadline,
                    config => config.OutboundMappings.Contains(mapping));
                await using var connection = await ConnectDataAsync(grant.ConnectionId, grant.SessionId, grant.Token, "caller", deadline.Token);
                using var tls = grant.EndToEndEncryptionEnabled ? new SslStream(connection.Framed, leaveInnerStreamOpen: true) : null;
                Stream peerStream = connection.Framed;
                if (tls is not null)
                {
                    var expected = Convert.FromHexString(mapping.TargetCertificateSha256);
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = mapping.TargetClientId,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) => MatchesPinnedCertificate(certificate, expected)
                    }, deadline.Token);
                    if (!tls.IsEncrypted) throw new AuthenticationException("Peer TLS is not encrypted.");
                    peerStream = tls;
                }
                if (mapping.ApplicationProtocol == "http" && (mapping.Http is null || grant.HttpIngress is null || !grant.EndToEndEncryptionEnabled ||
                    grant.HttpIngress.AccessKind != "peer" || grant.HttpIngress.CallerClientId != agent.ClientId || grant.HttpIngress.MappingId != mapping.MappingId ||
                    grant.HttpIngress.Scheme != mapping.Http.Scheme || grant.HttpIngress.PolicyHash != mapping.Http.PolicyHash ||
                    grant.HttpIngress.EntryAuthority != $"{mapping.Http.AuthorityHost}:{((IPEndPoint)caller!.LocalEndPoint!).Port}"))
                    throw new ProtocolException("HTTP mapping context mismatch.");
                if (mapping.ApplicationProtocol != "http" && grant.HttpIngress is not null) throw new ProtocolException("Raw mapping received HTTP context.");
                if (confirmation is not null)
                    await confirmation.AuthenticateAsync(peerStream, mapping.AccessSecret);
                else
                {
                    var challenge = new byte[32];
                    await peerStream.ReadExactlyAsync(challenge, deadline.Token);
                    var proof = ComputeProof(mapping.AccessSecret, agent.ClientId, mapping.TargetChannelId, grant.ConnectionId, grant.EndToEndEncryptionEnabled, challenge, grant.HttpIngress);
                    await peerStream.WriteAsync(proof, deadline.Token);
                    var status = new byte[1];
                    await peerStream.ReadExactlyAsync(status, deadline.Token);
                    if (status[0] != (mapping.ApplicationProtocol == "http" ? 2 : 1)) throw new IOException("Peer target was not ready.");
                }
                lease.MarkActive();
                using var observedPath = status?.ObserveMappingPath(grant.ConnectionId, mapping.MappingId, PeerTransportPaths.Relay);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (datagram is not null) await datagram.RelayAsync(peerStream, mapping.UdpIdleTimeoutSeconds, deadline.Token);
                else if (tls is not null) await RelayEncryptedSocketAsync(caller!, tls, connection.Framed, deadline.Token, halfCloseDrainTimeout ?? TimeSpan.FromSeconds(300), tcpIdleTimeout ?? TimeSpan.Zero, connection.Abort);
                else await RelayPlainSocketAsync(caller!, connection.Framed, deadline.Token, halfCloseDrainTimeout ?? TimeSpan.FromSeconds(300), tcpIdleTimeout ?? TimeSpan.Zero, connection.Abort);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or AuthenticationException or ProtocolException)
            {
                logger.LogWarning(exception, "Peer caller connection for {MappingId} ended.", mapping.MappingId);
            }
            finally { RemoveCallerRequest(requestId, slot); }
        }
    }

    private async Task HandleTargetAsync(PeerOpenMessage open, AgentConnectionQuota.Lease lease)
    {
        var current = Volatile.Read(ref snapshot);
        var channel = current.Channels.SingleOrDefault(candidate => candidate.ChannelId == open.ChannelId && candidate.Enabled && candidate.AuthorizedClientsOnly);
        if (channel is null || string.IsNullOrWhiteSpace(channel.AccessSecret) || channel.EndToEndEncryptionEnabled != open.EndToEndEncryptionEnabled || channel.TransportProtocol != open.TransportProtocol) return;
        if (channel.ApplicationProtocol == "http" && (!agent.UseTls || !open.EndToEndEncryptionEnabled || httpProxy is null || !httpProxy.IsReady(channel) ||
            open.HttpIngress is null || open.HttpIngress.AccessKind != "peer" || open.HttpIngress.CallerClientId != open.CallerClientId ||
            open.HttpIngress.PolicyHash != HttpProxyPolicy.Hash(channel) || open.HttpIngress.Scheme != channel.Http!.PeerEntryScheme)) return;
        if (channel.ApplicationProtocol != "http" && open.HttpIngress is not null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        deadline.CancelAfter(PeerSetupDeadline(open.SetupTimeoutMilliseconds, channel.TargetConnectTimeoutSeconds));
        try
        {
            await using var confirmation = BeginRelaySetup(open.RelayBinding, true, open.ConnectionId, open.CallerClientId, agent.ClientId,
                null, channel.ChannelId, channel.TransportProtocol, channel.EndToEndEncryptionEnabled, channel.ApplicationProtocol, deadline,
                config => config.Channels.Contains(channel));
            await using var connection = await ConnectDataAsync(open.ConnectionId, open.SessionId, open.Token, "target", deadline.Token);
            using var tls = open.EndToEndEncryptionEnabled ? new SslStream(connection.Framed, leaveInnerStreamOpen: true) : null;
            Stream peerStream = connection.Framed;
            if (tls is not null)
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity.Certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                    CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
                }, deadline.Token);
                if (!tls.IsEncrypted) throw new AuthenticationException("Peer TLS is not encrypted.");
                peerStream = tls;
            }
            if (confirmation is not null)
                await confirmation.AuthenticateAsync(peerStream, channel.AccessSecret);
            else
            {
                var challenge = RandomNumberGenerator.GetBytes(32);
                await peerStream.WriteAsync(challenge, deadline.Token);
                var provided = new byte[32];
                await peerStream.ReadExactlyAsync(provided, deadline.Token);
                var expected = ComputeProof(channel.AccessSecret, open.CallerClientId, channel.ChannelId, open.ConnectionId, open.EndToEndEncryptionEnabled, challenge, open.HttpIngress);
                if (!CryptographicOperations.FixedTimeEquals(provided, expected)) throw new AuthenticationException("Peer access proof was invalid.");
            }

            if (channel.ApplicationProtocol == "http")
            {
                await peerStream.WriteAsync(new byte[] { 2 }, deadline.Token);
                lease.MarkActive(); deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                await using var application = new PeerApplicationStream(peerStream);
                await httpProxy!.ServeAsync(channel, application, open.HttpIngress!, sessionToken, open.ConnectionId);
                await connection.Framed.CompleteWritesAsync(sessionToken);
                return;
            }
            if (channel.TransportProtocol == "udp")
            {
                using var targetTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                targetTimeout.CancelAfter(TimeSpan.FromSeconds(channel.TargetConnectTimeoutSeconds));
                using var udp = await DatagramRelay.ConnectTargetAsync(channel.TargetHost, channel.TargetPort, targetTimeout.Token);
                if (confirmation is not null) await confirmation.TargetReadyAsync();
                else await peerStream.WriteAsync(new byte[] { 1 }, deadline.Token);
                lease.MarkActive();
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                await DatagramRelay.RunTargetAsync(peerStream, udp, channel.UdpIdleTimeoutSeconds, deadline.Token);
                return;
            }
            using var target = new TcpClient();
            using var targetDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            targetDeadline.CancelAfter(TimeSpan.FromSeconds(channel.TargetConnectTimeoutSeconds));
            await target.ConnectAsync(channel.TargetHost, channel.TargetPort, targetDeadline.Token);
            target.NoDelay = true;
            if (confirmation is not null) await confirmation.TargetReadyAsync();
            else await peerStream.WriteAsync(new byte[] { 1 }, deadline.Token);
            lease.MarkActive();
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            if (tls is not null) await RelayEncryptedSocketAsync(target.Client, tls, connection.Framed, deadline.Token, halfCloseDrainTimeout ?? TimeSpan.FromSeconds(300), tcpIdleTimeout ?? TimeSpan.Zero, connection.Abort);
            else await RelayPlainSocketAsync(target.Client, connection.Framed, deadline.Token, halfCloseDrainTimeout ?? TimeSpan.FromSeconds(300), tcpIdleTimeout ?? TimeSpan.Zero, connection.Abort);
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or AuthenticationException or ProtocolException)
        {
            logger.LogWarning(exception, "Peer target connection for {ChannelId} ended.", open.ChannelId);
        }
    }

    internal async Task<PeerDataConnection> ConnectDataAsync(Guid connectionId, Guid ownSessionId, string token, string role, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(agent.ServerHost, agent.EffectiveDataPort, cancellationToken);
            client.NoDelay = true;
            TcpKeepAlive.Enable(client.Client);
            var transport = client.GetStream();
            var reader = new FrameReader(transport);
            var writer = new FrameWriter(transport);
            await writer.WriteAsync(new Frame(FrameType.PeerBindData, JsonProtocolSerializer.Serialize(new PeerBindDataMessage(connectionId, ownSessionId, token, role))), cancellationToken);
            var bound = await reader.ReadAsync(ProtocolConstants.MaxInitialPayloadLength, cancellationToken);
            if (bound?.Type != FrameType.PeerBindAccepted || JsonProtocolSerializer.Deserialize<PeerBindAcceptedMessage>(bound.Payload.Span).ConnectionId != connectionId)
                throw new ProtocolException("Peer data tunnel was not accepted.");
            return new PeerDataConnection(client, transport, new FramedDuplexStream(reader, writer));
        }
        catch { client.Dispose(); throw; }
    }

    internal static byte[] ComputeProof(string base64Secret, string callerId, string channelId, Guid connectionId, bool encryptionEnabled, byte[] challenge, HttpIngressContext? httpIngress = null)
    {
        var context = Encoding.UTF8.GetBytes($"RelayLink peer proof v2\0{callerId}\0{channelId}\0{connectionId:N}\0{(encryptionEnabled ? "tls" : "plain")}\0");
        if (httpIngress is not null) context = Encoding.UTF8.GetBytes("RelayLink HTTP peer proof v1\0" + Encoding.UTF8.GetString(context) + Encoding.UTF8.GetString(JsonProtocolSerializer.Serialize(httpIngress)));
        var payload = new byte[context.Length + challenge.Length];
        context.CopyTo(payload, 0);
        challenge.CopyTo(payload, context.Length);
        return HMACSHA256.HashData(Convert.FromBase64String(base64Secret), payload);
    }

    private static bool MatchesPinnedCertificate(System.Security.Cryptography.X509Certificates.X509Certificate? certificate, byte[] expected)
    {
        if (certificate is null) return false;
        using var leaf = new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate);
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(leaf.RawData), expected) &&
            DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime();
    }

    internal static async Task RelayEncryptedSocketAsync(Socket socket, Stream tls, FramedDuplexStream framed, CancellationToken cancellationToken, TimeSpan halfCloseDrainTimeout, TimeSpan tcpIdleTimeout, Action? abortTunnel = null, TimeProvider? timeProvider = null)
    {
        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idle = new RelayIdleWatch(tcpIdleTimeout, relayCancellation.Token, timeProvider);
        TcpKeepAlive.Enable(socket);
        var toPeer = Task.Run(async () =>
        {
            var frame = new byte[4 + ProtocolConstants.MaxDataPayloadLength];
            while (true)
            {
                var count = await socket.ReceiveAsync(frame.AsMemory(4), SocketFlags.None, idle.Token);
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), count);
                await tls.WriteAsync(frame.AsMemory(0, 4 + count), idle.Token);
                idle.Touch();
                if (count == 0) return;
            }
        }, relayCancellation.Token);
        var fromPeer = Task.Run(async () =>
        {
            var payload = new byte[ProtocolConstants.MaxDataPayloadLength];
            var header = new byte[4];
            while (true)
            {
                await tls.ReadExactlyAsync(header, idle.Token);
                var count = BinaryPrimitives.ReadInt32BigEndian(header);
                if (count == 0) { socket.Shutdown(SocketShutdown.Send); idle.Touch(); return; }
                if (count < 0 || count > payload.Length) throw new ProtocolException("Invalid peer application frame length.");
                await tls.ReadExactlyAsync(payload.AsMemory(0, count), idle.Token);
                var pending = payload.AsMemory(0, count);
                while (!pending.IsEmpty)
                {
                    var sent = await socket.SendAsync(pending, SocketFlags.None, idle.Token);
                    if (sent == 0) throw new IOException("Local socket closed during peer relay.");
                    pending = pending[sent..];
                }
                idle.Touch();
            }
        }, relayCancellation.Token);
        await RelayPump.CompleteBidirectionalAsync(toPeer, fromPeer, () => { relayCancellation.Cancel(); socket.Dispose(); abortTunnel?.Invoke(); }, halfCloseDrainTimeout);
        await framed.CompleteWritesAsync(relayCancellation.Token);
    }

    internal static async Task RelayPlainSocketAsync(Socket socket, FramedDuplexStream framed, CancellationToken cancellationToken, TimeSpan halfCloseDrainTimeout, TimeSpan tcpIdleTimeout, Action? abortTunnel = null, TimeProvider? timeProvider = null)
    {
        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idle = new RelayIdleWatch(tcpIdleTimeout, relayCancellation.Token, timeProvider);
        TcpKeepAlive.Enable(socket);
        var toPeer = Task.Run(async () =>
        {
            var payload = new byte[ProtocolConstants.MaxDataPayloadLength];
            while (true)
            {
                var count = await socket.ReceiveAsync(payload, SocketFlags.None, idle.Token);
                if (count == 0)
                {
                    await framed.CompleteWritesAsync(idle.Token);
                    idle.Touch();
                    return;
                }
                await framed.WriteAsync(payload.AsMemory(0, count), idle.Token);
                idle.Touch();
            }
        }, relayCancellation.Token);
        var fromPeer = Task.Run(async () =>
        {
            var payload = new byte[ProtocolConstants.MaxDataPayloadLength];
            while (true)
            {
                var count = await framed.ReadAsync(payload, idle.Token);
                if (count == 0)
                {
                    socket.Shutdown(SocketShutdown.Send);
                    idle.Touch();
                    return;
                }
                var pending = payload.AsMemory(0, count);
                while (!pending.IsEmpty)
                {
                    var sent = await socket.SendAsync(pending, SocketFlags.None, idle.Token);
                    if (sent == 0) throw new IOException("Local socket closed during peer relay.");
                    pending = pending[sent..];
                }
                idle.Touch();
            }
        }, relayCancellation.Token);
        await RelayPump.CompleteBidirectionalAsync(toPeer, fromPeer, () => { relayCancellation.Cancel(); socket.Dispose(); abortTunnel?.Invoke(); }, halfCloseDrainTimeout);
    }

    public void ReceiveDirectFrame(Frame frame)
    {
        switch (frame.Type)
        {
            case FrameType.PeerDirectStart:
            {
                var start = JsonProtocolSerializer.Deserialize<PeerDirectStartMessage>(frame.Payload.Span);
                if (start.RequestId is { } reqId && start.Binding.CallerSessionId == sessionId)
                {
                    if (!TryRegisterCallerDirect(reqId, start))
                        logger.LogDebug("Unmatched PeerDirectStart for caller request {RequestId}.", reqId);
                    return;
                }
                if (start.Binding.TargetSessionId == sessionId)
                {
                    StartTargetDirect(start);
                }
                break;
            }
            case FrameType.PeerDirectCandidates:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectCandidatesMessage>(frame.Payload.Span);
                if (directAttempts.TryGetValue(msg.AttemptId, out var attempt)) attempt.ReceiveCandidates(msg);
                break;
            }
            case FrameType.PeerDirectLeaseGrant:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectLeaseGrantMessage>(frame.Payload.Span);
                if (directAttempts.TryGetValue(msg.AttemptId, out var attempt)) attempt.ReceiveLeaseGrant(msg);
                break;
            }
            case FrameType.PeerDirectPrepare:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectPrepareMessage>(frame.Payload.Span);
                if (directAttempts.TryGetValue(msg.Binding.AttemptId, out var attempt)) attempt.ReceivePrepare(msg);
                break;
            }
            case FrameType.PeerDirectTargetReady:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectTargetReadyMessage>(frame.Payload.Span);
                if (directAttempts.TryGetValue(msg.Binding.AttemptId, out var attempt)) attempt.ReceiveTargetReady(msg);
                break;
            }
            case FrameType.PeerDirectCancel:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectCancelMessage>(frame.Payload.Span);
                if (directAttempts.TryGetValue(msg.AttemptId, out var attempt))
                    attempt.CancelPreActive(msg.ReasonCode, msg.AuthFailed);
                break;
            }
            case FrameType.PeerDirectRevoke:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectRevokeMessage>(frame.Payload.Span);
                if (directAttempts.TryGetValue(msg.AttemptId, out var attempt))
                    attempt.RevokeActive(msg.ReasonCode);
                break;
            }
        }
    }

    internal CallerRequestSlot RegisterCallerRequest(Guid requestId)
    {
        var slot = new CallerRequestSlot();
        if (!requests.TryAdd(requestId, slot)) throw new InvalidOperationException("Duplicate peer request.");
        return slot;
    }

    internal void RemoveCallerRequest(Guid requestId, CallerRequestSlot slot)
    {
        lock (slot)
        {
            slot.Removed = true;
            requests.TryRemove(new KeyValuePair<Guid, CallerRequestSlot>(requestId, slot));
        }
        ReleaseCallerAttempt(slot);
    }

    private void ReleaseCallerAttempt(CallerRequestSlot slot)
    {
        lock (slot)
        {
            if (slot.Attempt is not { } attempt) return;
            slot.Attempt = null;
            directAttempts.TryRemove(new KeyValuePair<Guid, PeerDirectAgentAttempt>(attempt.Start.Binding.AttemptId, attempt));
            attempt.Dispose();
        }
    }

    private bool TryRegisterCallerDirect(Guid requestId, PeerDirectStartMessage start)
    {
        if (!requests.TryGetValue(requestId, out var slot)) return false;
        lock (slot)
        {
            if (slot.Removed || slot.InitialResponse.Task.IsCompleted) return false;
            var attempt = new PeerDirectAgentAttempt(start, isTarget: false, clock, sessionToken);
            if (!directAttempts.TryAdd(start.Binding.AttemptId, attempt))
            {
                attempt.Dispose();
                return false;
            }
            slot.Attempt = attempt;
            if (slot.InitialResponse.TrySetResult(attempt)) return true;
            ReleaseCallerAttempt(slot);
            return false;
        }
    }

    private PeerProbePolicy BuildProbePolicy()
    {
        var excluded = new List<IPEndPoint>();
        if ((controlRemoteIp ?? (IPAddress.TryParse(agent.ServerHost, out var literal) ? literal : null)) is { } serverIp)
        {
            excluded.Add(new IPEndPoint(serverIp, agent.ServerPort));
            excluded.Add(new IPEndPoint(serverIp, agent.EffectiveDataPort));
        }
        return PeerProbePolicy.MergeWithAgentOverrides(
            serverDirectPolicy,
            agent.PeerDirect?.AllowedCidrs,
            agent.PeerDirect?.AllowedPortRanges,
            excluded);
    }

    private IReadOnlyList<IPAddress?> DirectBindAddresses()
    {
        if (agent.PeerDirect?.AllowedInterfaces is { Count: > 0 } interfaces)
            return PeerCandidateGatherer.GetLocalHostAddresses(interfaces);
        return [null];
    }

    private IReadOnlyList<T> BindDirectSockets<T>(Func<IPAddress?, T> bind)
    {
        var sockets = new List<T>();
        foreach (var address in DirectBindAddresses())
        {
            try { sockets.Add(bind(address)); }
            catch (SocketException ex)
            {
                logger.LogDebug(ex, "Could not bind a direct socket to {Address}.", address);
            }
        }
        return sockets.Count > 0 ? sockets : throw new PeerDirectConnectivityException("No socket could bind to a permitted direct interface.");
    }

    private async Task<IReadOnlyList<PeerDirectCandidate>> GatherDirectUdpCandidatesAsync(
        IReadOnlyList<UdpClient> sockets, int probeTimeoutMs, CancellationToken ct)
    {
        var gathered = await Task.WhenAll(sockets.Select(socket => PeerQuicDirectTransport.GatherUdpCandidatesAsync(
            socket, agent.PeerDirect?.AllowedInterfaces, EffectiveStunServers, probeTimeoutMs, ct)));
        return gathered.SelectMany(candidates => candidates).OrderBy(candidate => candidate.Kind != "host").Take(8).ToArray();
    }

    private static TcpListener BindDirectTcpListener(IPAddress? address)
    {
        var listener = address is null ? TcpListener.Create(0) : new TcpListener(address, 0);
        try
        {
            listener.Start();
            return listener;
        }
        catch { listener.Stop(); throw; }
    }

    private IReadOnlyList<string> EffectiveStunServers =>
        agent.PeerDirect?.StunServers is { Count: > 0 } local ? local : (serverDirectPolicy?.StunServers ?? []);

    private async Task<(bool Handled, bool FallbackRequired)> TryRunCallerDirectAsync(
        PeerDirectAgentAttempt attempt,
        OutboundMappingSnapshot mapping,
        Socket? callerSocket,
        DatagramSession? datagram,
        CancellationTokenSource overallDeadline,
        AgentConnectionQuota.Lease quotaLease)
    {
        var start = attempt.Start;
        var encrypted = mapping.EndToEndEncryptionEnabled ?? true;
        var expectedMode = encrypted ? PeerDirectModes.QuicEncrypted : PeerDirectModes.TcpPlaintext;
        var expectedPath = encrypted ? PeerTransportPaths.DirectQuic : PeerTransportPaths.DirectTcp;
        if (!relayControlReady || !clock.IsSupported || agent.PeerDirect?.Enabled == false ||
            start.Binding.CallerSessionId != sessionId || start.Binding.CallerClientId != agent.ClientId ||
            start.Binding.TargetClientId != mapping.TargetClientId || start.Binding.ChannelId != mapping.TargetChannelId ||
            start.Binding.MappingId != mapping.MappingId || start.Binding.TransportProtocol != mapping.TransportProtocol ||
            start.Binding.EndToEndEncryptionEnabled != encrypted || mapping.ApplicationProtocol != "raw" ||
            start.DirectMode != expectedMode ||
            (encrypted && !directQuicReady) || (!encrypted && !directPlainTcpReady) ||
            (encrypted && !string.Equals(start.TargetCertificateSha256, mapping.TargetCertificateSha256, StringComparison.OrdinalIgnoreCase)))
        {
            await SendDirectCancelAndAckAsync(start, "direct_precondition_failed", authFailed: true, CancellationToken.None);
            return (false, false);
        }

        overallDeadline.CancelAfter(Math.Max(start.ProbeTimeoutMs + 4000, 10_000));
        IReadOnlyList<UdpClient> externalUdp = [];
        PeerDirectConnectionHandle? directHandle = null;
        long bytesToTarget = 0, bytesToCaller = 0, reportSeq = 0;
        var activeStarted = false;
        var closeReason = "completed";

        try
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(overallDeadline.Token, attempt.AttemptToken);
            var probePolicy = BuildProbePolicy();

            if (encrypted)
            {
                externalUdp = BindDirectSockets(PeerQuicDirectTransport.CreateExternalUdpSocket);
                var localCandidates = await GatherDirectUdpCandidatesAsync(externalUdp, start.ProbeTimeoutMs, attemptCts.Token);
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectCandidates, JsonProtocolSerializer.Serialize(
                    new PeerDirectCandidatesMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, localCandidates))), attemptCts.Token);

                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    directHandle = await PeerQuicDirectTransport.ConnectCallerAsync(
                        externalUdp,
                        attempt.WaitRemoteCandidatesAsync(attemptCts.Token),
                        start.Binding,
                        start.AttemptSeq,
                        mapping.AccessSecret,
                        start.ServerChallenge,
                        mapping.TargetCertificateSha256,
                        probePolicy,
                        probeBudget,
                        start.ProbeTimeoutMs,
                        attemptCts.Token,
                        start.DirectAuthV2);
                }
                else
                {
                    throw new PeerDirectConnectivityException("QUIC is not supported on this OS platform.");
                }
            }
            else
            {
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectCandidates, JsonProtocolSerializer.Serialize(
                    new PeerDirectCandidatesMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, []))), attemptCts.Token);

                directHandle = await PeerPlainTcpDirectTransport.ConnectCallerAsync(
                    attempt.WaitRemoteCandidatesAsync(attemptCts.Token),
                    start.Binding,
                    start.AttemptSeq,
                    mapping.AccessSecret,
                    start.EphemeralBindKey ?? string.Empty,
                    start.ServerChallenge,
                    probePolicy,
                    probeBudget,
                    start.ProbeTimeoutMs,
                    attemptCts.Token,
                    agent.PeerDirect?.AllowedInterfaces,
                    start.DirectAuthV2);
            }

            // Anchor first lease at exact moment Ready is transmitted over control.
            attempt.AnchorFirstLease();
            await SendControlSafeAsync(new Frame(FrameType.PeerDirectReady, JsonProtocolSerializer.Serialize(
                new PeerDirectReadyMessage(start.Binding, start.AttemptSeq, directHandle.HandshakeId, expectedPath))), attemptCts.Token);

            await ConfirmFirstLeaseAsync(attempt, attemptCts.Token);
            var targetReady = await attempt.WaitTargetReadyAsync(attemptCts.Token);
            if (!string.Equals(targetReady.HandshakeId, directHandle.HandshakeId, StringComparison.Ordinal) ||
                !attempt.IsFirstLeaseValid() ||
                !Volatile.Read(ref snapshot).OutboundMappings.Contains(mapping))
            {
                throw new PeerDirectAuthException("Direct target readiness or first lease validation failed.");
            }

            activeStarted = true;
            quotaLease.MarkActive();
            using var observedPath = status?.ObserveMappingPath(start.Binding.ConnectionId, mapping.MappingId, expectedPath);
            overallDeadline.CancelAfter(Timeout.InfiniteTimeSpan);

            using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, attempt.ActiveToken, datagram?.Token ?? CancellationToken.None);
            var renewTask = RunLeaseRenewalLoopAsync(
                attempt,
                start,
                isTargetSide: false,
                () => (Interlocked.Read(ref bytesToTarget), Interlocked.Read(ref bytesToCaller), Interlocked.Increment(ref reportSeq)),
                activeCts);

            try
            {
                if (datagram is not null)
                {
                    await datagram.RelayAsync(
                        directHandle.Stream,
                        mapping.UdpIdleTimeoutSeconds,
                        activeCts.Token,
                        n => Interlocked.Add(ref bytesToTarget, n),
                        n => Interlocked.Add(ref bytesToCaller, n),
                        ensureLeaseValid: attempt.RequireValidLease);
                }
                else
                {
                    await PeerDirectRelayHelper.RelayDirectTcpStreamAsync(
                        callerSocket!,
                        directHandle.Stream,
                        activeCts.Token,
                        halfCloseDrainTimeout ?? TimeSpan.FromSeconds(300),
                        tcpIdleTimeout ?? TimeSpan.Zero,
                        () => _ = directHandle.DisposeAsync(),
                        n => Interlocked.Add(ref bytesToTarget, n),
                        n => Interlocked.Add(ref bytesToCaller, n),
                        isTargetSide: false,
                        ensureLeaseValid: attempt.RequireValidLease);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ProtocolException or QuicException)
            {
                closeReason = attempt.CancelReason ?? (activeCts.IsCancellationRequested ? "cancelled" : "transport_error");
            }
            finally
            {
                activeCts.Cancel();
                try { await renewTask; } catch { }
            }

            return (true, false);
        }
        catch (PeerDirectAuthException ex)
        {
            await SendDirectCancelAndAckAsync(start, ex.Message, authFailed: true, CancellationToken.None, attempt.TargetDialed);
            return (false, false);
        }
        catch (Exception ex) when (!activeStarted)
        {
            logger.LogInformation(ex, "Peer caller direct attempt {ConnectionId} did not succeed; signaling fallback.", start.Binding.ConnectionId);
            if (!attempt.AuthFailed)
                await SendDirectCancelAndAckAsync(start, attempt.CancelReason ?? "probe_failed", authFailed: false, CancellationToken.None, attempt.TargetDialed);
            return (false, !attempt.AuthFailed && !sessionToken.IsCancellationRequested && datagram?.Token.IsCancellationRequested != true);
        }
        finally
        {
            if (directHandle is not null) await directHandle.DisposeAsync();
            else foreach (var socket in externalUdp) socket.Dispose();
            if (attempt.LeaseId != Guid.Empty)
            {
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectClosed, JsonProtocolSerializer.Serialize(
                    new PeerDirectClosedMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, closeReason,
                        Interlocked.Read(ref bytesToTarget), Interlocked.Read(ref bytesToCaller), Interlocked.Increment(ref reportSeq)))), CancellationToken.None);
            }
        }
    }

    private void StartTargetDirect(PeerDirectStartMessage start)
    {
        var current = Volatile.Read(ref snapshot);
        var channel = current.Channels.SingleOrDefault(c => c.ChannelId == start.Binding.ChannelId && c.Enabled && c.AuthorizedClientsOnly);
        if (channel is null || string.IsNullOrWhiteSpace(channel.AccessSecret))
        {
            _ = SendDirectCancelAndAckAsync(start, "channel_unavailable", authFailed: false, CancellationToken.None);
            return;
        }
        var quotaLease = quota.TryAcquirePending();
        if (quotaLease is null)
        {
            _ = SendDirectCancelAndAckAsync(start, "capacity_exceeded", authFailed: false, CancellationToken.None);
            return;
        }
        lock (quotaLock)
        {
            if (openConnections >= current.MaxConnections || targetCounts.GetValueOrDefault(channel.ChannelId) >= channel.MaxConnections)
            {
                quotaLease.Dispose();
                _ = SendDirectCancelAndAckAsync(start, "capacity_exceeded", authFailed: false, CancellationToken.None);
                return;
            }
            openConnections++;
            targetCounts[channel.ChannelId] = targetCounts.GetValueOrDefault(channel.ChannelId) + 1;
        }

        Track(RunTargetDirectWithQuotaAsync(start, channel, quotaLease));
    }

    private async Task RunTargetDirectWithQuotaAsync(PeerDirectStartMessage start, ChannelSnapshot channel, AgentConnectionQuota.Lease quotaLease)
    {
        using (quotaLease)
        try
        {
            await RunTargetDirectAsync(start, channel, quotaLease);
        }
        finally
        {
            lock (quotaLock)
            {
                openConnections--;
                targetCounts[channel.ChannelId]--;
            }
        }
    }

    private async Task RunTargetDirectAsync(PeerDirectStartMessage start, ChannelSnapshot channel, AgentConnectionQuota.Lease quotaLease)
    {
        var expectedMode = channel.EndToEndEncryptionEnabled ? PeerDirectModes.QuicEncrypted : PeerDirectModes.TcpPlaintext;
        var expectedPath = channel.EndToEndEncryptionEnabled ? PeerTransportPaths.DirectQuic : PeerTransportPaths.DirectTcp;
        if (!relayControlReady || !clock.IsSupported || agent.PeerDirect?.Enabled == false ||
            channel.ApplicationProtocol != "raw" || channel.TransportProtocol != start.Binding.TransportProtocol ||
            channel.EndToEndEncryptionEnabled != start.Binding.EndToEndEncryptionEnabled ||
            start.DirectMode != expectedMode ||
            (channel.EndToEndEncryptionEnabled && !directQuicReady) || (!channel.EndToEndEncryptionEnabled && !directPlainTcpReady))
        {
            await SendDirectCancelAndAckAsync(start, "direct_precondition_failed", authFailed: true, CancellationToken.None);
            return;
        }

        var attempt = new PeerDirectAgentAttempt(start, isTarget: true, clock, sessionToken);
        if (!directAttempts.TryAdd(start.Binding.AttemptId, attempt))
        {
            attempt.Dispose();
            return;
        }

        IReadOnlyList<UdpClient> externalUdp = [];
        IReadOnlyList<TcpListener> passiveTcp = [];
        PeerDirectConnectionHandle? directHandle = null;
        var activeStarted = false;
        var closeReason = "completed";

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, attempt.AttemptToken);
            deadline.CancelAfter(Math.Max(start.ProbeTimeoutMs + 4000, 10_000));
            var probePolicy = BuildProbePolicy();

            if (channel.EndToEndEncryptionEnabled)
            {
                externalUdp = BindDirectSockets(PeerQuicDirectTransport.CreateExternalUdpSocket);
                var localCandidates = await GatherDirectUdpCandidatesAsync(externalUdp, start.ProbeTimeoutMs, deadline.Token);
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectCandidates, JsonProtocolSerializer.Serialize(
                    new PeerDirectCandidatesMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, localCandidates))), deadline.Token);

                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
                {
                    directHandle = await PeerQuicDirectTransport.AcceptTargetAsync(
                        externalUdp,
                        attempt.WaitRemoteCandidatesAsync(deadline.Token),
                        start.Binding,
                        start.AttemptSeq,
                        channel.AccessSecret!,
                        start.ServerChallenge,
                        identity.Certificate,
                        probePolicy,
                        probeBudget,
                        start.ProbeTimeoutMs,
                        deadline.Token,
                        start.DirectAuthV2);
                }
                else
                {
                    throw new PeerDirectConnectivityException("QUIC is not supported on this OS platform.");
                }
            }
            else
            {
                passiveTcp = BindDirectSockets(BindDirectTcpListener);
                var localCandidates = passiveTcp.SelectMany(listener =>
                {
                    var endpoint = (IPEndPoint)listener.LocalEndpoint;
                    return agent.PeerDirect?.AllowedInterfaces is { Count: > 0 }
                        ? [new PeerDirectCandidate(endpoint.Address.ToString(), endpoint.Port, "host", "tcp")]
                        : PeerPlainTcpDirectTransport.GatherTcpCandidates(endpoint.Port);
                }).Take(8).ToArray();
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectCandidates, JsonProtocolSerializer.Serialize(
                    new PeerDirectCandidatesMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, localCandidates))), deadline.Token);

                directHandle = await PeerPlainTcpDirectTransport.AcceptTargetAsync(
                    passiveTcp,
                    start.Binding,
                    start.AttemptSeq,
                    channel.AccessSecret!,
                    start.EphemeralBindKey ?? string.Empty,
                    start.ServerChallenge,
                    probePolicy,
                    serverDirectPolicy?.MaxUnauthenticatedPlaintextTcpAccepts ?? 16,
                    start.ProbeTimeoutMs,
                    deadline.Token,
                    start.DirectAuthV2);
                foreach (var listener in passiveTcp) listener.Stop();
            }

            // Anchor first lease at exact moment Ready is transmitted over control.
            attempt.AnchorFirstLease();
            await SendControlSafeAsync(new Frame(FrameType.PeerDirectReady, JsonProtocolSerializer.Serialize(
                new PeerDirectReadyMessage(start.Binding, start.AttemptSeq, directHandle.HandshakeId, expectedPath))), deadline.Token);

            await ConfirmFirstLeaseAsync(attempt, deadline.Token);
            var prepare = await attempt.WaitPrepareAsync(deadline.Token);

            if (!string.Equals(prepare.HandshakeId, directHandle.HandshakeId, StringComparison.Ordinal) ||
                !attempt.IsFirstLeaseValid() ||
                !Volatile.Read(ref snapshot).Channels.Contains(channel))
            {
                throw new PeerDirectAuthException("Target direct first lease or authorization invalid before target dial.");
            }

            using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, attempt.ActiveToken);

            if (channel.TransportProtocol == "udp")
            {
                using var targetTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                targetTimeout.CancelAfter(TimeSpan.FromSeconds(channel.TargetConnectTimeoutSeconds));
                attempt.RequireValidLease();
                attempt.TargetDialed = true;
                using var udpTarget = await DatagramRelay.ConnectTargetAsync(channel.TargetHost, channel.TargetPort, targetTimeout.Token);
                attempt.RequireValidLease();
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectTargetReady, JsonProtocolSerializer.Serialize(
                    new PeerDirectTargetReadyMessage(start.Binding, start.AttemptSeq, directHandle.HandshakeId, prepare.PreparationId))), deadline.Token);
                activeStarted = true;
                quotaLease.MarkActive();
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);

                var renewTask = RunLeaseRenewalLoopAsync(attempt, start, isTargetSide: true, () => (0, 0, 0), activeCts);
                try
                {
                    await DatagramRelay.RunTargetAsync(directHandle.Stream, udpTarget, channel.UdpIdleTimeoutSeconds, activeCts.Token,
                        ensureLeaseValid: attempt.RequireValidLease);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ProtocolException or QuicException)
                {
                    closeReason = attempt.CancelReason ?? (activeCts.IsCancellationRequested ? "cancelled" : "transport_error");
                }
                finally
                {
                    activeCts.Cancel();
                    try { await renewTask; } catch { }
                }
            }
            else
            {
                using var tcpTarget = new TcpClient();
                using var targetTimeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                targetTimeout.CancelAfter(TimeSpan.FromSeconds(channel.TargetConnectTimeoutSeconds));
                attempt.RequireValidLease();
                attempt.TargetDialed = true;
                await tcpTarget.ConnectAsync(channel.TargetHost, channel.TargetPort, targetTimeout.Token);
                tcpTarget.NoDelay = true;
                attempt.RequireValidLease();
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectTargetReady, JsonProtocolSerializer.Serialize(
                    new PeerDirectTargetReadyMessage(start.Binding, start.AttemptSeq, directHandle.HandshakeId, prepare.PreparationId))), deadline.Token);
                activeStarted = true;
                quotaLease.MarkActive();
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);

                var renewTask = RunLeaseRenewalLoopAsync(attempt, start, isTargetSide: true, () => (0, 0, 0), activeCts);
                try
                {
                    await PeerDirectRelayHelper.RelayDirectTcpStreamAsync(
                        tcpTarget.Client,
                        directHandle.Stream,
                        activeCts.Token,
                        halfCloseDrainTimeout ?? TimeSpan.FromSeconds(300),
                        tcpIdleTimeout ?? TimeSpan.Zero,
                        () => _ = directHandle.DisposeAsync(),
                        isTargetSide: true,
                        ensureLeaseValid: attempt.RequireValidLease);
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ProtocolException or QuicException)
                {
                    closeReason = attempt.CancelReason ?? (activeCts.IsCancellationRequested ? "cancelled" : "transport_error");
                }
                finally
                {
                    activeCts.Cancel();
                    try { await renewTask; } catch { }
                }
            }
        }
        catch (PeerDirectAuthException ex)
        {
            await SendDirectCancelAndAckAsync(start, ex.Message, authFailed: true, CancellationToken.None, attempt.TargetDialed);
        }
        catch (Exception ex) when (!activeStarted)
        {
            logger.LogInformation(ex, "Peer target direct attempt {ConnectionId} ended before active.", start.Binding.ConnectionId);
            if (!attempt.AuthFailed)
                await SendDirectCancelAndAckAsync(start, attempt.CancelReason ?? "probe_failed", authFailed: false, CancellationToken.None, attempt.TargetDialed);
        }
        finally
        {
            foreach (var listener in passiveTcp) listener.Stop();
            if (directHandle is not null) await directHandle.DisposeAsync();
            else foreach (var socket in externalUdp) socket.Dispose();
            if (attempt.LeaseId != Guid.Empty)
            {
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectClosed, JsonProtocolSerializer.Serialize(
                    new PeerDirectClosedMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, closeReason, 0, 0, 0))), CancellationToken.None);
            }
            directAttempts.TryRemove(start.Binding.AttemptId, out _);
            attempt.Dispose();
        }
    }

    private async Task RunLeaseRenewalLoopAsync(
        PeerDirectAgentAttempt attempt,
        PeerDirectStartMessage start,
        bool isTargetSide,
        Func<(long ToTarget, long ToCaller, long Seq)> snapshotBytes,
        CancellationTokenSource activeCts)
    {
        var intervalMs = Math.Max(1000, start.LeaseRenewIntervalSeconds * 1000);
        try
        {
            while (!activeCts.IsCancellationRequested)
            {
                var remaining = attempt.RemainingLeaseMs;
                if (remaining <= 0)
                {
                    attempt.RevokeActive("lease_expired");
                    activeCts.Cancel();
                    return;
                }

                var waitMs = (int)Math.Clamp(Math.Min(intervalMs, Math.Max(100, remaining / 2)), 100, 10_000);
                await Task.Delay(waitMs, activeCts.Token);

                if (attempt.RemainingLeaseMs <= 0)
                {
                    attempt.RevokeActive("lease_expired");
                    activeCts.Cancel();
                    return;
                }

                var waiter = attempt.PrepareRenewalWaiter(out var renewalSeq);
                var (toTarget, toCaller, seq) = snapshotBytes();
                await SendControlSafeAsync(new Frame(FrameType.PeerDirectLeaseRenew, JsonProtocolSerializer.Serialize(
                    new PeerDirectLeaseRenewMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, attempt.LeaseId, toTarget, toCaller, seq, renewalSeq))), activeCts.Token);

                var grant = await waiter.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(500, attempt.RemainingLeaseMs)), activeCts.Token);
                if (attempt.RemainingLeaseMs <= 0 || grant.LeaseId != attempt.LeaseId)
                {
                    attempt.RevokeActive("lease_expired");
                    activeCts.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (activeCts.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            attempt.RevokeActive("lease_renew_failed");
            activeCts.Cancel();
        }
    }

    private async Task ConfirmFirstLeaseAsync(PeerDirectAgentAttempt attempt, CancellationToken cancellationToken)
    {
        var grant = await attempt.WaitFirstLeaseAsync(cancellationToken);
        attempt.RequireValidLease();
        if (attempt.Start.ConfirmFirstLease)
            await SendControlSafeAsync(new Frame(FrameType.PeerDirectLeaseAck, JsonProtocolSerializer.Serialize(
                new PeerDirectLeaseAckMessage(grant.ConnectionId, grant.AttemptId, grant.AttemptSeq, grant.LeaseId))), cancellationToken);
    }

    private async Task SendDirectCancelAndAckAsync(PeerDirectStartMessage start, string reason, bool authFailed, CancellationToken ct, bool targetDialed = false)
    {
        await SendControlSafeAsync(new Frame(FrameType.PeerDirectCancel, JsonProtocolSerializer.Serialize(
            new PeerDirectCancelMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, reason, authFailed))), ct);
        await SendControlSafeAsync(new Frame(FrameType.PeerDirectCancelAck, JsonProtocolSerializer.Serialize(
            new PeerDirectCancelAckMessage(start.Binding.ConnectionId, start.Binding.AttemptId, start.AttemptSeq, TargetDialed: targetDialed))), ct);
    }

    private async Task SendControlSafeAsync(Frame frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { await controlWriter.WriteControlAsync(frame, timeout.Token, sessionToken); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ProtocolException or InvalidOperationException) { }
    }

    private void NoteUdpDrop()
    {
        var total = Interlocked.Increment(ref udpDropped);
        var now = Stopwatch.GetTimestamp();
        var last = Volatile.Read(ref udpDropLogAt);
        if (now - last < Stopwatch.Frequency * 30) return;
        if (Interlocked.CompareExchange(ref udpDropLogAt, now, last) != last) return;
        logger.LogWarning("UDP queue dropped the newest datagram; {DroppedTotal} dropped for this profile since it came online.", total);
    }

    private void Track(Task task)
    {
        var id = Interlocked.Increment(ref taskId);
        active[id] = task;
        _ = task.ContinueWith(completed =>
        {
            active.TryRemove(id, out _);
            if (completed.IsFaulted) logger.LogWarning(completed.Exception, "Peer session task failed.");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var listener in listeners.Values) listener.Stop();
        foreach (var slot in requests.Values)
        {
            slot.InitialResponse.TrySetCanceled();
            slot.FallbackGrant.TrySetCanceled();
        }
        foreach (var attempt in directAttempts.Values)
            attempt.RevokeActive("session_closed");
        var tasks = active.Values.ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested) { }
        }
    }

    private sealed class LocalBinding(OutboundMappingSnapshot mapping, TcpListener? listener, DatagramListener? udp)
    {
        public OutboundMappingSnapshot Mapping { get; } = mapping;
        public TcpListener? Listener { get; } = listener;
        public DatagramListener? Udp { get; } = udp;
        public int Port => Udp?.Port ?? ((IPEndPoint)Listener!.LocalEndpoint).Port;
        public bool Stopped { get; private set; }
        public void Stop() { Stopped = true; Listener?.Stop(); Udp?.Stop(); }
    }

    internal sealed class PeerDataConnection(TcpClient client, Stream transport, FramedDuplexStream framed) : IAsyncDisposable
    {
        public Socket Socket => client.Client;
        public FramedDuplexStream Framed { get; } = framed;
        public void Abort()
        {
            try { client.Dispose(); }
            catch (ObjectDisposedException) { }
        }
        public async ValueTask DisposeAsync() { await transport.DisposeAsync(); client.Dispose(); }
    }
}
