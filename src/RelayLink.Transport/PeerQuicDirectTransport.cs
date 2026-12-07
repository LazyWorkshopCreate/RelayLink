using System.Buffers.Binary;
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
                if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) continue;
                if (PeerProbePolicy.IsAlwaysDenied(ip)) continue;
                var priority = (hasGateway ? 0 : 10) + (nic.Name.StartsWith("br-", StringComparison.OrdinalIgnoreCase) || nic.Name.StartsWith("docker", StringComparison.OrdinalIgnoreCase) || nic.Name.Contains("WSL", StringComparison.OrdinalIgnoreCase) || nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ? 20 : 0);
                results.Add((priority, ip));
            }
        }
        return SelectLocalHostAddresses(results);
    }

    internal static IReadOnlyList<IPAddress> SelectLocalHostAddresses(IEnumerable<(int Priority, IPAddress Address)> candidates)
    {
        var ordered = candidates.OrderBy(candidate => candidate.Priority).Select(candidate => candidate.Address).Distinct().ToArray();
        var firstOfEachFamily = ordered.DistinctBy(address => address.AddressFamily).ToArray();
        return firstOfEachFamily.Concat(ordered.Except(firstOfEachFamily)).Take(6).ToArray();
    }

    public static async Task<IReadOnlyList<IPEndPoint>> ParseStunServersAsync(IEnumerable<string>? servers, CancellationToken cancellationToken)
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
                    var resolved = await Dns.GetHostAddressesAsync(host, cancellationToken);
                    list.AddRange(resolved.Select(address => new IPEndPoint(PeerProbePolicy.NormalizeIp(address), port)));
                }
                catch (SocketException) { }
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

    public static UdpClient CreateExternalUdpSocket(IPAddress? bindAddress = null)
    {
        if (bindAddress is not null || !Socket.OSSupportsIPv6)
            return DatagramRelay.PrepareSocket(new UdpClient(new IPEndPoint(bindAddress ?? IPAddress.Any, 0)));

        var socket = new UdpClient(AddressFamily.InterNetworkV6);
        try
        {
            socket.Client.DualMode = true;
            socket.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            return DatagramRelay.PrepareSocket(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool SupportsAddress(UdpClient socket, IPAddress address) =>
        socket.Client.AddressFamily == address.AddressFamily ||
        socket.Client.AddressFamily == AddressFamily.InterNetworkV6 && socket.Client.DualMode &&
        address.AddressFamily == AddressFamily.InterNetwork;

    public static async Task<IReadOnlyList<PeerDirectCandidate>> GatherUdpCandidatesAsync(
        UdpClient externalSocket,
        IReadOnlyList<string>? allowedInterfaces,
        IReadOnlyList<string>? stunServers,
        int probeTimeoutMs,
        CancellationToken cancellationToken)
    {
        var bound = (IPEndPoint)externalSocket.Client.LocalEndPoint!;
        var addresses = bound.Address.Equals(IPAddress.Any) || bound.Address.Equals(IPAddress.IPv6Any)
            ? PeerCandidateGatherer.GetLocalHostAddresses(allowedInterfaces) : [bound.Address];
        var list = new List<PeerDirectCandidate>();
        foreach (var ip in addresses.Where(address => SupportsAddress(externalSocket, address)))
            list.Add(new PeerDirectCandidate(ip.ToString(), bound.Port, "host", "udp"));

        var stunEndpoints = await PeerCandidateGatherer.ParseStunServersAsync(stunServers, cancellationToken);
        if (stunEndpoints.Count > 0)
        {
            var stunTimeout = TimeSpan.FromMilliseconds(Math.Clamp(probeTimeoutMs / 3, 250, 800));
            foreach (var stun in stunEndpoints.Where(endpoint => SupportsAddress(externalSocket, endpoint.Address)).Take(2))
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
    public static Task<PeerDirectConnectionHandle> ConnectCallerAsync(
        UdpClient externalSocket, Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask, PeerRelayBinding binding,
        int attemptSeq, string accessSecret, string serverChallenge, string expectedTargetCertificateSha256,
        PeerProbePolicy probePolicy, PeerProbeBudgetTracker budgetTracker, int probeTimeoutMs,
        CancellationToken cancellationToken, bool directAuthV2 = false) =>
        ConnectCallerAsync([externalSocket], remoteCandidatesTask, binding, attemptSeq, accessSecret, serverChallenge,
            expectedTargetCertificateSha256, probePolicy, budgetTracker, probeTimeoutMs, cancellationToken, directAuthV2);

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public static async Task<PeerDirectConnectionHandle> ConnectCallerAsync(
        IReadOnlyList<UdpClient> externalSockets,
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        string expectedTargetCertificateSha256,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken,
        bool directAuthV2 = false)
    {
        if (!IsSupported)
            throw new PeerDirectConnectivityException("QUIC is not supported on this host.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var probeDeadlineMs = Environment.TickCount64 + probeTimeoutMs;
        deadline.CancelAfter(probeTimeoutMs);
        var budgetLeases = new List<IDisposable>();
        try
        {
            var remoteCandidates = await remoteCandidatesTask.WaitAsync(deadline.Token);
            var (externalSocket, winningTarget) = await SelectProbeSocketAsync(externalSockets, remoteCandidates, binding.TargetClientId,
                probePolicy, budgetTracker, budgetLeases,
                (socket, allowed, ct) => ProbeAsCallerAsync(socket, allowed, binding, attemptSeq, accessSecret, serverChallenge, probePolicy, budgetTracker, ct),
                probeDeadlineMs, deadline.Token);

            var certMismatch = false;
            var callerLoopback = LoopbackFor(winningTarget.Address);
            var callerAdapter = new UdpClient(new IPEndPoint(callerLoopback, 0));
            var pumpCts = new CancellationTokenSource();
            Task? pumpTask = null;
            QuicConnection? quic = null;
            QuicStream? stream = null;
            try
            {
                var clientOptions = new QuicClientConnectionOptions
                {
                    LocalEndPoint = new IPEndPoint(callerLoopback, 0),
                    RemoteEndPoint = (IPEndPoint)callerAdapter.Client.LocalEndPoint!,
                    DefaultStreamErrorCode = 1,
                    DefaultCloseErrorCode = 1,
                    IdleTimeout = TimeSpan.FromSeconds(120),
                    KeepAliveInterval = TimeSpan.FromSeconds(20),
                    ClientAuthenticationOptions = new SslClientAuthenticationOptions
                    {
                        TargetHost = binding.TargetClientId,
                        ApplicationProtocols = [Alpn],
                        EnabledSslProtocols = SslProtocols.Tls13,
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        {
                            if (certificate is not X509Certificate2 pinned ||
                                DateTime.UtcNow < pinned.NotBefore.ToUniversalTime() || DateTime.UtcNow > pinned.NotAfter.ToUniversalTime())
                            {
                                certMismatch = true;
                                return false;
                            }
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

                var probeReply = CreateCallerProbeResponder(externalSocket, winningTarget, binding, attemptSeq,
                    accessSecret, serverChallenge, budgetTracker, connectTask);
                pumpTask = Task.WhenAll(
                    ForwardUdpLoopAsync(callerAdapter, null, externalSocket, winningTarget, pumpCts.Token),
                    ForwardUdpLoopAsync(externalSocket, winningTarget, callerAdapter, null, pumpCts.Token, probeReply));

                quic = await connectTask;
                foreach (var lease in budgetLeases) lease.Dispose();
                budgetLeases.Clear();
                stream = await quic.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, deadline.Token);

                var callerNonce = RandomNumberGenerator.GetBytes(32);
                await stream.WriteAsync(callerNonce, deadline.Token);
                await stream.FlushAsync(deadline.Token);

                var (targetNonce, targetProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, deadline.Token);
                var expectedTargetProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "target", directAuthV2);
                if (!PeerDirectAuth.FixedEquals(targetProof, expectedTargetProof))
                    throw new PeerDirectAuthException("Target peer direct authentication proof mismatch.");

                var callerProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "caller", directAuthV2);
                await PeerDirectAuth.WriteAuthFrameAsync(stream, callerNonce, callerProof, deadline.Token);

                var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                    binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, callerProof, targetProof, directAuthV2);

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
    public static Task<PeerDirectConnectionHandle> AcceptTargetAsync(
        UdpClient externalSocket, Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask, PeerRelayBinding binding,
        int attemptSeq, string accessSecret, string serverChallenge, X509Certificate2 serverCertificate,
        PeerProbePolicy probePolicy, PeerProbeBudgetTracker budgetTracker, int probeTimeoutMs,
        CancellationToken cancellationToken, bool directAuthV2 = false) =>
        AcceptTargetAsync([externalSocket], remoteCandidatesTask, binding, attemptSeq, accessSecret, serverChallenge,
            serverCertificate, probePolicy, budgetTracker, probeTimeoutMs, cancellationToken, directAuthV2);

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public static async Task<PeerDirectConnectionHandle> AcceptTargetAsync(
        IReadOnlyList<UdpClient> externalSockets,
        Task<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTask,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        X509Certificate2 serverCertificate,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        int probeTimeoutMs,
        CancellationToken cancellationToken,
        bool directAuthV2 = false)
    {
        if (!IsSupported)
            throw new PeerDirectConnectivityException("QUIC is not supported on this host.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var probeDeadlineMs = Environment.TickCount64 + probeTimeoutMs;
        deadline.CancelAfter(probeTimeoutMs);
        var budgetLeases = new List<IDisposable>();
        try
        {
            var remoteCandidates = await remoteCandidatesTask.WaitAsync(deadline.Token);
            var (externalSocket, (winningCaller, initialQuicPacket)) = await SelectProbeSocketAsync(externalSockets, remoteCandidates, binding.CallerClientId,
                probePolicy, budgetTracker, budgetLeases,
                (socket, allowed, ct) => ProbeAsTargetAsync(socket, allowed, binding, attemptSeq, accessSecret, serverChallenge, probePolicy, budgetTracker, ct),
                probeDeadlineMs, deadline.Token);

            foreach (var lease in budgetLeases) lease.Dispose();
            budgetLeases.Clear();

            QuicListener? listener = null;
            UdpClient? targetAdapter = null;
            var pumpCts = new CancellationTokenSource();
            Task? pumpTask = null;
            QuicConnection? quic = null;
            QuicStream? stream = null;
            try
            {
                var targetLoopback = LoopbackFor(winningCaller.Address);
                listener = await QuicListener.ListenAsync(new QuicListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(targetLoopback, 0),
                    ApplicationProtocols = [Alpn],
                    ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                    {
                        DefaultStreamErrorCode = 1,
                        DefaultCloseErrorCode = 1,
                        MaxInboundBidirectionalStreams = 1,
                        IdleTimeout = TimeSpan.FromSeconds(120),
                        KeepAliveInterval = TimeSpan.FromSeconds(20),
                        ServerAuthenticationOptions = new SslServerAuthenticationOptions
                        {
                            ApplicationProtocols = [Alpn],
                            EnabledSslProtocols = SslProtocols.Tls13,
                            ServerCertificate = serverCertificate
                        }
                    })
                }, deadline.Token);

                targetAdapter = new UdpClient(new IPEndPoint(targetLoopback, 0));
                targetAdapter.Connect(listener.LocalEndPoint);
                await targetAdapter.SendAsync(initialQuicPacket, deadline.Token);

                pumpTask = Task.WhenAll(
                    ForwardUdpLoopAsync(targetAdapter, null, externalSocket, winningCaller, pumpCts.Token),
                    ForwardUdpLoopAsync(externalSocket, winningCaller, targetAdapter, null, pumpCts.Token));

                quic = await listener.AcceptConnectionAsync(deadline.Token);
                stream = await quic.AcceptInboundStreamAsync(deadline.Token);

                var callerNonce = new byte[32];
                await stream.ReadExactlyAsync(callerNonce, deadline.Token);

                var targetNonce = RandomNumberGenerator.GetBytes(32);
                var targetProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "target", directAuthV2);
                await PeerDirectAuth.WriteAuthFrameAsync(stream, targetNonce, targetProof, deadline.Token);

                var (callerNonce2, callerProof) = await PeerDirectAuth.ReadAuthFrameAsync(stream, deadline.Token);
                var expectedCallerProof = PeerDirectAuth.ComputeDirectProof(
                    accessSecret, null, binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, "caller", directAuthV2);
                if (!PeerDirectAuth.FixedEquals(callerNonce, callerNonce2) ||
                    !PeerDirectAuth.FixedEquals(callerProof, expectedCallerProof))
                    throw new PeerDirectAuthException("Caller peer direct authentication proof mismatch.");

                var handshakeId = PeerDirectAuth.ComputeDirectHandshakeId(
                    binding, attemptSeq, PeerDirectModes.QuicEncrypted, serverChallenge, callerNonce, targetNonce, callerProof, targetProof, directAuthV2);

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
                if (listener is not null) try { await listener.DisposeAsync(); } catch { }
                pumpCts.Cancel();
                targetAdapter?.Dispose();
                if (pumpTask is not null) try { await pumpTask; } catch { }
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

    internal static async Task<(UdpClient Socket, T Result)> SelectProbeSocketAsync<T>(
        IReadOnlyList<UdpClient> sockets, IReadOnlyList<PeerDirectCandidate> remoteCandidates, string peerId,
        PeerProbePolicy policy, PeerProbeBudgetTracker budget, List<IDisposable> winningLeases,
        Func<UdpClient, IReadOnlyList<IPEndPoint>, CancellationToken, Task<T>> probe, long deadlineMs, CancellationToken ct)
    {
        var endpoints = remoteCandidates.Take(8).Where(candidate => candidate.Transport == "udp")
            .Select(policy.Evaluate).Where(decision => decision.Allowed).Select(decision => decision.NormalizedEndPoint!)
            .Distinct().ToArray();
        var pending = sockets.Where(socket => endpoints.Any(endpoint => SupportsAddress(socket, endpoint.Address))).ToList();
        UdpClient? winner = null;
        try
        {
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var remainingMs = deadlineMs - Environment.TickCount64;
                if (remainingMs <= 0) break;
                var deferred = new List<UdpClient>();
                var wave = new List<(UdpClient Socket, List<IPEndPoint> Endpoints, List<IDisposable> Leases)>();
                foreach (var socket in pending)
                {
                    var allowed = new List<IPEndPoint>();
                    var leases = new List<IDisposable>();
                    var waitingForCapacity = false;
                    foreach (var endpoint in endpoints)
                    {
                        if (!SupportsAddress(socket, endpoint.Address)) continue;
                        if (budget.TryReserve(peerId, endpoint.Address, out var lease, out var rejection))
                        {
                            allowed.Add(endpoint);
                            leases.Add(lease!);
                        }
                        else if (rejection?.EndsWith("_concurrency_exceeded", StringComparison.Ordinal) == true)
                            waitingForCapacity = true;
                    }
                    if (allowed.Count > 0) wave.Add((socket, allowed, leases));
                    else if (waitingForCapacity) deferred.Add(socket);
                }
                if (wave.Count == 0) break;

                using var slice = CancellationTokenSource.CreateLinkedTokenSource(ct);
                // Keep time for interfaces that could not acquire a shared probe slot in this wave.
                slice.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, remainingMs / (deferred.Count + 1))));
                var attempts = wave.Select(item => RunProbeAsync(item.Socket, item.Endpoints, item.Leases, slice.Token)).ToList();
                try
                {
                    var running = new List<Task<(UdpClient Socket, T Result, List<IDisposable> Leases)>>(attempts);
                    while (running.Count > 0)
                    {
                        var completed = await Task.WhenAny(running);
                        running.Remove(completed);
                        try
                        {
                            var selected = await completed;
                            ct.ThrowIfCancellationRequested();
                            winner = selected.Socket;
                            winningLeases.AddRange(selected.Leases);
                            return (winner, selected.Result);
                        }
                        catch (OperationCanceledException) when (slice.IsCancellationRequested && !ct.IsCancellationRequested) { }
                        catch (Exception ex) when (ex is PeerDirectConnectivityException or SocketException) { }
                    }
                }
                finally
                {
                    await slice.CancelAsync();
                    await ((Task)Task.WhenAll(attempts)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    foreach (var item in wave)
                        if (item.Socket != winner)
                            foreach (var lease in item.Leases) lease.Dispose();
                }
                pending = deferred;
            }

            ct.ThrowIfCancellationRequested();
            throw new PeerDirectConnectivityException("No policy-allowed UDP probe succeeded.");
        }
        finally
        {
            foreach (var socket in sockets)
                if (socket != winner) socket.Dispose();
        }

        async Task<(UdpClient Socket, T Result, List<IDisposable> Leases)> RunProbeAsync(
            UdpClient socket, IReadOnlyList<IPEndPoint> allowed, List<IDisposable> leases, CancellationToken token) =>
            (socket, await probe(socket, allowed, token), leases);
    }

    internal static IPAddress LoopbackFor(IPAddress peerAddress) =>
        PeerProbePolicy.NormalizeIp(peerAddress).AddressFamily == AddressFamily.InterNetwork && Socket.OSSupportsIPv4
            ? IPAddress.Loopback : IPAddress.IPv6Loopback;

    internal static bool IsApprovedProbePeer(IPEndPoint remote, IReadOnlyList<IPEndPoint> approved, PeerProbePolicy probePolicy) =>
        approved.Any(candidate => candidate.Address.Equals(remote.Address)) &&
        probePolicy.Evaluate(remote.Address.ToString(), remote.Port).Allowed;

    private static async Task<IPEndPoint> ProbeAsCallerAsync(
        UdpClient socket,
        IReadOnlyList<IPEndPoint> candidates,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var ping = BuildProbePacket(ProbeKindCallerPing, binding, attemptSeq, accessSecret, serverChallenge, "caller", nonce);
        var pong = BuildProbePacket(ProbeKindCallerPong, binding, attemptSeq, accessSecret, serverChallenge, "caller", nonce);

        await foreach (var (packet, remote) in ReceiveProbesAsync(socket, candidates, ping, budgetTracker, binding.TargetClientId, cancellationToken))
        {
            if (!IsApprovedProbePeer(remote, candidates, probePolicy) ||
                !TryParseProbePacket(packet, binding, attemptSeq, accessSecret, serverChallenge, "target", out var kind, out _))
                continue;
            if (kind == ProbeKindTargetPong) return remote;
            if (kind == ProbeKindTargetPing && budgetTracker.TryChargeSend(binding.TargetClientId, remote.Address))
            {
                await socket.SendAsync(pong, remote, cancellationToken);
                return remote;
            }
        }
        throw new PeerDirectConnectivityException("Caller UDP probe timed out.");
    }

    private static async Task<(IPEndPoint Endpoint, byte[] InitialQuicPacket)> ProbeAsTargetAsync(
        UdpClient socket,
        IReadOnlyList<IPEndPoint> candidates,
        PeerRelayBinding binding,
        int attemptSeq,
        string accessSecret,
        string serverChallenge,
        PeerProbePolicy probePolicy,
        PeerProbeBudgetTracker budgetTracker,
        CancellationToken cancellationToken)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var ping = BuildProbePacket(ProbeKindTargetPing, binding, attemptSeq, accessSecret, serverChallenge, "target", nonce);
        var pong = BuildProbePacket(ProbeKindTargetPong, binding, attemptSeq, accessSecret, serverChallenge, "target", nonce);
        var verifiedPeers = new HashSet<IPEndPoint>();

        await foreach (var (packet, remote) in ReceiveProbesAsync(socket, candidates, ping, budgetTracker, binding.CallerClientId, cancellationToken))
        {
            if (TryParseProbePacket(packet, binding, attemptSeq, accessSecret, serverChallenge, "caller", out var kind, out _))
            {
                if (kind is not (ProbeKindCallerPing or ProbeKindCallerPong) ||
                    !IsApprovedProbePeer(remote, candidates, probePolicy))
                    continue;
                if (verifiedPeers.Count >= 8 && !verifiedPeers.Contains(remote)) continue;
                verifiedPeers.Add(remote);
                if (kind == ProbeKindCallerPing && budgetTracker.TryChargeSend(binding.CallerClientId, remote.Address))
                    await socket.SendAsync(pong, remote, cancellationToken);
            }
            else if (packet.Length >= 1200 && (packet[0] & 0x80) != 0 && verifiedPeers.Contains(remote))
            {
                return (remote, packet);
            }
        }
        throw new PeerDirectConnectivityException("Target UDP probe timed out.");
    }

    private static async IAsyncEnumerable<(byte[] Packet, IPEndPoint Remote)> ReceiveProbesAsync(
        UdpClient socket, IReadOnlyList<IPEndPoint> candidates, byte[] ping,
        PeerProbeBudgetTracker budgetTracker, string peerId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var receiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(120));
        await SendAllAsync(socket, candidates, ping, cancellationToken);
        Task<UdpReceiveResult>? receive = null;
        var tickTask = tick.WaitForNextTickAsync(cancellationToken).AsTask();
        try
        {
            while (true)
            {
                receive ??= socket.ReceiveAsync(receiveCancellation.Token).AsTask();
                if (await Task.WhenAny(receive, tickTask) == tickTask)
                {
                    if (!await tickTask) break;
                    await SendAllAsync(socket, candidates.Where(candidate => budgetTracker.TryChargeSend(peerId, candidate.Address)), ping, cancellationToken);
                    tickTask = tick.WaitForNextTickAsync(cancellationToken).AsTask();
                    continue;
                }

                var completed = receive;
                receive = null;
                UdpReceiveResult packet;
                try { packet = await completed; }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested) { continue; }
                // No receive is pending while the consumer decides whether to hand the socket to QUIC.
                yield return (packet.Buffer, NormalizeEndPoint(packet.RemoteEndPoint));
            }
        }
        finally
        {
            if (receive is not null)
            {
                await receiveCancellation.CancelAsync();
                await ((Task)receive).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static async Task SendAllAsync(UdpClient socket, IEnumerable<IPEndPoint> targets, byte[] payload, CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            try { await socket.SendAsync(payload, target, cancellationToken); }
            catch (SocketException) { }
        }
    }

    internal static Func<byte[], CancellationToken, ValueTask> CreateCallerProbeResponder(
        UdpClient socket, IPEndPoint target, PeerRelayBinding binding, int attemptSeq, string accessSecret,
        string serverChallenge, PeerProbeBudgetTracker budget, Task connectTask)
    {
        var pong = BuildProbePacket(ProbeKindCallerPong, binding, attemptSeq, accessSecret, serverChallenge,
            "caller", RandomNumberGenerator.GetBytes(32));
        return async (packet, ct) =>
        {
            if (!connectTask.IsCompleted &&
                TryParseProbePacket(packet, binding, attemptSeq, accessSecret, serverChallenge, "target", out var kind, out _) &&
                kind == ProbeKindTargetPing && budget.TryChargeSend(binding.TargetClientId, target.Address))
            {
                try { await socket.SendAsync(pong, target, ct); }
                catch (SocketException) { }
            }
        };
    }

    internal static async Task ForwardUdpLoopAsync(UdpClient source, IPEndPoint? allowedRemote, UdpClient destination,
        IPEndPoint? destinationRemote, CancellationToken cancellationToken, Func<byte[], CancellationToken, ValueTask>? onProbe = null)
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
                    if (IsProbePacket(packet.Buffer))
                    {
                        if (onProbe is not null) await onProbe(packet.Buffer, cancellationToken);
                        continue;
                    }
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

    internal static byte[] BuildProbePacket(byte kind, PeerRelayBinding binding, int attemptSeq, string accessSecret, string serverChallenge, string role, byte[] nonce)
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
