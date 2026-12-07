using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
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
    public void Agent_probe_allowlists_intersect_and_special_prefixes_stay_denied()
    {
        var server = new PeerDirectPolicySnapshot(["10.0.0.0/8", "fd00::/8"], ["5000-5010"],
            3000, 30, 10, [], 60, 8, 30, 4, 16);
        var local = PeerProbePolicy.MergeWithAgentOverrides(server,
            ["10.20.30.0/24", "192.168.0.0/16"], ["5005-5015"], []);
        Assert.True(local.Evaluate("::ffff:10.20.30.7", 5005).Allowed);
        Assert.False(local.Evaluate("10.20.31.7", 5005).Allowed);
        Assert.False(local.Evaluate("10.20.30.7", 5000).Allowed);
        Assert.False(local.Evaluate("10.20.30.7", 5011).Allowed);
        Assert.True(PeerProbePolicy.MergeWithAgentOverrides(server, null, null, []).Evaluate("10.20.30.7", 5005).Allowed);
        Assert.False(PeerProbePolicy.MergeWithAgentOverrides(server, [], null, []).Evaluate("10.20.30.7", 5005).Allowed);
        Assert.False(PeerProbePolicy.MergeWithAgentOverrides(server, null, [], []).Evaluate("10.20.30.7", 5005).Allowed);
        foreach (var literal in new[] { "64:ff9b::a00:1", "64:ff9b:1::1", "2002:a00:1::1", "2001::1", "100::1" })
            Assert.False(new PeerProbePolicy(["::/0"]).Evaluate(literal, 5005).Allowed);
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

        var unknownRequired = respV4.Concat(new byte[] { 0x00, 0x7e, 0x00, 0x00 }).ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(unknownRequired.AsSpan(2), (ushort)(unknownRequired.Length - StunProtocol.HeaderLength));
        Assert.False(StunProtocol.TryParseBindingSuccessResponse(unknownRequired, txId, out _));
        var truncatedPadding = req.Concat(new byte[] { 0x80, 0x23, 0x00, 0x01, 0 }).ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(truncatedPadding.AsSpan(2), 5);
        Assert.False(StunProtocol.TryParseBindingRequest(truncatedPadding, out _));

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
        var otherMapping = binding with { MappingId = "another-mapping" };
        Assert.NotEqual(
            PeerDirectAuth.ComputeDirectProof(secret, bindKey, binding, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, "caller", directAuthV2: true),
            PeerDirectAuth.ComputeDirectProof(secret, bindKey, otherMapping, 1, PeerDirectModes.TcpPlaintext, challenge, callerNonce, targetNonce, "caller", directAuthV2: true));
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
    public void Expired_lease_cannot_be_restored_by_matching_renewal()
    {
        var clock = new FakeSuspendClock();
        var binding = new PeerRelayBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "c", "t", "m", "ch", "tcp", true);
        var start = new PeerDirectStartMessage(binding, 1, PeerDirectModes.QuicEncrypted, "challenge", 3000, 10, 3)
        { ConfirmFirstLease = true };
        var attempt = new PeerDirectAgentAttempt(start, isTarget: false, clock, CancellationToken.None);
        try
        {
            attempt.AnchorFirstLease();
            var grant = new PeerDirectLeaseGrantMessage(binding.ConnectionId, binding.AttemptId, 1, Guid.NewGuid(), 10_000, "nonce");
            attempt.ReceiveLeaseGrant(grant);
            clock.CurrentMs += 3000;
            var pending = attempt.PrepareRenewalWaiter(out var seq);
            attempt.ReceiveLeaseGrant(grant with { IsRenewal = true, RenewalSeq = seq + 1 });
            Assert.False(pending.IsCompleted);
            clock.CurrentMs += 7200;
            attempt.ReceiveLeaseGrant(grant with { IsRenewal = true, RenewalSeq = seq });
            Assert.False(attempt.EnsureLeaseValid());
            Assert.True(attempt.ActiveToken.IsCancellationRequested);
            Assert.False(pending.IsCompletedSuccessfully);
        }
        finally { attempt.Dispose(); }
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
    public async Task Caller_dispatch_registers_attempt_before_adjacent_direct_frames()
    {
        using var directory = new TestDirectory("relaylink-direct-adjacent-");
        using var identity = AgentIdentity.LoadOrCreate(Path.Combine(directory.Path, "identity.pfx"), "caller");
        using var wire = new MemoryStream();
        var sessionId = Guid.NewGuid();
        var config = new AgentConfiguration("127.0.0.1", 7443, "caller", "", false, null, new ReconnectConfiguration(1, 30, 60))
        { PortStatePath = Path.Combine(directory.Path, "ports.json") };
        await using var coordinator = new PeerSessionCoordinator(config, identity, sessionId, new FrameWriter(wire),
            NullLogger.Instance, new AgentConnectionQuota(8, 4), CancellationToken.None);
        var requestId = Guid.NewGuid();
        var slot = coordinator.RegisterCallerRequest(requestId);
        var binding = new PeerRelayBinding(Guid.NewGuid(), Guid.NewGuid(), sessionId, Guid.NewGuid(), "caller", "target", "map", "ch", "tcp", true);
        var start = new PeerDirectStartMessage(binding, 1, PeerDirectModes.QuicEncrypted, "challenge", 3000, 30, 10)
        { RequestId = requestId };
        var candidate = new PeerDirectCandidate("192.168.10.2", 20001, "host", "udp");

        coordinator.ReceiveDirectFrame(new Frame(FrameType.PeerDirectStart, JsonProtocolSerializer.Serialize(start)));
        coordinator.ReceiveDirectFrame(new Frame(FrameType.PeerDirectCandidates, JsonProtocolSerializer.Serialize(
            new PeerDirectCandidatesMessage(binding.ConnectionId, binding.AttemptId, 1, [candidate]))));
        coordinator.ReceiveDirectFrame(new Frame(FrameType.PeerDirectCancel, JsonProtocolSerializer.Serialize(
            new PeerDirectCancelMessage(binding.ConnectionId, binding.AttemptId, 1, "cancelled"))));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempt = Assert.IsType<PeerDirectAgentAttempt>(await slot.InitialResponse.Task.WaitAsync(deadline.Token));
        Assert.Equal(candidate, Assert.Single(await attempt.WaitRemoteCandidatesAsync(deadline.Token)));
        Assert.True(attempt.AttemptToken.IsCancellationRequested);
        coordinator.RemoveCallerRequest(requestId, slot);
    }

    [Fact]
    public void Quic_probes_require_reserved_address_policy_and_charge_response_budget()
    {
        var ip = IPAddress.Parse("192.168.2.30");
        var other = IPAddress.Parse("192.168.2.31");
        var policy = new PeerProbePolicy(["192.168.2.0/24"], ["20000-21000"]);
        IPEndPoint[] candidates = [new(ip, 20000)];
        Assert.True(PeerQuicDirectTransport.IsApprovedProbePeer(new(ip, 20001), candidates, policy));
        Assert.False(PeerQuicDirectTransport.IsApprovedProbePeer(new(other, 20000), candidates, policy));
        Assert.False(PeerQuicDirectTransport.IsApprovedProbePeer(new(ip, 1234), candidates, policy));
        var budget = new PeerProbeBudgetTracker(2, 1, 2, 1);
        Assert.True(budget.TryReserve("peer", ip, out var lease, out _));
        using (lease)
        {
            Assert.False(budget.TryChargeSend("peer", other));
            Assert.True(budget.TryChargeSend("peer", ip));
            Assert.False(budget.TryChargeSend("peer", ip));
        }
    }

    [Fact]
    public async Task First_lease_requires_both_advertised_confirmations()
    {
        var caller = new Session(Guid.NewGuid(), "caller", DateTimeOffset.UtcNow) { PeerDirectLeaseAckReady = true };
        var target = new Session(Guid.NewGuid(), "target", DateTimeOffset.UtcNow) { PeerDirectLeaseAckReady = true };
        var relay = new PeerRelay(caller, target, "ch", TimeSpan.FromSeconds(5));
        var direct = new PeerDirectSessionState(relay, 1, PeerDirectModes.QuicEncrypted, PeerTransportPaths.DirectQuic,
            3000, 30, 10, null, () => true);
        var handshake = new string('A', 64);
        var ready = new PeerDirectReadyMessage(direct.Binding, direct.AttemptSeq, handshake, direct.TransportPath);
        Assert.True(direct.TryRecordReady(fromTarget: false, ready));
        Assert.True(direct.TryRecordReady(fromTarget: true, ready));
        var leaseId = Guid.NewGuid();
        direct.CommitLease(leaseId);
        var ack = new PeerDirectLeaseAckMessage(relay.ConnectionId, direct.AttemptId, direct.AttemptSeq, leaseId);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var confirmation = direct.WaitLeaseAcksAsync(deadline.Token);
        direct.RecordLeaseAck(fromTarget: false, ack);
        direct.RecordLeaseAck(fromTarget: true, ack with { LeaseId = Guid.NewGuid() });
        Assert.False(confirmation.IsCompleted);
        Assert.False(direct.TryBeginPrepare(out _));
        direct.RecordLeaseAck(fromTarget: true, ack);
        await confirmation;
        Assert.True(direct.TryBeginPrepare(out var prepared));
        var targetReady = new PeerDirectTargetReadyMessage(direct.Binding, direct.AttemptSeq, handshake, prepared);
        Assert.True(direct.TryRecordTargetReady(fromTarget: true, targetReady));
    }

    [Fact]
    public async Task Cancel_after_both_lease_receipts_prevents_prepare()
    {
        var caller = new Session(Guid.NewGuid(), "caller", DateTimeOffset.UtcNow) { PeerDirectLeaseAckReady = true };
        var target = new Session(Guid.NewGuid(), "target", DateTimeOffset.UtcNow) { PeerDirectLeaseAckReady = true };
        var relay = new PeerRelay(caller, target, "ch", TimeSpan.FromSeconds(5));
        var direct = new PeerDirectSessionState(relay, 1, PeerDirectModes.QuicEncrypted, PeerTransportPaths.DirectQuic,
            3000, 30, 10, null, () => true);
        var lease = Guid.NewGuid();
        direct.CommitLease(lease);
        var ack = new PeerDirectLeaseAckMessage(relay.ConnectionId, direct.AttemptId, direct.AttemptSeq, lease);
        direct.RecordLeaseAck(false, ack);
        direct.RecordLeaseAck(true, ack);
        await direct.WaitLeaseAcksAsync(CancellationToken.None);
        direct.RecordCancel(true, new PeerDirectCancelMessage(relay.ConnectionId, direct.AttemptId, direct.AttemptSeq, "cancelled"));
        Assert.False(direct.TryBeginPrepare(out _));
    }

    [Fact]
    public async Task Adjacent_target_ready_and_caller_cancel_prevent_final_open()
    {
        var direct = CreateDirectState();
        var handshake = new string('A', 64);
        var ready = new PeerDirectReadyMessage(direct.Binding, direct.AttemptSeq, handshake, direct.TransportPath);
        Assert.True(direct.TryRecordReady(false, ready));
        Assert.True(direct.TryRecordReady(true, ready));
        direct.CommitLease(Guid.NewGuid());
        Assert.True(direct.TryBeginPrepare(out var preparation));
        Assert.True(direct.TryRecordTargetReady(true, new PeerDirectTargetReadyMessage(
            direct.Binding, direct.AttemptSeq, handshake, preparation)));
        Assert.True(direct.WaitTargetReadyAsync(CancellationToken.None).IsCompletedSuccessfully);
        direct.RecordCancel(false, new PeerDirectCancelMessage(direct.Binding.ConnectionId, direct.AttemptId, direct.AttemptSeq, "cancelled"));
        Assert.False(direct.TryCommitOpen());
        Assert.False(direct.Active);
        Assert.False(direct.TryBeginLeaseWrite(renewal: true));
        Assert.Equal("cancelled", await direct.WaitClosedAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(4, 50, 70, false)]
    [InlineData(5, 49, 79, false)]
    [InlineData(5, 55, 71, true)]
    public void Final_direct_bytes_require_a_new_sequence_and_monotonic_counts(int seq, int toTarget, int toCaller, bool authoritative)
    {
        var direct = CreateDirectState();
        direct.RecordCallerBytes(50, 70, 4);
        var final = new PeerDirectClosedMessage(direct.Binding.ConnectionId, direct.AttemptId, direct.AttemptSeq,
            "completed", toTarget, toCaller, seq);
        direct.RecordClosed(false, final);
        direct.RecordClosed(false, final);
        Assert.Equal(authoritative, direct.SealFinalBytes());
        Assert.Equal(authoritative ? ((long)toTarget, (long)toCaller, (long)seq) : (50L, 70L, 4L), direct.LatestCallerBytes);
    }

    [Fact]
    public void Candidate_gatherer_balances_families_before_the_local_address_cap()
    {
        var candidates = Enumerable.Range(1, 9)
            .Select(index => (Priority: 0, Address: IPAddress.Parse($"192.168.50.{index}")))
            .Append((Priority: 10, Address: IPAddress.Parse("fd00:20::1"))).ToArray();
        var bounded = PeerCandidateGatherer.SelectLocalHostAddresses(candidates);
        Assert.Equal(6, bounded.Count);
        Assert.Contains(candidates[1].Address, bounded);
        Assert.Contains(candidates[^1].Address, bounded);
    }

    [Fact]
    public void Conflicting_final_direct_reports_cannot_replace_the_first_valid_counts()
    {
        var direct = CreateDirectState();
        direct.RecordCallerBytes(12, 8, 3);
        var final = new PeerDirectClosedMessage(direct.Binding.ConnectionId, direct.AttemptId, direct.AttemptSeq,
            "completed", 15, 10, 4);
        direct.RecordClosed(false, final);
        direct.RecordClosed(false, final);
        direct.RecordClosed(false, final with { ReportSeq = 5, BytesToTarget = 999, BytesToCaller = 888 });
        Assert.True(direct.SealFinalBytes());
        Assert.Equal((15L, 10L, 4L), direct.LatestCallerBytes);
    }

    [Fact]
    public async Task Single_probe_reservation_is_released_for_the_next_udp_interface()
    {
        using var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var budget = new PeerProbeBudgetTracker(20, 1, 20, 1);
        var destination = IPAddress.Parse("192.168.50.10");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var leases = new List<IDisposable>();
        var visited = new List<UdpClient>();
        try
        {
            var result = await PeerQuicDirectTransport.SelectProbeSocketAsync([first, second],
                [new(destination.ToString(), 20200, "host", "udp")], "peer", new PeerProbePolicy(["192.168.50.0/24"]),
                budget, leases, async (socket, candidates, token) =>
                {
                    visited.Add(socket);
                    if (socket == first) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return Assert.Single(candidates);
                }, Environment.TickCount64 + 1000, deadline.Token);
            Assert.Equal(new[] { first, second }, visited);
            Assert.Same(second, result.Socket);
            Assert.Equal(new IPEndPoint(destination, 20200), result.Result);
            Assert.Single(leases);
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    [Fact]
    public async Task Plain_tcp_accept_limit_applies_to_the_backlogs_of_all_listeners()
    {
        if (PeerCandidateGatherer.GetLocalHostAddresses().FirstOrDefault() is not { } address) return;
        using var listener1 = new TcpListener(address, 0);
        using var listener2 = new TcpListener(address, 0);
        listener1.Start();
        listener2.Start();
        var endpoint1 = (IPEndPoint)listener1.LocalEndpoint;
        var endpoint2 = (IPEndPoint)listener2.LocalEndpoint;
        using var stalled = new TcpClient(address.AddressFamily);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        await stalled.ConnectAsync(endpoint1, token);
        Assert.True(listener1.Pending());
        var binding = CreateDirectState().Binding with { EndToEndEncryptionEnabled = false };
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var policy = new PeerProbePolicy([$"{address}/{(address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}"]);
        var accept = PeerPlainTcpDirectTransport.AcceptTargetAsync([listener1, listener2], binding, 1, secret, key, challenge,
            policy, maxUnauthenticatedAccepts: 1, probeTimeoutMs: 5000, cancellationToken: token);

        while (listener1.Pending()) await Task.Delay(5, token);
        var connect = PeerPlainTcpDirectTransport.ConnectCallerAsync(
            Task.FromResult<IReadOnlyList<PeerDirectCandidate>>([new(address.ToString(), endpoint2.Port, "host", "tcp")]),
            binding, 1, secret, key, challenge, policy, new PeerProbeBudgetTracker(10, 2, 10, 2), 5000, token);
        try
        {
            while (!listener2.Pending() && !connect.IsCompleted) await Task.Delay(5, token);
            await Task.Delay(80, token);
            Assert.True(listener2.Pending());
            Assert.False(connect.IsCompleted);
            stalled.Dispose();
            await using var caller = await connect;
            await using var target = await accept;
            Assert.Equal(caller.HandshakeId, target.HandshakeId);
        }
        finally
        {
            await deadline.CancelAsync();
            await ((Task)Task.WhenAll(connect, accept)).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory]
    [InlineData(2, 10)]
    [InlineData(10, 2)]
    public async Task Two_failed_local_tcp_dials_consume_two_peer_and_destination_permits(int peerLimit, int destLimit)
    {
        if (PeerCandidateGatherer.GetLocalHostAddresses().FirstOrDefault() is not { } address) return;
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(address, 0));
        var endpoint = (IPEndPoint)socket.LocalEndPoint!;
        var binding = CreateDirectState().Binding;
        var policy = new PeerProbePolicy([$"{address}/{(address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}"]);
        var budget = new PeerProbeBudgetTracker(peerLimit, 1, destLimit, 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await Assert.ThrowsAsync<PeerDirectConnectivityException>(() => PeerPlainTcpDirectTransport.ConnectCallerWithAddressesAsync(
            Task.FromResult<IReadOnlyList<PeerDirectCandidate>>([new(address.ToString(), endpoint.Port, "host", "tcp")]),
            binding, 1, "fixture", "fixture", "fixture", policy, budget, 4000, deadline.Token,
            [address, address], directAuthV2: false));
        Assert.False(budget.TryReserve(binding.TargetClientId, address, out _, out var reason));
        Assert.Contains("rate_exceeded", reason);
    }

    [Fact]
    public async Task Forwarding_answers_retransmitted_target_probe_until_quic_connects()
    {
        using var caller = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var target = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var adapter = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var remote = (IPEndPoint)target.Client.LocalEndPoint!;
        var callerEndpoint = (IPEndPoint)caller.Client.LocalEndPoint!;
        var binding = CreateDirectState().Binding;
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var budget = new PeerProbeBudgetTracker(60, 8, 30, 4);
        Assert.True(budget.TryReserve(binding.TargetClientId, remote.Address, out var permit, out _));
        using var reservation = permit!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendProbe = PeerQuicDirectTransport.CreateCallerProbeResponder(caller, remote, binding, 1, secret, challenge, budget, connected.Task);
        var forwarding = PeerQuicDirectTransport.ForwardUdpLoopAsync(caller, remote, adapter,
            (IPEndPoint)adapter.Client.LocalEndPoint!, deadline.Token, sendProbe);
        try
        {
            var targetPing = PeerQuicDirectTransport.BuildProbePacket(3, binding, 1, secret, challenge, "target", RandomNumberGenerator.GetBytes(32));
            await target.SendAsync(targetPing, callerEndpoint, deadline.Token);
            var droppedPong = await target.ReceiveAsync(deadline.Token);
            await target.SendAsync(targetPing, callerEndpoint, deadline.Token);
            var retransmittedPong = await target.ReceiveAsync(deadline.Token);
            Assert.Equal(droppedPong.Buffer, retransmittedPong.Buffer);
            Assert.StartsWith("RLKP", System.Text.Encoding.ASCII.GetString(retransmittedPong.Buffer));
            connected.SetResult();
            await target.SendAsync(targetPing, callerEndpoint, deadline.Token);
            await target.SendAsync(new byte[] { 42 }, callerEndpoint, deadline.Token);
            Assert.Equal(new byte[] { 42 }, (await adapter.ReceiveAsync(deadline.Token)).Buffer);
            Assert.Equal(0, target.Available);
        }
        finally
        {
            await deadline.CancelAsync();
            await forwarding;
        }
    }

    private static PeerDirectSessionState CreateDirectState()
    {
        var relay = new PeerRelay(new Session(Guid.NewGuid(), "caller", DateTimeOffset.UtcNow),
            new Session(Guid.NewGuid(), "target", DateTimeOffset.UtcNow), "ch", TimeSpan.FromSeconds(5));
        return new PeerDirectSessionState(relay, 1, PeerDirectModes.QuicEncrypted, PeerTransportPaths.DirectQuic,
            3000, 30, 10, null, () => true);
    }

    [Fact]
    public async Task Auth_failure_after_cancel_receipts_forbids_fallback()
    {
        var relay = new PeerRelay(new Session(Guid.NewGuid(), "caller", DateTimeOffset.UtcNow),
            new Session(Guid.NewGuid(), "target", DateTimeOffset.UtcNow), "ch", TimeSpan.FromSeconds(5));
        var direct = new PeerDirectSessionState(relay, 1, PeerDirectModes.QuicEncrypted, PeerTransportPaths.DirectQuic,
            3000, 30, 10, null, () => true);
        relay.Direct = direct;
        var ack = new PeerDirectCancelAckMessage(relay.ConnectionId, direct.AttemptId, direct.AttemptSeq);
        direct.RecordCancelAck(fromTarget: false, ack);
        direct.RecordCancelAck(fromTarget: true, ack);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await direct.WaitCancelAcksAsync(deadline.Token);
        direct.RecordCancel(fromTarget: true, new PeerDirectCancelMessage(relay.ConnectionId,
            direct.AttemptId, direct.AttemptSeq, "auth_failed", AuthFailed: true));
        Assert.False(direct.TryCommitFallback());
        Assert.Same(direct, relay.Direct);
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

            var runtime = MakeRuntime();
            var audit = new AuditService(runtime, NullLogger<AuditService>.Instance);
            await audit.StartAsync(CancellationToken.None);
            var store1 = new DirectLeaseStore(runtime, NullLogger<DirectLeaseStore>.Instance);
            var connId = Guid.NewGuid();
            var opening = new AuditEvent("peer_connection_opened", "success") { ConnectionId = connId };
            Task Commit() => store1.CommitFirstLeaseAsync(connId, "caller", "target", "ch", "map",
                Guid.NewGuid(), Guid.NewGuid(), PeerDirectModes.QuicEncrypted, true, 30_000, opening, CancellationToken.None);
            await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
            {
                await connection.OpenAsync();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TRIGGER refuse_opening BEFORE INSERT ON audit_event
                    WHEN NEW.event_type = 'peer_connection_opened'
                    BEGIN SELECT RAISE(ABORT, 'test audit failure'); END;
                    """;
                await command.ExecuteNonQueryAsync();
                await Assert.ThrowsAsync<AuditUnavailableException>(Commit);
                var otherStore = new DirectLeaseStore(MakeRuntime(), NullLogger<DirectLeaseStore>.Instance);
                Assert.Empty(await otherStore.InitializeAndRecoverAsync(CancellationToken.None));
                command.CommandText = "DROP TRIGGER refuse_opening";
                await command.ExecuteNonQueryAsync();
            }
            for (var i = 0; i < 1024; i++) Assert.True(runtime.AuditAdmission.Wait(0));
            try
            {
                await Assert.ThrowsAsync<AuditUnavailableException>(Commit);
                await Assert.ThrowsAsync<AuditUnavailableException>(() => audit.RecordAsync(opening));
            }
            finally { runtime.AuditAdmission.Release(1024); }
            await Commit();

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
            Assert.InRange(item.RecoveryDeadlineMs - Environment.TickCount64, 30_000, 32_000);
            var store3 = new DirectLeaseStore(MakeRuntime(), NullLogger<DirectLeaseStore>.Instance);
            Assert.Equal(connId, Assert.Single(await store3.InitializeAndRecoverAsync(CancellationToken.None)).ConnectionId);
            var settled = await store3.MarkClosedAsync(connId, 0, 0, -1,
                new AuditEvent("peer_connection_closed", "aborted") { ConnectionId = connId }, CancellationToken.None);
            Assert.Equal((1500L, 2300L), (settled.TotalToTarget, settled.TotalToCaller));
            Assert.Empty(await store3.InitializeAndRecoverAsync(CancellationToken.None));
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
