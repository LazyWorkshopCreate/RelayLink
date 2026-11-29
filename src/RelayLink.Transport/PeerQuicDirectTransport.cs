using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RelayLink.Protocol;

namespace RelayLink.Transport;

public sealed class PeerDirectConnectionHandle : IAsyncDisposable
{
    private readonly Func<ValueTask> disposeAsync;
    private int disposed;

    public PeerDirectConnectionHandle(Stream stream, string handshakeId, Func<ValueTask> disposeAsync)
    {
        Stream = stream;
        HandshakeId = handshakeId;
        this.disposeAsync = disposeAsync;
    }

    public Stream Stream { get; }
    public string HandshakeId { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return ValueTask.CompletedTask;
        return disposeAsync();
    }
}

public static class PeerCandidateGatherer
{
    public static IReadOnlyList<IPAddress> GetLocalHostAddresses(IReadOnlyList<string>? allowedInterfaces = null)
    {
        var allowedSet = allowedInterfaces is { Count: > 0 }
            ? new HashSet<string>(allowedInterfaces, StringComparer.OrdinalIgnoreCase)
            : null;
        var results = new List<(int Priority, IPAddress Address)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (allowedSet is not null && !allowedSet.Contains(nic.Name) && !allowedSet.Contains(nic.Id)) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch { continue; }
            var hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
            foreach (var unicast in props.UnicastAddresses)
            {
                var ip = PeerProbePolicy.NormalizeIp(unicast.Address);
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                if (PeerProbePolicy.IsAlwaysDenied(ip)) continue;
                var priority = (hasGateway ? 0 : 10) + (nic.Name.StartsWith("br-", StringComparison.OrdinalIgnoreCase) || nic.Name.StartsWith("docker", StringComparison.OrdinalIgnoreCase) || nic.Name.Contains("WSL", StringComparison.OrdinalIgnoreCase) || nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ? 20 : 0);
                results.Add((priority, ip));
            }
        }
        return results.OrderBy(r => r.Priority).Select(r => r.Address).Distinct().Take(6).ToArray();
    }

    public static IReadOnlyList<IPEndPoint> ParseStunServers(IEnumerable<string>? servers)
    {
        if (servers is null) return [];
        var list = new List<IPEndPoint>();
        foreach (var raw in servers)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            string host;
            int port;
            if (trimmed.StartsWith('['))
            {
                var close = trimmed.IndexOf(']');
                if (close < 2 || close + 2 > trimmed.Length || trimmed[close + 1] != ':') continue;
                host = trimmed[1..close];
                if (!int.TryParse(trimmed[(close + 2)..], out port)) continue;
            }
            else
            {
                var colon = trimmed.LastIndexOf(':');
                if (colon <= 0 || colon + 1 >= trimmed.Length) continue;
                host = trimmed[..colon];
                if (!int.TryParse(trimmed[(colon + 1)..], out port)) continue;
            }
            if (port is < 1 or > 65535) continue;
            if (IPAddress.TryParse(host, out var ip))
            {
                list.Add(new IPEndPoint(PeerProbePolicy.NormalizeIp(ip), port));
            }
            else
            {
                try
                {
                    var resolved = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (resolved is not null) list.Add(new IPEndPoint(resolved, port));
                }
                catch { }
            }
        }
        return list;
    }
}

public static class PeerQuicDirectTransport
{
    private static readonly byte[] ProbeMagic = "RLKP"u8.ToArray();
    private const byte ProbeKindCallerPing = 1;
    private const byte ProbeKindTargetPong = 2;
    private const byte ProbeKindTargetPing = 3;
    private const byte ProbeKindCallerPong = 4;
    private const int ProbePacketLength = 89;
    private static readonly SslApplicationProtocol Alpn = new("relaylink-peer-v1");

    public static bool IsSupported
    {
        get
        {
            try
            {
                return (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
                       QuicListener.IsSupported && QuicConnection.IsSupported;
            }
            catch
            {
                return false;
            }
        }
    }

    public static UdpClient CreateExternalUdpSocket() =>
        DatagramRelay.PrepareSocket(new UdpClient(new IPEndPoint(IPAddress.Any, 0)));

    public static async Task<IReadOnlyList<PeerDirectCandidate>> GatherUdpCandidatesAsync(
        UdpClient externalSocket,
        IReadOnlyList<string>? allowedInterfaces,
        IReadOnlyList<string>? stunServers,
        int probeTimeoutMs,
        CancellationToken cancellationToken)
    {
        var port = ((IPEndPoint)externalSocket.Client.LocalEndPoint!).Port;
        var list = new List<PeerDirectCandidate>();
        foreach (var ip in PeerCandidateGatherer.GetLocalHostAddresses(allowedInterfaces))
            list.Add(new PeerDirectCandidate(ip.ToString(), port, "host", "udp"));

        var stunEndpoints = PeerCandidateGatherer.ParseStunServers(stunServers);
        if (stunEndpoints.Count > 0)
        {
            var stunTimeout = TimeSpan.FromMilliseconds(Math.Clamp(probeTimeoutMs / 3, 250, 800));
            foreach (var stun in stunEndpoints.Take(2))
            {
                var reflexive = await StunUdpClient.DiscoverReflexiveAsync(externalSocket, stun, stunTimeout, cancellationToken);
                if (reflexive is not null)
                {
                    var ipText = PeerProbePolicy.NormalizeIp(reflexive.Address).ToString();
                    if (!list.Any(c => c.Address == ipText && c.Port == reflexive.Port))
                        list.Add(new PeerDirectCandidate(ipText, reflexive.Port, "srflx", "udp"));
                    break;
                }
            }
        }

        return list.Take(8).ToArray();
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public static async Task<PeerDirectConnectionHandle> ConnectCallerAsync(
        UdpClient externalSocket,
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        string expectedTargetCertificateSha256,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken)
    {
        if (!IsSupported)
            throw new PeerDirectConnectivityException("QUIC is not supported on this host.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(probeTimeoutMs);
        var budgetLeases = new List<IDisposable>();
        try
        {
            var remoteCandidates = await remoteCandidatesTask.WaitAsync(deadline.Token);
            var allowedTargets = FilterAndReserveCandidates(remoteCandidates, "udp", binding.TargetClientId, probePolicy, budgetTracker, budgetLeases);
            if (allowedTargets.Count == 0)
                throw new PeerDirectConnectivityException("No policy-allowed UDP peer direct candidates.");

            var winningTarget = await ProbeAsCallerAsync(externalSocket, allowedTargets, binding, attemptSeq, accessSecret, serverChallenge, deadline.Token);

            // Release probe budget leases once handshake switches to active QUIC socket forwarding.
            foreach (var lease in budgetLeases) lease.Dispose();
            budgetLeases.Clear();

            var certMismatch = false;
            var callerAdapter = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var pumpCts = new CancellationTokenSource();
            Task? pumpTask = null;
            QuicConnection? quic = null;
            QuicStream? stream = null;
            try
            {
                var clientOptions = new QuicClientConnectionOptions
                {
                    LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    RemoteEndPoint = (IPEndPoint)callerAdapter.Client.LocalEndPoint!,
                    DefaultStreamErrorCode = 1,
                    DefaultCloseErrorCode = 1,
                    IdleTimeout = TimeSpan.FromSeconds(120),
                    ClientAuthenticationOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = binding.TargetClientId,
                        ApplicationProtocols = [Alpn],
                        EnabledSslProtocols = SslProtocols.Tls13,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        {
                            if (certificate is null) { certMismatch = true; return false; }
                            var sha = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
                            if (!string.Equals(sha, expectedTargetCertificateSha256, StringComparison.OrdinalIgnoreCase))
                            {
                                certMismatch = true;
                                return false;
                            }
                            return true;
                        }
                    }
                };

                var connectTask = QuicConnection.ConnectAsync(clientOptions, deadline.Token).AsTask();
                var first = await callerAdapter.ReceiveAsync(deadline.Token);
                callerAdapter.Connect(first.RemoteEndPoint);
                await externalSocket.SendAsync(first.Buffer, winningTarget, deadline.Token);

                pumpTask = Task.WhenAll(
                    ForwardUdpLoopAsync(callerAdapter, null, externalSocket, winningTarget, pumpCts.Token),
                    ForwardUdpLoopAsync(externalSocket, winningTarget, callerAdapter, null, pumpCts.Token));

                quic = await connectTask;
                stream = await quic.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, deadline.Token);

                var callerNonce = RandomNumberGenerator.GetBytes(32);
                await stream.WriteAsync(callerNonce, deadline.Token);
                await stream.FlushAsync(deadline.Token);

                var (targetNonce, targetProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, deadline.Token);
                var expectedTargetProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "target");
                if (!PeerDirectAuth.FixedEquals(targetProof, expectedTargetProof))
                    throw new PeerDirectAuthException("Target peer direct authentication proof mismatch.");

                var callerProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "caller");
                await PeerDirectAuth.WriteAuthFrameAsync(stream, callerNonce, callerProof, deadline.Token);

                var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                    binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, callerProof, targetProof);

                var ownedAdapter = callerAdapter;
                // Transfer ownership out of the local 'using' variable.
                return new PeerDirectConnectionHandle(stream, handshakeId, async () =>
                {
                    try { await stream.DisposeAsync(); } catch { }
                    try { await quic.DisposeAsync(); } catch { }
                    pumpCts.Cancel();
                    try { ownedAdapter.Dispose(); } catch { }
                    try { externalSocket.Dispose(); } catch { }
                    if (pumpTask is not null)
                        try { await pumpTask; } catch { }
                    pumpCts.Dispose();
                });
            }
            catch (Exception ex)
            {
                if (stream is not null) try { await stream.DisposeAsync(); } catch { }
                if (quic is not null) try { await quic.DisposeAsync(); } catch { }
                pumpCts.Cancel();
                try { callerAdapter.Dispose(); } catch { }
                if (pumpTask is not null) try { await pumpTask; } catch { }
                pumpCts.Dispose();
                if (ex is PeerDirectAuthException) throw;
                if (certMismatch || (ex is AuthenticationException))
                    throw new PeerDirectAuthException("Target QUIC certificate fingerprint verification failed.");
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                throw new PeerDirectConnectivityException("Caller QUIC direct connection failed.", ex);
            }
        }
        finally
        {
            foreach (var lease in budgetLeases) lease.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public static async Task<PeerDirectConnectionHandle> AcceptTargetAsync(
        UdpClient externalSocket,
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        X509Certificate2 serverCertificate,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken)
    {
        if (!IsSupported)
            throw new PeerDirectConnectivityException("QUIC is not supported on this host.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(probeTimeoutMs);
        var budgetLeases = new List<IDisposable>();
        try
        {
            var remoteCandidates = await remoteCandidatesTask.WaitAsync(deadline.Token);
            var allowedCallers = FilterAndReserveCandidates(remoteCandidates, "udp", binding.CallerClientId, probePolicy, budgetTracker, budgetLeases);
            if (allowedCallers.Count == 0)
                throw new PeerDirectConnectivityException("No policy-allowed UDP peer direct candidates.");

            var (winningCaller, initialQuicPacket) = await ProbeAsTargetAsync(
                externalSocket, allowedCallers, binding, attemptSeq, accessSecret, serverChallenge, probePolicy, deadline.Token);

            foreach (var lease in budgetLeases) lease.Dispose();
            budgetLeases.Clear();

            var listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ApplicationProtocols = [Alpn],
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultStreamErrorCode = 1,
                    DefaultCloseErrorCode = 1,
                    MaxInboundBidirectionalStreams = 1,
                    IdleTimeout = TimeSpan.FromSeconds(120),
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ApplicationProtocols = [Alpn],
                        EnabledSslProtocols = SslProtocols.Tls13,
                        ServerCertificate = serverCertificate
                    }
                })
            }, deadline.Token);

            var targetAdapter = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            targetAdapter.Connect(listener.LocalEndPoint);
            if (initialQuicPacket is not null)
                await targetAdapter.SendAsync(initialQuicPacket, deadline.Token);

            var pumpCts = new CancellationTokenSource();
            var pumpTask = Task.WhenAll(
                ForwardUdpLoopAsync(targetAdapter, null, externalSocket, winningCaller, pumpCts.Token),
                ForwardUdpLoopAsync(externalSocket, winningCaller, targetAdapter, null, pumpCts.Token));

            QuicConnection? quic = null;
            QuicStream? stream = null;
            try
            {
                quic = await listener.AcceptConnectionAsync(deadline.Token);
                stream = await quic.AcceptInboundStreamAsync(deadline.Token);

                var callerNonce = new byte[32];
                await stream.ReadExactlyAsync(callerNonce, deadline.Token);

                var targetNonce = RandomNumberGenerator.GetBytes(32);
                var targetProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "target");
                await PeerDirectAuth.WriteAuthFrameAsync(stream, targetNonce, targetProof, deadline.Token);

                var (callerNonce2, callerProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, deadline.Token);
                var expectedCallerProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "caller");
                if (!PeerDirectAuth.FixedEquals(callerNonce, callerNonce2) ||
                    !PeerDirectAuth.FixedEquals(callerProof, expectedCallerProof))
                    throw new PeerDirectAuthException("Caller peer direct authentication proof mismatch.");

                var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                    binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, callerProof, targetProof);

                return new PeerDirectConnectionHandle(stream, handshakeId, async () =>
                {
                    try { await stream.DisposeAsync(); } catch { }
                    try { await quic.DisposeAsync(); } catch { }
                    try { await listener.DisposeAsync(); } catch { }
                    pumpCts.Cancel();
                    try { targetAdapter.Dispose(); } catch { }
                    try { externalSocket.Dispose(); } catch { }
                    try { await pumpTask; } catch { }
                    pumpCts.Dispose();
                });
            }
            catch (Exception ex)
            {
                if (stream is not null) try { await stream.DisposeAsync(); } catch { }
                if (quic is not null) try { await quic.DisposeAsync(); } catch { }
                try { await listener.DisposeAsync(); } catch { }
                pumpCts.Cancel();
                try { targetAdapter.Dispose(); } catch { }
                try { await pumpTask; } catch { }
                pumpCts.Dispose();
                if (ex is PeerDirectAuthException) throw;
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                throw new PeerDirectConnectivityException("Target QUIC direct accept failed.", ex);
            }
        }
        finally
        {
            foreach (var lease in budgetLeases) lease.Dispose();
        }
    }

    private static List<IPEndPoint> FilterAndReserveCandidates(
        IReadOnlyList<PeerDirectCandidate> candidates,
        string expectedTransport,
        string remotePeerId,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        List<IDisposable> budgetLeases)
    {
        var list = new List<IPEndPoint>();
        var seen = new HashSet<IPEndPoint>();
        foreach (var candidate in candidates.Take(8))
        {
            if (!string.Equals(candidate.Transport, expectedTransport, StringComparison.Ordinal)) continue;
            var decision = probePolicy.Evaluate(candidate);
            if (!decision.Allowed || decision.NormalizedEndPoint is not { } endpoint) continue;
            if (!seen.Add(endpoint)) continue;
            if (!budgetTracker.TryReserve(remotePeerId, endpoint.Address, out var lease, out _)) continue;
            budgetLeases.Add(lease!);
            list.Add(endpoint);
        }
        return list;
    }

    private static async Task<IPEndPoint> ProbeAsCallerAsync(
        UdpClient socket,
        IReadOnlyList<IPEndPoint> candidates,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var ping = BuildProbePacket(ProbeKindCallerPing, binding, attemptSeq, accessSecret, serverChallenge, "caller", nonce);
        var pong = BuildProbePacket(ProbeKindCallerPong, binding, attemptSeq, accessSecret, serverChallenge, "caller", nonce);

        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(120));
        await SendAllAsync(socket, candidates, ping, cancellationToken);

        var receiveTask = socket.ReceiveAsync(cancellationToken).AsTask();
        var tickTask = tick.WaitForNextTickAsync(cancellationToken).AsTask();
        while (true)
        {
            var done = await Task.WhenAny(receiveTask, tickTask);
            if (done == tickTask)
            {
                if (!await tickTask) break;
                tickTask = tick.WaitForNextTickAsync(cancellationToken).AsTask();
                await SendAllAsync(socket, candidates, ping, cancellationToken);
                continue;
            }

            UdpReceiveResult packet;
            try
            {
                packet = await receiveTask;
                receiveTask = socket.ReceiveAsync(cancellationToken).AsTask();
            }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested)
            {
                receiveTask = socket.ReceiveAsync(cancellationToken).AsTask();
                continue;
            }

            var remote = NormalizeEndPoint(packet.RemoteEndPoint);
            if (!TryParseProbePacket(packet.Buffer, binding, attemptSeq, accessSecret, serverChallenge, "target", out var kind, out _))
                continue;
            if (!candidates.Any(c => c.Address.Equals(remote.Address) && c.Port == remote.Port))
                continue;

            if (kind == ProbeKindTargetPong)
                return remote;
            if (kind == ProbeKindTargetPing)
            {
                await socket.SendAsync(pong, remote, cancellationToken);
                return remote;
            }
        }
        throw new PeerDirectConnectivityException("Caller UDP probe timed out.");
    }

    private static async Task<(IPEndPoint Endpoint, byte[]? InitialQuicPacket)> ProbeAsTargetAsync(
        UdpClient socket,
        IReadOnlyList<IPEndPoint> candidates,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var ping = BuildProbePacket(ProbeKindTargetPing, binding, attemptSeq, accessSecret, serverChallenge, "target", nonce);
        var pong = BuildProbePacket(ProbeKindTargetPong, binding, attemptSeq, accessSecret, serverChallenge, "target", nonce);
        var verifiedPeers = new ConcurrentDictionary<IPEndPoint, byte>();
        IPEndPoint? confirmed = null;

        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(120));
        await SendAllAsync(socket, candidates, ping, cancellationToken);
        var receiveTask = socket.ReceiveAsync(cancellationToken).AsTask();
        var tickTask = tick.WaitForNextTickAsync(cancellationToken).AsTask();

        while (true)
        {
            var done = await Task.WhenAny(receiveTask, tickTask);
            if (done == tickTask)
            {
                if (!await tickTask) break;
                tickTask = tick.WaitForNextTickAsync(cancellationToken).AsTask();
                await SendAllAsync(socket, candidates, ping, cancellationToken);
                continue;
            }

            UdpReceiveResult packet;
            try
            {
                packet = await receiveTask;
                receiveTask = socket.ReceiveAsync(cancellationToken).AsTask();
            }
            catch (SocketException) when (!cancellationToken.IsCancellationRequested)
            {
                receiveTask = socket.ReceiveAsync(cancellationToken).AsTask();
                continue;
            }

            var remote = NormalizeEndPoint(packet.RemoteEndPoint);
            if (TryParseProbePacket(packet.Buffer, binding, attemptSeq, accessSecret, serverChallenge, "caller", out var kind, out _))
            {
                if (!probePolicy.Evaluate(remote.Address.ToString(), remote.Port).Allowed)
                    continue;
                verifiedPeers[remote] = 1;
                if (kind == ProbeKindCallerPing)
                    await socket.SendAsync(pong, remote, cancellationToken);
                if (kind == ProbeKindCallerPong)
                    confirmed = remote;
                continue;
            }

            // First non-RLKP datagram from a verified peer or nominated candidate is QUIC Initial.
            if (verifiedPeers.ContainsKey(remote) || (confirmed is not null && confirmed.Equals(remote)) ||
                candidates.Any(c => c.Address.Equals(remote.Address) && c.Port == remote.Port))
            {
                return (remote, packet.Buffer);
            }
        }
        throw new PeerDirectConnectivityException("Target UDP probe timed out.");
    }

    private static async Task SendAllAsync(UdpClient socket, IReadOnlyList<IPEndPoint> targets, byte[] payload, CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            try { await socket.SendAsync(payload, target, cancellationToken); }
            catch (SocketException) { }
        }
    }

    private static async Task ForwardUdpLoopAsync(UdpClient source, IPEndPoint? allowedRemote, UdpClient destination, IPEndPoint? destinationRemote, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try
                {
                    packet = await source.ReceiveAsync(cancellationToken);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.NetworkReset or SocketError.MessageSize)
                {
                    continue;
                }
                if (allowedRemote is not null)
                {
                    var remote = NormalizeEndPoint(packet.RemoteEndPoint);
                    if (!remote.Equals(allowedRemote)) continue;
                    if (IsProbePacket(packet.Buffer)) continue;
                }
                if (destinationRemote is not null)
                    await destination.SendAsync(packet.Buffer, destinationRemote, cancellationToken);
                else
                    await destination.SendAsync(packet.Buffer, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static IPEndPoint NormalizeEndPoint(IPEndPoint endpoint) =>
        new(PeerProbePolicy.NormalizeIp(endpoint.Address), endpoint.Port);

    private static byte[] BuildProbePacket(byte kind, PeerRelayBinding binding, int attemptSeq, string accessSecret, string serverChallenge, string role, byte[] nonce)
    {
        var packet = new byte[ProbePacketLength];
        ProbeMagic.CopyTo(packet, 0);
        packet[4] = kind;
        binding.ConnectionId.TryWriteBytes(packet.AsSpan(5, 16));
        binding.AttemptId.TryWriteBytes(packet.AsSpan(21, 16));
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(37, 4), attemptSeq);
        nonce.CopyTo(packet.AsSpan(41, 32));
        var mac = PeerDirectAuth.ComputeProbeMac(accessSecret, binding, attemptSeq, serverChallenge, role, kind, nonce);
        mac.CopyTo(packet.AsSpan(73, 16));
        return packet;
    }

    private static bool IsProbePacket(ReadOnlySpan<byte> buffer) =>
        buffer.Length == ProbePacketLength && buffer[..4].SequenceEqual(ProbeMagic);

    private static bool TryParseProbePacket(
        ReadOnlySpan<byte> buffer,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        string expectedSenderRole,
        out byte kind,
        out byte[] nonce)
    {
        kind = 0;
        nonce = [];
        if (buffer.Length != ProbePacketLength || !buffer[..4].SequenceEqual(ProbeMagic)) return false;
        kind = buffer[4];
        var connectionId = new Guid(buffer.Slice(5, 16));
        var attemptId = new Guid(buffer.Slice(21, 16));
        var seq = BinaryPrimitives.ReadInt32BigEndian(buffer.Slice(37, 4));
        if (connectionId != binding.ConnectionId || attemptId != binding.AttemptId || seq != attemptSeq)
            return false;
        nonce = buffer.Slice(41, 32).ToArray();
        var expectedMac = PeerDirectAuth.ComputeProbeMac(accessSecret, binding, attemptSeq, serverChallenge, expectedSenderRole, kind, nonce);
        return PeerDirectAuth.FixedEquals(buffer.Slice(73, 16), expectedMac);
    }
}
