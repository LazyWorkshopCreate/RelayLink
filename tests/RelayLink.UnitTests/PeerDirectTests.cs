using System.Net;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RelayLink.Agent;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;
using RelayLink.Testing;
using RelayLink.Transport;

namespace RelayLink.UnitTests;

public sealed class PeerDirectTests
{
    private sealed class FakeSuspendClock(long initialMs = 1_000_000) : ISuspendAwareClock
    {
        public bool IsSupported => true;
        public long CurrentMs { get; set; } = initialMs;
        public long NowMilliseconds() => CurrentMs;
    }

    [Fact]
    public void Probe_policy_rejects_special_hostnames_and_unallowlisted_private_ips()
    {
        var serverEndpoint = new IPEndPoint(IPAddress.Parse("198.51.100.10"), 7443);
        // Use a public documentation test CIDR excluded anyway, or test a real public exclusion.
        var publicExcluded = new IPEndPoint(IPAddress.Parse("1.1.1.1"), 7443);
        var policy = new PeerProbePolicy([], ["10000-20000"], [serverEndpoint, publicExcluded]);

        Assert.False(policy.Evaluate("example.com", 15000).Allowed);
        Assert.False(policy.Evaluate("127.0.0.1", 15000).Allowed);
        Assert.False(policy.Evaluate("::1", 15000).Allowed);
        Assert.False(policy.Evaluate("::ffff:127.0.0.1", 15000).Allowed);
        Assert.False(policy.Evaluate("0.0.0.0", 15000).Allowed);
        Assert.False(policy.Evaluate("255.255.255.255", 15000).Allowed);
        Assert.False(policy.Evaluate("224.0.0.1", 15000).Allowed);
        Assert.False(policy.Evaluate("169.254.1.5", 15000).Allowed);
        Assert.False(policy.Evaluate("fe80::1%12", 15000).Allowed);
        Assert.False(policy.Evaluate("192.168.99.5", 15000).Allowed);
        Assert.False(policy.Evaluate("::ffff:192.168.99.5", 15000).Allowed);
        Assert.False(policy.Evaluate("10.0.0.5", 15000).Allowed);
        Assert.False(policy.Evaluate("1.1.1.1", 7443).Allowed);
        Assert.False(policy.Evaluate("8.8.8.8", 80).Allowed); // Outside allowed port range 10000-20000
        Assert.True(policy.Evaluate("8.8.8.8", 15000).Allowed);

        var lanAllowed = new PeerProbePolicy(["192.168.99.0/24"], ["10000-65535"], [publicExcluded]);
        Assert.True(lanAllowed.Evaluate("192.168.99.22", 45000).Allowed);
        var mappedAllowed = lanAllowed.Evaluate("::ffff:192.168.99.22", 45000);
        Assert.True(mappedAllowed.Allowed);
        Assert.Equal(IPAddress.Parse("192.168.99.22"), mappedAllowed.NormalizedEndPoint!.Address);
        Assert.False(lanAllowed.Evaluate("10.0.0.5", 45000).Allowed);
        Assert.False(lanAllowed.Evaluate("::ffff:127.0.0.1", 45000).Allowed);
    }

    [Fact]
    public void Cross_session_probe_budget_enforces_peer_and_dest_ip_limits()
    {
        var now = 10_000L;
        var tracker = new PeerProbeBudgetTracker(
            maxProbesPerMinutePerPeer: 3,
            maxConcurrentProbesPerPeer: 2,
            maxProbesPerMinutePerDestIp: 2,
            maxConcurrentProbesPerDestIp: 1,
            () => now);

        var dest = IPAddress.Parse("192.168.99.22");
        Assert.True(tracker.TryReserve("peer-a", dest, out var lease1, out _));
        // Dest IP concurrent limit is 1 across peers
        Assert.False(tracker.TryReserve("peer-b", IPAddress.Parse("::ffff:192.168.99.22"), out _, out var destReason));
        Assert.Contains("dest_ip_probe_budget_concurrency_exceeded", destReason);
        lease1!.Dispose();

        // Second probe to dest from peer-b allowed, third in same minute hits dest rate limit (2/min)
        Assert.True(tracker.TryReserve("peer-b", dest, out var lease2, out _));
        lease2!.Dispose();
        Assert.False(tracker.TryReserve("peer-c", dest, out _, out var rateReason));
        Assert.Contains("dest_ip_probe_budget_rate_exceeded", rateReason);

        // Advance past 60s window
        now += 61_000;
        Assert.True(tracker.TryReserve("peer-a", IPAddress.Parse("8.8.8.8"), out var p1, out _));
        Assert.True(tracker.TryReserve("peer-a", IPAddress.Parse("8.8.4.4"), out var p2, out _));
        // Peer-a concurrency limit is 2
        Assert.False(tracker.TryReserve("peer-a", IPAddress.Parse("1.1.1.1"), out _, out var peerReason));
        Assert.Contains("peer_probe_budget_concurrency_exceeded", peerReason);
        p1!.Dispose();
        p2!.Dispose();
    }

    [Fact]
    public void Stun_protocol_roundtrips_ipv4_and_ipv6_and_rejects_malformed()
    {
        var req = StunProtocol.CreateBindingRequest(out var txId);
        Assert.True(StunProtocol.TryParseBindingRequest(req, out var parsedTxId));
        Assert.Equal(txId, parsedTxId);

        var epV4 = new IPEndPoint(IPAddress.Parse("203.0.113.42"), 51234);
        var respV4 = StunProtocol.CreateBindingSuccessResponse(txId, epV4);
        Assert.True(StunProtocol.TryParseBindingSuccessResponse(respV4, txId, out var mappedV4));
        Assert.Equal(epV4, mappedV4);

        var epV6 = new IPEndPoint(IPAddress.Parse("2001:db8::99"), 61000);
        var respV6 = StunProtocol.CreateBindingSuccessResponse(txId, epV6);
        Assert.True(StunProtocol.TryParseBindingSuccessResponse(respV6, txId, out var mappedV6));
        Assert.Equal(epV6, mappedV6);

        // Mismatched txId and garbage rejected
        Assert.False(StunProtocol.TryParseBindingSuccessResponse(respV4, RandomNumberGenerator.GetBytes(12), out _));
        Assert.False(StunProtocol.TryParseBindingRequest(new byte[8], out _));
        Assert.False(StunProtocol.TryParseBindingRequest(new byte[600], out _));
    }

    [Fact]
    public void Peer_direct_auth_proofs_bind_mode_secret_and_ephemeral_key()
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var bindKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var callerNonce = RandomNumberGenerator.GetBytes(32);
        var targetNonce = RandomNumberGenerator.GetBytes(32);
        var binding = new PeerRelayBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "caller", "target", "map", "ch", "tcp", false);

        var tProof = PeerDirectAuth.ComputeDirectProof(secret, bindKey, binding, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, "target");
        var cProof = PeerDirectAuth.ComputeDirectProof(secret, bindKey, binding, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, "caller");
        var wrongKey = PeerDirectAuth.ComputeDirectProof(secret, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), binding, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, "caller");
        var wrongMode = PeerDirectAuth.ComputeDirectProof(secret, bindKey, binding, 1, PeerDirectModes.QuicEncrypted, challenge, callerNonce, targetNonce, "caller");

        Assert.False(PeerDirectAuth.FixedEquals(cProof, wrongKey));
        Assert.False(PeerDirectAuth.FixedEquals(cProof, wrongMode));
        var h1 = PeerDirectAuth.ComputeDirectHandshakeId(binding, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, cProof, tProof);
        var h2 = PeerDirectAuth.ComputeDirectHandshakeId(binding, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, cProof, tProof);
        Assert.Equal(h1, h2);
        Assert.Equal(64, h1.Length);
    }

    [Fact]
    public void Suspend_aware_clock_jump_invalidates_first_lease()
    {
        var clock = new FakeSuspendClock(50_000);
        var start = new PeerDirectStartMessage(
            new PeerRelayBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "c", "t", "m", "ch", "tcp", true),
            1, PeerDirectModes.QuicEncrypted, "chal", 3000, LeaseDurationSeconds: 10, LeaseRenewIntervalSeconds: 3);
        using var cts = new CancellationTokenSource();
        var attempt = new PeerDirectAgentAttempt(start, isTarget: true, clock, cts.Token);
        attempt.AnchorFirstLease();
        Assert.True(attempt.IsFirstLeaseValid());

        // Simulate 11 seconds OS sleep before Target dials local service.
        clock.CurrentMs += 11_000;
        Assert.False(attempt.IsFirstLeaseValid());
        attempt.Dispose();
    }

    [Fact]
    public void Config_and_serializer_enforce_relay_defaults_and_backward_compat()
    {
        var defaultChannel = new ChannelConfiguration("c1", "C1", true, "0.0.0.0", 9000, "127.0.0.1", 9001, 10, 5);
        Assert.Equal(PeerRoutingPolicies.RelayOnly, defaultChannel.PeerRoutingPolicy);
        Assert.True(defaultChannel.EndToEndEncryptionEnabled);

        using var dir = new TestDirectory("relaylink-direct-cfg-");
        var clientsDir = Path.Combine(dir.Path, "clients");
        Directory.CreateDirectory(clientsDir);
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var accessSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        // Reject preferDirect on public (non-authorized) channel
        var invalidClient = new ClientConfiguration(1, "node-a", "Node A", true, secret, 20, 10,
            [new ChannelConfiguration("pub", "Pub", true, "127.0.0.1", 19001, "127.0.0.1", 19002, 5, 5)
            { AuthorizedClientsOnly = false, PeerRoutingPolicy = PeerRoutingPolicies.PreferDirect }]);
        File.WriteAllText(Path.Combine(clientsDir, "node-a.json"), System.Text.Json.JsonSerializer.Serialize(invalidClient,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
        var server = new ServerConfiguration(1,
            new TunnelConfiguration("127.0.0.1", 7443, false, "", "", 10, 15, 45),
            new DashboardConfiguration("127.0.0.1", 18080, 5, new DashboardAdminConfiguration("admin", "hash", 60)),
            clientsDir,
            new LimitsConfiguration(100, 20, 50, 10, 20, 120, 300),
            null);
        var serverPath = Path.Combine(dir.Path, "server.json");
        File.WriteAllText(serverPath, System.Text.Json.JsonSerializer.Serialize(server,
            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));

        var loader = new ConfigurationLoader();
        Assert.Throws<ConfigurationException>(() => loader.Load(serverPath));

        // Verify v3/v4 JSON stripping omits peer direct fields
        var snapshot = new ClientConfigSnapshot("a", "A", 10, 5,
            [new ChannelSnapshot("ch", "CH", true, "127.0.0.1", 80, 5, 5)
            { AuthorizedClientsOnly = true, PeerRoutingPolicy = PeerRoutingPolicies.PreferDirect, AccessSecret = accessSecret }]);
        var v4Bytes = JsonProtocolSerializer.Serialize(snapshot, 4);
        var v4Json = System.Text.Encoding.UTF8.GetString(v4Bytes);
        Assert.DoesNotContain("peerRoutingPolicy", v4Json);

        var accepted = new RegisterAcceptedMessage(Guid.NewGuid(), new string('A', 64), snapshot, 15, 45)
        { PeerDirectQuicReady = true, PeerDirectPlainTcpReady = true, PeerDirectPolicy = new PeerDirectPolicySnapshot([], [], 3000, 30, 10, [], 60, 8, 30, 4, 16) };
        var v4Accepted = System.Text.Encoding.UTF8.GetString(JsonProtocolSerializer.Serialize(accepted, 4));
        Assert.DoesNotContain("peerDirectQuicReady", v4Accepted);
        Assert.DoesNotContain("peerDirectPolicy", v4Accepted);
    }

    [Fact]
    public async Task Direct_lease_store_deduplicates_bytes_and_marks_unexpired_on_restart()
    {
        using var dir = new TestDirectory("relaylink-direct-store-");
        try
        {
            var dbPath = Path.Combine(dir.Path, "audit.db");
            var clientsDir = Path.Combine(dir.Path, "clients");
            Directory.CreateDirectory(clientsDir);

            ServerRuntime MakeRuntime() => new(
                new LoadedConfiguration(
                    new ServerConfiguration(1,
                        new TunnelConfiguration("127.0.0.1", 7443, false, "", "", 10, 15, 45),
                        new DashboardConfiguration("127.0.0.1", 18080, 5, new DashboardAdminConfiguration("admin", "hash", 60)),
                        clientsDir,
                        new LimitsConfiguration(10, 5, 5, 5, 10, 10, 10),
                        null) { Audit = new AuditConfiguration(dbPath) },
                    new Dictionary<string, ClientConfiguration>()),
                new SessionRegistry());

            var store1 = new DirectLeaseStore(MakeRuntime(), NullLogger<DirectLeaseStore>.Instance);
            var connId = Guid.NewGuid();
            await store1.CommitFirstLeaseAsync(connId, "caller", "target", "ch", "map",
                Guid.NewGuid(), Guid.NewGuid(), PeerDirectModes.QuicEncrypted, true, 30_000, CancellationToken.None);

            var r1 = await store1.RenewLeaseAsync(connId, 30_000, 1000, 2000, 1, CancellationToken.None);
            Assert.True(r1.Accepted);
            Assert.Equal((1000L, 2000L), (r1.DeltaToTarget, r1.DeltaToCaller));

            // Replayed / lower reportSeq produces zero delta
            var rDup = await store1.RenewLeaseAsync(connId, 30_000, 1000, 2000, 1, CancellationToken.None);
            Assert.True(rDup.Accepted);
            Assert.Equal((0L, 0L), (rDup.DeltaToTarget, rDup.DeltaToCaller));

            var r2 = await store1.RenewLeaseAsync(connId, 30_000, 1500, 2300, 2, CancellationToken.None);
            Assert.Equal((500L, 300L), (r2.DeltaToTarget, r2.DeltaToCaller));

            // Restart against new Server instance recovers the active lease as awaiting_lease_expiry
            var store2 = new DirectLeaseStore(MakeRuntime(), NullLogger<DirectLeaseStore>.Instance);
            var recovered = await store2.InitializeAndRecoverAsync(CancellationToken.None);
            var item = Assert.Single(recovered);
            Assert.Equal(connId, item.ConnectionId);
            Assert.False(item.ExpiredWhileDown);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void Direct_agent_attempt_cancel_and_revoke_after_dispose_are_noops()
    {
        var binding = new PeerRelayBinding(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "caller",
            "target",
            "map",
            "ch",
            "tcp",
            true);
        var start = new PeerDirectStartMessage(
            binding,
            1,
            PeerDirectModes.QuicEncrypted,
            "srv-challenge",
            3000,
            30,
            10);
        var attempt = new PeerDirectAgentAttempt(start, isTarget: false, new FakeSuspendClock(), CancellationToken.None);
        using var registration = attempt.AttemptToken.Register(() => attempt.Dispose());

        // Must not throw ObjectDisposedException if AttemptToken cancellation synchronously triggers Dispose(),
        // nor when late Cancel/Revoke control frames arrive after Dispose().
        attempt.CancelPreActive("probe_timeout", authFailed: false);
        attempt.CancelPreActive("late_cancel", authFailed: false);
        attempt.RevokeActive("admin_disconnected");
        attempt.Dispose();

        Assert.Equal("probe_timeout", attempt.CancelReason);
        Assert.False(attempt.AuthFailed);
    }
}
