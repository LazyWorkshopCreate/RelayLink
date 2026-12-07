using System.Net;
using System.Net.Http.Json;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using RelayLink.Agent;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;
using RelayLink.Testing;
using RelayLink.Transport;

namespace RelayLink.IntegrationTests;

public sealed class PeerDirectIntegrationTests
{
    public sealed class QuicFactAttribute : FactAttribute
    {
        public QuicFactAttribute()
        {
#if PEER_TLS_TESTS
            if (!PeerQuicDirectTransport.IsSupported) Skip = "QUIC is unavailable on this host.";
#else
            Skip = "Opt in on a TLS-capable host with -p:EnablePeerTlsTests=true.";
#endif
        }
    }

    public sealed class QuicTheoryAttribute : TheoryAttribute
    {
        public QuicTheoryAttribute() => Skip = new QuicFactAttribute().Skip;
    }

    [QuicTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Prefer_direct_quic_routes_tcp_and_udp(bool udp) =>
        VerifyPreferredRouteAsync(encryption: true, udp, allowDirect: true);

#if PEER_TLS_TESTS
    [Theory]
#else
    [Theory(Skip = "Opt in on a TLS-capable host with -p:EnablePeerTlsTests=true.")]
#endif
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public Task Prefer_direct_routes_plaintext_and_same_mode_fallback(bool encryption, bool udp, bool allowDirect) =>
        VerifyPreferredRouteAsync(encryption, udp, allowDirect);

    private static async Task VerifyPreferredRouteAsync(bool encryption, bool udp, bool allowDirect)
    {
        using var fixture = new DirectFixture();
        await fixture.StartAsync(encryption: encryption, udp: udp, allowDirect: allowDirect);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await fixture.WaitOnlineAsync(deadline.Token);

        var expectedPath = !allowDirect
            ? PeerTransportPaths.Relay
            : encryption ? PeerTransportPaths.DirectQuic : PeerTransportPaths.DirectTcp;

        if (!udp)
        {
            using var caller = await fixture.ConnectLocalAsync(deadline.Token);
            var stream = caller.GetStream();
            var payload = RandomNumberGenerator.GetBytes(64 * 1024);
            await stream.WriteAsync(payload, deadline.Token);
            caller.Client.Shutdown(SocketShutdown.Send);
            var echoed = new byte[payload.Length];
            await stream.ReadExactlyAsync(echoed, deadline.Token);
            Assert.Equal(payload, echoed);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }
        else
        {
            using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            socket.Client.SendBufferSize = 128 * 1024;
            socket.Connect(IPAddress.Loopback, fixture.LocalPort);
            foreach (var size in new[] { 0, 1, 32769, 65507 })
            {
                var payload = RandomNumberGenerator.GetBytes(size);
                await socket.SendAsync(payload, deadline.Token);
                var received = await socket.ReceiveAsync(deadline.Token);
                Assert.Equal(payload, received.Buffer);
                // Ensure no duplicate datagram is queued (e.g. from direct->relay UDP queue handoff).
                using var shortWait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                shortWait.CancelAfter(120);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await socket.ReceiveAsync(shortWait.Token));
            }
        }

        // Verify audit & channel metrics distinguish direct vs same-mode relay cleanly.
        var (openedPath, openedEncrypted) = await fixture.WaitAuditOpenAsync(deadline.Token);
        Assert.Equal(expectedPath, openedPath);
        Assert.Equal(encryption, openedEncrypted);

        var channelStats = await fixture.GetChannelStatsAsync(deadline.Token);
        if (allowDirect)
        {
            Assert.Equal(0, channelStats.GetProperty("peerCiphertextToTarget").GetInt64());
            Assert.Equal(0, channelStats.GetProperty("peerCiphertextToCaller").GetInt64());
            Assert.True(channelStats.GetProperty("peerDirectOpenedTotal").GetInt64() >= 1);
        }
        else
        {
            Assert.True(channelStats.GetProperty("peerCiphertextToTarget").GetInt64() > 0);
            Assert.Equal(0, channelStats.GetProperty("peerDirectOpenedTotal").GetInt64());
        }
    }

    [QuicFact]
    public async Task Quic_internal_adapter_can_connect_over_native_ipv6_loopback()
    {
        if (!Socket.OSSupportsIPv6 || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return;
        using var dir = new TestDirectory("relaylink-direct-quic-ipv6-loopback-");
        using var identity = AgentIdentity.LoadOrCreate(Path.Combine(dir.Path, "target.pfx"), "target");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var loopback = PeerQuicDirectTransport.LoopbackFor(IPAddress.IPv6Loopback);
        Assert.Equal(IPAddress.IPv6Loopback, loopback);
        using var adapter = new UdpClient(new IPEndPoint(loopback, 0));
        Assert.Equal(AddressFamily.InterNetworkV6, adapter.Client.AddressFamily);
        SslApplicationProtocol alpn = new("relaylink-test");
        var serverOptions = new QuicServerConnectionOptions
        {
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = 0,
            ServerAuthenticationOptions = new() { ApplicationProtocols = [alpn], ServerCertificate = identity.Certificate }
        };
        var connectionOptions = ValueTask.FromResult(serverOptions);
        await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(loopback, 0),
            ApplicationProtocols = [alpn],
            ConnectionOptionsCallback = (_, _, _) => connectionOptions
        }, deadline.Token);
        var accepting = listener.AcceptConnectionAsync(deadline.Token).AsTask();
        await using var caller = await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            LocalEndPoint = new IPEndPoint(loopback, 0),
            RemoteEndPoint = listener.LocalEndPoint,
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = 0,
            ClientAuthenticationOptions = new()
            {
                ApplicationProtocols = [alpn],
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                    certificate.GetCertHashString(HashAlgorithmName.SHA256) == identity.Certificate.GetCertHashString(HashAlgorithmName.SHA256)
            }
        }, deadline.Token);
        await using var target = await accepting;
        Assert.Equal(loopback, ((IPEndPoint)target.RemoteEndPoint).Address);
    }

    [QuicFact]
    public async Task Quic_direct_rejects_a_different_pinned_certificate()
    {
        using var dir = new TestDirectory("relaylink-direct-authfail-");
        using var expected = AgentIdentity.LoadOrCreate(Path.Combine(dir.Path, "target.pfx"), "target");
        using var presented = AgentIdentity.LoadOrCreate(Path.Combine(dir.Path, "wrong.pfx"), "wrong");
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var policy = new PeerProbePolicy(PeerCandidateGatherer.GetLocalHostAddresses().Select(HostCidr));
        var budget = new PeerProbeBudgetTracker(60, 8, 30, 4);
        var binding = CreateBinding(encrypted: true);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var callerUdp = PeerQuicDirectTransport.CreateExternalUdpSocket();
        using var targetUdp = PeerQuicDirectTransport.CreateExternalUdpSocket();
        var callerCandidates = await PeerQuicDirectTransport.GatherUdpCandidatesAsync(callerUdp, null, null, 3000, deadline.Token);
        var targetCandidates = await PeerQuicDirectTransport.GatherUdpCandidatesAsync(targetUdp, null, null, 3000, deadline.Token);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var targetTask = PeerQuicDirectTransport.AcceptTargetAsync(
                targetUdp, Task.FromResult(callerCandidates), binding, 1, secret, challenge,
                presented.Certificate, policy, budget, 4000, deadline.Token);
            var callerTask = PeerQuicDirectTransport.ConnectCallerAsync(
                callerUdp, Task.FromResult(targetCandidates), binding, 1, secret, challenge,
                expected.Fingerprint, policy, budget, 4000, deadline.Token);

            try { await Assert.ThrowsAsync<PeerDirectAuthException>(() => callerTask); }
            finally { await ((Task)targetTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        }
    }

#if PEER_TLS_TESTS
    [Theory]
#else
    [Theory(Skip = "Opt in on a TLS-capable host with -p:EnablePeerTlsTests=true.")]
#endif
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plain_direct_accepts_authenticated_peer_despite_another_pending_socket(bool wrongKey)
    {
        var address = PeerCandidateGatherer.GetLocalHostAddresses().First();
        await VerifyPlainDirectAsync(address, wrongKey);
    }

    public sealed class NativeIpv6FactAttribute : FactAttribute
    {
        public NativeIpv6FactAttribute()
        {
            if (!PeerCandidateGatherer.GetLocalHostAddresses().Any(ip => ip.AddressFamily == AddressFamily.InterNetworkV6))
                Skip = "No routable, unscoped IPv6 address is assigned to this host.";
        }
    }

    [NativeIpv6Fact]
    public Task Plain_direct_over_native_ipv6() =>
        VerifyPlainDirectAsync(PeerCandidateGatherer.GetLocalHostAddresses()
            .First(ip => ip.AddressFamily == AddressFamily.InterNetworkV6), wrongKey: false);

    private static async Task VerifyPlainDirectAsync(IPAddress address, bool wrongKey)
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var policy = new PeerProbePolicy([HostCidr(address)]);
        var budget = new PeerProbeBudgetTracker(60, 8, 30, 4);
        var binding = CreateBinding(encrypted: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(address, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var pending = new TcpClient(address.AddressFamily);
        await pending.ConnectAsync(address, endpoint.Port, deadline.Token);
        using var pendingSecond = new TcpClient(address.AddressFamily);
        await pendingSecond.ConnectAsync(address, endpoint.Port, deadline.Token);

        using var idleListener = new TcpListener(IPAddress.Loopback, 0);
        idleListener.Start();
        var accept = PeerPlainTcpDirectTransport.AcceptTargetAsync(
            [idleListener, listener], binding, 1, secret, key, challenge, policy, 2, 4000, deadline.Token, directAuthV2: true);
        var connect = PeerPlainTcpDirectTransport.ConnectCallerAsync(
            Task.FromResult<IReadOnlyList<PeerDirectCandidate>>([new(address.ToString(), endpoint.Port, "host", "tcp")]),
            binding, 1, secret, wrongKey ? challenge : key, challenge, policy, budget, 4000, deadline.Token, directAuthV2: true);
        if (wrongKey)
        {
            await Assert.ThrowsAsync<PeerDirectAuthException>(() => connect);
            await deadline.CancelAsync();
            await ((Task)accept).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return;
        }

        await using var caller = await connect;
        await using var target = await accept;
        Assert.Equal(caller.HandshakeId, target.HandshakeId);
        await caller.Stream.WriteAsync(new byte[] { 42 }, deadline.Token);
        var payload = new byte[1];
        await target.Stream.ReadExactlyAsync(payload, deadline.Token);
        Assert.Equal(42, payload[0]);
    }

    private static PeerRelayBinding CreateBinding(bool encrypted) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "caller", "target", "map", "ch", "tcp", encrypted);

    private static string HostCidr(IPAddress ip) => $"{ip}/{(ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32)}";

    [QuicFact]
    public async Task Server_restart_preserves_direct_lease_quota_until_conservative_expiry()
    {
        using var fixture = new DirectFixture();
        await fixture.StartAsync(
            encryption: true,
            udp: false,
            allowDirect: true,
            maxGlobalConnections: 1,
            leaseDurationSeconds: 5,
            leaseRenewIntervalSeconds: 2);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await fixture.WaitOnlineAsync(deadline.Token);

        using var conn1 = await fixture.ConnectLocalAsync(deadline.Token);
        var stream1 = conn1.GetStream();
        await stream1.WriteAsync(new byte[] { 1, 2, 3, 4 }, deadline.Token);

        // Wait until live connection is active over direct_quic
        var connId = await fixture.WaitActiveDirectConnectionAsync(deadline.Token);

        // Crash / kill Server process cleanly without graceful close
        await fixture.KillAndRestartServerAsync(deadline.Token);
        await fixture.WaitOnlineAsync(deadline.Token, expected: 2);

        // Immediately after restart (while lease 5s + 2s margin is active), MaxConnections=1 must reject a 2nd connection!
        using (var blocked = await fixture.ConnectLocalAsync(deadline.Token))
        {
            var blockedStream = blocked.GetStream();
            await blockedStream.WriteAsync(new byte[] { 9, 9 }, deadline.Token);
            var buf = new byte[16];
            try
            {
                var read = await blockedStream.ReadAsync(buf, deadline.Token);
                Assert.Equal(0, read);
            }
            catch (IOException)
            {
                // Local socket aborted immediately when Server rejected CapacityExceeded.
            }
        }

        // Wait past conservative expiry (5s lease + 2s safety margin + buffer)
        await Task.Delay(TimeSpan.FromSeconds(8), deadline.Token);

        // Recovered occupancy must now be released and a new direct connection succeeds!
        using (var conn2 = await fixture.ConnectLocalAsync(deadline.Token))
        {
            var s2 = conn2.GetStream();
            var ping = RandomNumberGenerator.GetBytes(128);
            await s2.WriteAsync(ping, deadline.Token);
            conn2.Client.Shutdown(SocketShutdown.Send);
            var echoed = new byte[ping.Length];
            await s2.ReadExactlyAsync(echoed, deadline.Token);
            Assert.Equal(ping, echoed);
        }

        // Verify single terminal close audit row with server_restart_lease_expired for conn1
        var closeCount = await fixture.CountCloseAuditEventsAsync(connId, "server_restart_lease_expired");
        Assert.Equal(1, closeCount);
    }

    [QuicFact]
    public async Task Admin_disconnect_revokes_active_direct_connection_immediately()
    {
        using var fixture = new DirectFixture();
        await fixture.StartAsync(encryption: true, udp: false, allowDirect: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await fixture.WaitOnlineAsync(deadline.Token);

        using var conn = await fixture.ConnectLocalAsync(deadline.Token);
        var stream = conn.GetStream();
        await stream.WriteAsync(new byte[] { 42 }, deadline.Token);

        var connId = await fixture.WaitActiveDirectConnectionAsync(deadline.Token);
        await fixture.DisconnectViaAdminAsync("visited", "private", connId, deadline.Token);

        var buf = new byte[16];
        var read = await stream.ReadAsync(buf, deadline.Token);
        Assert.Equal(0, read);
    }

    private sealed class DirectFixture : IDisposable
    {
        private readonly TestDirectory storage = new("relaylink-direct-e2e-");
        private readonly string directory;
        private readonly TcpListener target = new(IPAddress.Loopback, 0);
        private readonly UdpClient udpTarget = DatagramRelay.PrepareSocket(new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)));
        private readonly List<Process> processes = [];
        private readonly List<System.Text.StringBuilder> processLogs = [];
        private readonly Dictionary<int, TcpListener> heldPorts = [];
        private string caPath = string.Empty;
        private string serverPath = string.Empty;
        private string auditPath = string.Empty;
        private int stunPort;

        public DirectFixture()
        {
            directory = storage.Path;
            target.Start();
            _ = EchoTcpAsync();
            _ = EchoUdpAsync();
            TunnelPort = AllocatePort();
            DataPort = AllocatePort();
            DashboardPort = AllocatePort();
            ProxyPort = AllocatePort();
            AgentDashboardPort = AllocatePort();
            VisitedDashboardPort = AllocatePort();
            stunPort = AllocateUdpPort();
        }

        public int TunnelPort { get; }
        public int DataPort { get; }
        public int DashboardPort { get; }
        public int ProxyPort { get; }
        public int AgentDashboardPort { get; }
        public int VisitedDashboardPort { get; }
        public int LocalPort { get; private set; }

        private int AllocatePort()
        {
            var holder = new TcpListener(IPAddress.Loopback, 0);
            holder.Start();
            var port = ((IPEndPoint)holder.LocalEndpoint).Port;
            heldPorts[port] = holder;
            return port;
        }

        private static int AllocateUdpPort()
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        }

        public async Task StartAsync(
            bool encryption,
            bool udp,
            bool allowDirect,
            int maxGlobalConnections = 50,
            int leaseDurationSeconds = 30,
            int leaseRenewIntervalSeconds = 10)
        {
            var clientsDir = Directory.CreateDirectory(Path.Combine(directory, "clients")).FullName;
            var visitedDir = Directory.CreateDirectory(Path.Combine(directory, "visited")).FullName;
            var callerDir = Directory.CreateDirectory(Path.Combine(directory, "caller")).FullName;
            var visitedState = Directory.CreateDirectory(Path.Combine(visitedDir, "state", "primary")).FullName;
            var targetPort = udp
                ? ((IPEndPoint)udpTarget.Client.LocalEndPoint!).Port
                : ((IPEndPoint)target.LocalEndpoint).Port;

            var visitedSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var callerSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var accessSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var fingerprint = CreateIdentity(Path.Combine(visitedState, "identity.pfx"));

            var hostIps = PeerCandidateGatherer.GetLocalHostAddresses();
            Assert.NotEmpty(hostIps);
            var allowedCidrs = allowDirect ? hostIps.Select(HostCidr).ToArray() : Array.Empty<string>();
            var primaryIp = hostIps[0].ToString();

            var clientMax = Math.Min(30, maxGlobalConnections);
            var clientPendingMax = Math.Min(20, clientMax);
            var channelMax = Math.Min(10, clientMax);
            var visited = new ClientConfiguration(1, "visited", "Visited", true, visitedSecret, clientMax, clientPendingMax,
                [new ChannelConfiguration("private", "Private", true, "127.0.0.1", ProxyPort, "127.0.0.1", targetPort, channelMax, 5)
                {
                    AuthorizedClientsOnly = true,
                    AccessSecret = accessSecret,
                    TransportProtocol = udp ? "udp" : "tcp",
                    EndToEndEncryptionEnabled = encryption,
                    PeerRoutingPolicy = PeerRoutingPolicies.PreferDirect
                }])
            { E2eCertificateSha256 = fingerprint };

            var caller = new ClientConfiguration(1, "caller", "Caller", true, callerSecret, clientMax, clientPendingMax, [])
            { OutboundMappings = [new OutboundMappingConfiguration("to-visited", true, "127.0.0.1", "visited", "private", accessSecret, fingerprint)] };

            var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            await File.WriteAllTextAsync(Path.Combine(clientsDir, "visited.json"), JsonSerializer.Serialize(visited, json));
            await File.WriteAllTextAsync(Path.Combine(clientsDir, "caller.json"), JsonSerializer.Serialize(caller, json));

            caPath = Path.Combine(directory, "ca.pem");
            var certPath = Path.Combine(directory, "server.pem");
            var keyPath = Path.Combine(directory, "server.key");
            CreateOuterCert(caPath, certPath, keyPath);

            auditPath = Path.Combine(directory, "audit.db");
            var serverConfig = new ServerConfiguration(1,
                new TunnelConfiguration("127.0.0.1", TunnelPort, true, certPath, keyPath, 10, 15, 45) { DataPort = DataPort },
                new DashboardConfiguration("127.0.0.1", DashboardPort, 5, new DashboardAdminConfiguration("admin", PasswordHash(), 60)),
                clientsDir,
                new LimitsConfiguration(maxGlobalConnections, Math.Min(maxGlobalConnections, 20), 50, 10, 20, 120, 300),
                new HistoryConfiguration(true, Path.Combine(directory, "traffic.db")))
            {
                Audit = new AuditConfiguration(auditPath),
                Update = new UpdateConfiguration { Enabled = false },
                PeerDirect = new PeerDirectConfiguration
                {
                    Enabled = true,
                    ProbeTimeoutMs = 3000,
                    LeaseDurationSeconds = leaseDurationSeconds,
                    LeaseRenewIntervalSeconds = leaseRenewIntervalSeconds,
                    StunListenAddress = primaryIp,
                    StunListenPort = stunPort,
                    StunServers = [$"{primaryIp}:{stunPort}"],
                    AllowedCidrs = allowedCidrs,
                    AllowedPortRanges = ["1024-65535"]
                }
            };
            serverPath = Path.Combine(directory, "server.json");
            await File.WriteAllTextAsync(serverPath, JsonSerializer.Serialize(serverConfig, json));

            ReleaseAllHeldPorts();
            StartProcess(typeof(ConfigurationLoader).Assembly.Location, serverPath);
            await WaitReadyAsync();

            await File.WriteAllTextAsync(Path.Combine(visitedDir, "agent.json"), AgentJson("visited", visitedSecret));
            await File.WriteAllTextAsync(Path.Combine(callerDir, "agent.json"), AgentJson("caller", callerSecret));
            StartProcess(typeof(ControlSessionWorker).Assembly.Location, Path.Combine(visitedDir, "agent.json"));
            StartProcess(typeof(ControlSessionWorker).Assembly.Location, Path.Combine(callerDir, "agent.json"));
        }

        public async Task KillAndRestartServerAsync(CancellationToken ct)
        {
            var serverProc = processes[0];
            if (!serverProc.HasExited)
            {
                serverProc.Kill(entireProcessTree: true);
                await serverProc.WaitForExitAsync(ct);
            }
            processes.RemoveAt(0);
            SqliteConnection.ClearAllPools();
            StartProcess(typeof(ConfigurationLoader).Assembly.Location, serverPath);
            // Insert back at index 0 for clarity
            var restarted = processes[^1];
            processes.RemoveAt(processes.Count - 1);
            processes.Insert(0, restarted);
            await WaitReadyAsync();
        }

        public async Task WaitOnlineAsync(CancellationToken ct, int expected = 2)
        {
            using var http = new HttpClient();
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var ov = await http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{DashboardPort}/api/v1/overview", ct);
                    if (ov.GetProperty("clientsOnline").GetInt32() == expected && TryReadPort("to-visited", out var port))
                    {
                        LocalPort = port;
                        return;
                    }
                }
                catch { }
                await Task.Delay(100, ct);
            }
            throw new TimeoutException("Timed out waiting for direct fixture online.");
        }

        public async Task<TcpClient> ConnectLocalAsync(CancellationToken ct)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, LocalPort, ct);
            return client;
        }

        public async Task<Guid> WaitActiveDirectConnectionAsync(CancellationToken ct)
        {
            using var http = new HttpClient();
            while (!ct.IsCancellationRequested)
            {
                var doc = await http.GetFromJsonAsync<JsonElement>(
                    $"http://127.0.0.1:{DashboardPort}/api/v1/clients/visited/channels/private/connections", ct);
                foreach (var item in doc.GetProperty("connections").EnumerateArray())
                {
                    if (item.GetProperty("state").GetString() == "direct")
                        return item.GetProperty("connectionId").GetGuid();
                }
                await Task.Delay(100, ct);
            }
            throw new TimeoutException("Timed out waiting for active direct connection.");
        }

        public async Task DisconnectViaAdminAsync(string clientId, string channelId, Guid connectionId, CancellationToken ct)
        {
            using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
            using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{DashboardPort}") };
            var loginResp = await http.PostAsJsonAsync("/api/v1/admin/session", new { username = "admin", password = "test-password" }, ct);
            loginResp.EnsureSuccessStatusCode();
            var session = await loginResp.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            var csrf = session.GetProperty("csrfToken").GetString()!;
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/admin/clients/{clientId}/channels/{channelId}/connections/{connectionId}");
            req.Headers.Add("X-RelayLink-CSRF", csrf);
            var delResp = await http.SendAsync(req, ct);
            delResp.EnsureSuccessStatusCode();
        }

        public async Task<JsonElement> GetChannelStatsAsync(CancellationToken ct)
        {
            using var http = new HttpClient();
            var doc = await http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{DashboardPort}/api/v1/clients/visited/channels", ct);
            return doc.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channelId").GetString() == "private");
        }

        public async Task<(string? TransportPath, bool? Encrypted)> WaitAuditOpenAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = auditPath, Mode = SqliteOpenMode.ReadOnly }.ToString());
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT transport_path, encrypted FROM audit_event WHERE event_type = 'peer_connection_opened' ORDER BY occurred_at_utc DESC LIMIT 1;";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    var path = reader.IsDBNull(0) ? null : reader.GetString(0);
                    bool? enc = reader.IsDBNull(1) ? null : reader.GetInt64(1) != 0;
                    return (path, enc);
                }
                await Task.Delay(100, ct);
            }
            return (null, null);
        }

        public async Task<long> CountCloseAuditEventsAsync(Guid connectionId, string reasonCode)
        {
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = auditPath, Mode = SqliteOpenMode.ReadOnly }.ToString());
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM audit_event WHERE event_type = 'peer_connection_closed' AND connection_id = $cid AND reason_code = $reason;";
            cmd.Parameters.AddWithValue("$cid", connectionId.ToString());
            cmd.Parameters.AddWithValue("$reason", reasonCode);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
        }

        private bool TryReadPort(string mappingId, out int port)
        {
            port = 0;
            var path = Path.Combine(directory, "caller", "state", "primary", "ports.json");
            if (!File.Exists(path)) return false;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                if (!doc.RootElement.TryGetProperty(mappingId, out var val)) return false;
                port = val.GetInt32();
                return port > 0;
            }
            catch { return false; }
        }

        private async Task WaitReadyAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var http = new HttpClient();
            while (!deadline.IsCancellationRequested)
            {
                try
                {
                    var resp = await http.GetAsync($"http://127.0.0.1:{DashboardPort}/health/ready", deadline.Token);
                    if (resp.IsSuccessStatusCode) return;
                }
                catch { }
                await Task.Delay(100, deadline.Token);
            }
            throw new TimeoutException("Server failed to become ready.");
        }

        private string AgentJson(string clientId, string secret) => JsonSerializer.Serialize(new
        {
            dashboardPort = clientId == "caller" ? AgentDashboardPort : VisitedDashboardPort,
            servers = new[]
            {
                new
                {
                    profileId = "primary",
                    serverHost = "127.0.0.1",
                    serverPort = TunnelPort,
                    dataPort = DataPort,
                    clientId,
                    secret,
                    useTls = true,
                    trustedCaPemBase64 = Convert.ToBase64String(File.ReadAllBytes(caPath)),
                    reconnect = new { initialDelaySeconds = 1, maxDelaySeconds = 2, permanentErrorDelaySeconds = 2 }
                }
            }
        });

        private void StartProcess(string assembly, string configPath)
        {
            var proc = Process.Start(new ProcessStartInfo("dotnet", $"\"{assembly}\" --config \"{configPath}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var log = new System.Text.StringBuilder();
            proc.OutputDataReceived += (_, a) => { if (a.Data is not null) lock (log) log.AppendLine(a.Data); };
            proc.ErrorDataReceived += (_, a) => { if (a.Data is not null) lock (log) log.AppendLine(a.Data); };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            processes.Add(proc);
            processLogs.Add(log);
        }

        private void ReleaseAllHeldPorts()
        {
            foreach (var listener in heldPorts.Values)
            {
                listener.Stop();
                listener.Dispose();
            }
            heldPorts.Clear();
        }

        private async Task EchoTcpAsync()
        {
            try
            {
                while (true)
                {
                    var client = await target.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        using (var mem = new MemoryStream())
                        {
                            await client.GetStream().CopyToAsync(mem);
                            await client.GetStream().WriteAsync(mem.ToArray());
                            client.Client.Shutdown(SocketShutdown.Send);
                        }
                    });
                }
            }
            catch { }
        }

        private async Task EchoUdpAsync()
        {
            try
            {
                while (true)
                {
                    var pkt = await udpTarget.ReceiveAsync();
                    await udpTarget.SendAsync(pkt.Buffer, pkt.RemoteEndPoint);
                }
            }
            catch { }
        }

        private static string CreateIdentity(string path)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=RelayLink-visited", key, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
            var now = DateTimeOffset.UtcNow;
            using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12));
            return Convert.ToHexString(SHA256.HashData(cert.RawData));
        }

        private static void CreateOuterCert(string caPath, string certPath, string keyPath)
        {
            using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var rootReq = new CertificateRequest("CN=RelayLink Direct Test CA", rootKey, HashAlgorithmName.SHA256);
            rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            var now = DateTimeOffset.UtcNow;
            using var root = rootReq.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(31));
            File.WriteAllText(caPath, root.ExportCertificatePem());

            using var srvKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var srvReq = new CertificateRequest("CN=127.0.0.1", srvKey, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            srvReq.CertificateExtensions.Add(san.Build());
            srvReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            srvReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            srvReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], true));
            using var srv = srvReq.Create(root, now.AddMinutes(-5), now.AddDays(30), RandomNumberGenerator.GetBytes(16));
            File.WriteAllText(certPath, srv.ExportCertificatePem());
            File.WriteAllText(keyPath, srvKey.ExportPkcs8PrivateKeyPem());
        }

        private static string PasswordHash()
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var hash = Rfc2898DeriveBytes.Pbkdf2("test-password", salt, 100_000, HashAlgorithmName.SHA256, 32);
            return $"PBKDF2-SHA256$100000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        }

        public void Dispose()
        {
            target.Stop();
            udpTarget.Dispose();
            ReleaseAllHeldPorts();
            foreach (var p in processes)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                p.Dispose();
            }
            SqliteConnection.ClearAllPools();
            storage.Dispose();
        }
    }
}
