using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using RelayLink.Protocol;
using RelayLink.Transport;
using RelayLink.Server.Configuration;

namespace RelayLink.Server.Runtime;

public sealed class PeerRelayRegistry(
    ServerRuntime runtime,
    MetricsRegistry metrics,
    AuditService audit,
    ILogger<PeerRelayRegistry> logger,
    DirectLeaseStore? directLeases = null)
{
    private readonly ConcurrentDictionary<Guid, PeerRelay> relays = new();
    private readonly ConcurrentDictionary<Guid, RecoveredDirectLease> recoveredLeases = new();
    private readonly AdjustableConnectionLimit limit = runtime.GlobalConnectionLimit;
    private readonly SemaphoreSlim pendingLimit = runtime.GlobalPendingLimit;
    private readonly object quotaLock = new();
    private readonly Dictionary<string, int> channelCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, long>> recentPeerRequests = new();
    private readonly DirectLeaseStore? leaseStore = directLeases ??
        (runtime.Configuration.Server.Audit is not null
            ? new DirectLeaseStore(runtime, Microsoft.Extensions.Logging.Abstractions.NullLogger<DirectLeaseStore>.Instance)
            : null);
    private readonly List<(RecoveredDirectLease Lease, Action Release)> pendingRecoveredSettlements = [];
    private CancellationToken settlementLifetime;
    private static readonly long RecentRequestWindowTicks = Stopwatch.Frequency * 120;
    private const int RecentRequestsPerSession = 1024;

    public async Task AcquireRecoveredLeasesAsync(CancellationToken cancellationToken)
    {
        if (leaseStore is null) return;
        var rows = await leaseStore.InitializeAndRecoverAsync(cancellationToken);
        foreach (var row in rows)
        {
            recoveredLeases[row.ConnectionId] = row;
            var release = ReserveRecoveredQuota(row.CallerClientId, row.TargetClientId, row.ChannelId);
            pendingRecoveredSettlements.Add((row, release));
        }
    }

    public void StartRecoveredLeaseSettlements(CancellationToken shutdownToken)
    {
        settlementLifetime = shutdownToken;
        if (pendingRecoveredSettlements.Count == 0 || leaseStore is null) return;
        var items = pendingRecoveredSettlements.ToArray();
        pendingRecoveredSettlements.Clear();
        foreach (var (row, release) in items)
        {
            _ = SettleRecoveredLeaseAsync(row, release, shutdownToken);
        }
    }

    internal Action ReserveRecoveredQuota(string callerClientId, string targetClientId, string channelId)
    {
        limit.ReserveRecovered();
        var callerLimit = runtime.ClientConnectionLimits.GetOrAdd(callerClientId, _ => new AdjustableConnectionLimit(runtime.Configuration.Server.Limits.MaxConnections));
        var targetLimit = runtime.ClientConnectionLimits.GetOrAdd(targetClientId, _ => new AdjustableConnectionLimit(runtime.Configuration.Server.Limits.MaxConnections));
        var same = string.Equals(callerClientId, targetClientId, StringComparison.Ordinal);
        callerLimit.ReserveRecovered();
        if (!same) targetLimit.ReserveRecovered();
        var key = $"{targetClientId}/{channelId}";
        lock (quotaLock)
        {
            channelCounts[key] = channelCounts.GetValueOrDefault(key) + 1;
        }
        var released = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            lock (quotaLock)
            {
                if (channelCounts.TryGetValue(key, out var count) && count > 0)
                    channelCounts[key] = count - 1;
            }
            if (!same) targetLimit.Release();
            callerLimit.Release();
            limit.Release();
        };
    }

    private async Task SettleRecoveredLeaseAsync(RecoveredDirectLease row, Action release, CancellationToken shutdownToken)
    {
        try
        {
            var remainingMs = Math.Clamp(row.RecoveryDeadlineMs - Environment.TickCount64, 0,
                row.MaxLeaseMs + DirectLeaseStore.SafetyMarginMs);
            if (remainingMs > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(remainingMs), shutdownToken);

            release();
            await SettleDirectLeaseAsync(row.ConnectionId, (0, 0, -1),
                new AuditEvent("peer_connection_closed", "aborted")
                {
                    ReasonCode = "server_restart_lease_expired",
                    ConnectionId = row.ConnectionId,
                    ClientId = row.TargetClientId,
                    ChannelId = row.ChannelId,
                    MappingId = row.MappingId,
                    CallerClientId = row.CallerClientId,
                    TargetClientId = row.TargetClientId,
                    TransportPath = row.DirectMode == PeerDirectModes.QuicEncrypted ? PeerTransportPaths.DirectQuic : PeerTransportPaths.DirectTcp,
                    Encrypted = row.Encrypted,
                    BytesReportedAuthoritative = false,
                    DurationMs = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - row.GrantedAtMs)
                }, shutdownToken);
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { }
        finally
        {
            recoveredLeases.TryRemove(row.ConnectionId, out _);
            release();
        }
    }

    public async Task RequestAsync(Session caller, PeerOpenRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var admitted = runtime.Configuration;
        if (!caller.IsReady || request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.MappingId) ||
            !admitted.Clients.TryGetValue(caller.ClientId, out var callerConfig) || !callerConfig.Enabled ||
            !callerConfig.OutboundMappings.Any(mapping => mapping.Enabled && mapping.MappingId == request.MappingId))
        {
            await RejectAsync(caller, request.RequestId, ErrorCode.ChannelUnavailable, cancellationToken);
            return;
        }
        var mapping = callerConfig.OutboundMappings.Single(mapping => mapping.MappingId == request.MappingId);
        if (!admitted.Clients.TryGetValue(mapping.TargetClientId, out var targetConfig) || !targetConfig.Enabled ||
            !runtime.Sessions.TryGet(mapping.TargetClientId, out var targetSession) || targetSession is not { IsReady: true } ||
            targetConfig.Channels.SingleOrDefault(channel => channel.ChannelId == mapping.TargetChannelId) is not { Enabled: true, AuthorizedClientsOnly: true } targetChannel ||
            !string.Equals(mapping.TargetCertificateSha256, targetConfig.E2eCertificateSha256, StringComparison.OrdinalIgnoreCase))
        {
            await RejectAsync(caller, request.RequestId, ErrorCode.ChannelUnavailable, cancellationToken);
            return;
        }
        if (targetChannel.TransportProtocol == "udp" && (caller.ProtocolVersion < 4 || targetSession.ProtocolVersion < 4))
        {
            await RejectAsync(caller, request.RequestId, ErrorCode.ChannelUnavailable, cancellationToken);
            return;
        }
        HttpIngressContext? httpIngress = null;
        if (targetChannel.ApplicationProtocol == "http")
        {
            var address = caller.PeerAddresses.SingleOrDefault(address => address.MappingId == mapping.MappingId);
            if (caller.ProtocolVersion < 5 || !targetSession.IsHttpReady(targetChannel) || !targetChannel.EndToEndEncryptionEnabled || address is null)
            { await RejectAsync(caller, request.RequestId, ErrorCode.ChannelUnavailable, cancellationToken); return; }
            var http = targetChannel.Http!;
            httpIngress = new HttpIngressContext("peer", http.PeerEntryScheme, CallerClientId: caller.ClientId, MappingId: mapping.MappingId,
                EntryAuthority: $"{http.PeerAuthorityHost}:{address.LocalPort}", PolicyHash: HttpProxyPolicy.Hash(ConfigurationSnapshotFactory.ToHttpSnapshot(targetChannel)));
        }
        if (!TryRememberPeerRequest(caller.SessionId, request.RequestId))
        {
            await RejectAsync(caller, request.RequestId, ErrorCode.ProtocolError, cancellationToken);
            return;
        }
        if (!limit.TryAcquire())
        {
            await RejectAsync(caller, request.RequestId, ErrorCode.CapacityExceeded, cancellationToken);
            return;
        }
        if (!pendingLimit.Wait(0))
        {
            limit.Release();
            await RejectAsync(caller, request.RequestId, ErrorCode.CapacityExceeded, cancellationToken);
            return;
        }
        if (!TryAcquireQuotas(callerConfig, targetConfig, targetChannel))
        {
            pendingLimit.Release();
            limit.Release();
            await RejectAsync(caller, request.RequestId, ErrorCode.CapacityExceeded, cancellationToken);
            return;
        }

        var openSeconds = admitted.Server.Limits.OpenTimeoutSeconds;
        var relay = new PeerRelay(caller, targetSession, targetChannel.ChannelId, TimeSpan.FromSeconds(openSeconds), mapping.MappingId, targetChannel.TransportProtocol, targetChannel.EndToEndEncryptionEnabled);
        var setupTimeoutMilliseconds = PeerSetupTimeoutMilliseconds(openSeconds, targetChannel.TargetConnectTimeoutSeconds);
        bool ConfigurationMatches()
        {
            var current = runtime.Configuration;
            return caller.IsReady && targetSession.IsReady &&
                current.Clients.TryGetValue(caller.ClientId, out var source) && source.Enabled &&
                current.Clients.TryGetValue(targetSession.ClientId, out var destination) && destination.Enabled &&
                source.OutboundMappings.Contains(mapping) &&
                targetChannel.HasSameRuntimeSettings(destination.Channels.SingleOrDefault(c => c.ChannelId == targetChannel.ChannelId)) &&
                string.Equals(mapping.TargetCertificateSha256, destination.E2eCertificateSha256, StringComparison.OrdinalIgnoreCase) &&
                (httpIngress is null || targetSession.IsHttpReady(targetChannel));
        }
        if (targetChannel.ApplicationProtocol == "raw" && caller.RelayControlReady && targetSession.RelayControlReady)
        {
            var callerVersion = ConfigurationSnapshotFactory.Create(callerConfig, admitted, caller).Version;
            var targetVersion = ConfigurationSnapshotFactory.Create(targetConfig, admitted, targetSession).Version;
            bool Authorized() => caller.ConfigVersion == callerVersion && caller.ConfigVersionPendingOrCurrent == callerVersion &&
                targetSession.ConfigVersion == targetVersion && targetSession.ConfigVersionPendingOrCurrent == targetVersion && ConfigurationMatches();
            var binding = new PeerRelayBinding(relay.ConnectionId, Guid.NewGuid(), caller.SessionId, targetSession.SessionId,
                caller.ClientId, targetSession.ClientId, mapping.MappingId, targetChannel.ChannelId, targetChannel.TransportProtocol, targetChannel.EndToEndEncryptionEnabled);
            relay.Setup = new PeerRelaySetup(binding, TimeSpan.FromMilliseconds(setupTimeoutMilliseconds), Authorized);
        }
        var channelMetrics = metrics.For(targetConfig.ClientId, targetChannel.ChannelId);
        channelMetrics.PeerAccepted();
        if (!relays.TryAdd(relay.ConnectionId, relay))
        {
            channelMetrics.PeerFailed();
            limit.Release();
            pendingLimit.Release();
            ReleasePendingQuotas(caller.ClientId, targetConfig.ClientId);
            ReleaseQuotas(caller.ClientId, targetConfig.ClientId, targetChannel.ChannelId);
            await RejectAsync(caller, request.RequestId, ErrorCode.ConnectionAborted, cancellationToken);
            return;
        }
        if (!(relay.Setup?.IsAuthorized() ?? ConfigurationMatches()))
        {
            Cleanup(relay, "configuration_changed");
            await SendRejectionAsync(caller, request.RequestId, ErrorCode.ChannelUnavailable, cancellationToken);
            return;
        }
        if (relay.TryStartProcessing())
        {
            var directConfig = admitted.Server.PeerDirect;
            var directMode = targetChannel.EndToEndEncryptionEnabled ? PeerDirectModes.QuicEncrypted : PeerDirectModes.TcpPlaintext;
            var directCapable = directMode == PeerDirectModes.QuicEncrypted
                ? (caller.PeerDirectQuicReady && targetSession.PeerDirectQuicReady)
                : (caller.PeerDirectPlainTcpReady && targetSession.PeerDirectPlainTcpReady);
            if (targetChannel.PeerRoutingPolicy == PeerRoutingPolicies.PreferDirect &&
                targetChannel.ApplicationProtocol == "raw" &&
                directConfig is not { Enabled: false } &&
                directCapable &&
                leaseStore is not null &&
                caller.RelayControlReady && targetSession.RelayControlReady)
            {
                var policy = directConfig ?? new PeerDirectConfiguration();
                var transportPath = targetChannel.EndToEndEncryptionEnabled ? PeerTransportPaths.DirectQuic : PeerTransportPaths.DirectTcp;
                var directState = new PeerDirectSessionState(
                    relay,
                    1,
                    directMode,
                    transportPath,
                    policy.ProbeTimeoutMs,
                    policy.LeaseDurationSeconds,
                    policy.LeaseRenewIntervalSeconds,
                    targetChannel.EndToEndEncryptionEnabled ? mapping.TargetCertificateSha256 : null,
                    relay.Setup!.IsAuthorized);
                relay.Direct = directState;
                _ = OpenDirectThenMaybeFallbackAsync(relay, directState, request.RequestId, setupTimeoutMilliseconds, cancellationToken);
            }
            else
            {
                _ = OpenRelayAsync(relay, request.RequestId, httpIngress, setupTimeoutMilliseconds, cancellationToken);
            }
        }
        else
            await SendRejectionAsync(caller, request.RequestId, ErrorCode.ChannelUnavailable, cancellationToken);
    }

    private async Task OpenDirectThenMaybeFallbackAsync(
        PeerRelay relay,
        PeerDirectSessionState direct,
        Guid requestId,
        int setupTimeoutMilliseconds,
        CancellationToken callerCancellation)
    {
        var caller = relay.Caller;
        var target = relay.Target;
        var fallbackNeeded = false;
        var openingAttempted = false;
        try
        {
            using (var setupTimeout = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation, caller.LifetimeToken, target.LifetimeToken, relay.LifetimeToken))
            {
                setupTimeout.CancelAfter(Math.Max(direct.ProbeTimeoutMs + 2500, 4000));
                var baseStart = direct.CreateStartMessage();
                var targetStartFrame = new Frame(FrameType.PeerDirectStart, JsonProtocolSerializer.Serialize(baseStart with { ConfirmFirstLease = target.PeerDirectLeaseAckReady }));
                var callerStartFrame = new Frame(FrameType.PeerDirectStart, JsonProtocolSerializer.Serialize(baseStart with { RequestId = requestId, ConfirmFirstLease = caller.PeerDirectLeaseAckReady }));
                await target.SendPeerControlAsync(targetStartFrame, setupTimeout.Token);
                direct.MarkStartSent(toTarget: true);
                await caller.SendPeerControlAsync(callerStartFrame, setupTimeout.Token);
                direct.MarkStartSent(toTarget: false);
                var handshakeId = await direct.WaitReadyAsync(setupTimeout.Token);

                if (relay.Completed || !direct.IsAuthorized())
                {
                    Cleanup(relay, "configuration_changed");
                    return;
                }

                if (!relay.TryBeginAuditOpening())
                {
                    Cleanup(relay, "aborted");
                    return;
                }
                openingAttempted = true;
                var leaseId = Guid.NewGuid();
                var auditRecorded = false;
                try
                {
                    await leaseStore!.CommitFirstLeaseAsync(
                        relay.ConnectionId, caller.ClientId, target.ClientId, relay.ChannelId, relay.MappingId,
                        caller.SessionId, target.SessionId, direct.DirectMode, relay.Encrypted,
                        (long)direct.LeaseDurationSeconds * 1000L,
                        new AuditEvent("peer_connection_opened", "success")
                        {
                            ConnectionId = relay.ConnectionId, ClientId = target.ClientId, ChannelId = relay.ChannelId,
                            MappingId = relay.MappingId, CallerClientId = caller.ClientId, TargetClientId = target.ClientId,
                            TransportPath = direct.TransportPath, Encrypted = relay.Encrypted
                        }, setupTimeout.Token);
                    auditRecorded = true;
                    direct.CommitLease(leaseId);
                }
                finally { relay.CompleteAuditOpening(auditRecorded); }

                if (relay.Completed || !direct.IsAuthorized() || direct.AuthFailed)
                {
                    Cleanup(relay, direct.AuthFailed ? "peer_direct_auth_failed" : "configuration_changed");
                    return;
                }

                var grant = new PeerDirectLeaseGrantMessage(
                    relay.ConnectionId,
                    direct.AttemptId,
                    direct.AttemptSeq,
                    leaseId,
                    direct.LeaseDurationSeconds * 1000,
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                    IsRenewal: false);
                var grantFrame = new Frame(FrameType.PeerDirectLeaseGrant, JsonProtocolSerializer.Serialize(grant));
                await SendLeaseGrantAsync(direct, target, grantFrame, renewal: false, setupTimeout.Token);
                await SendLeaseGrantAsync(direct, caller, grantFrame, renewal: false, setupTimeout.Token);

                await direct.WaitLeaseAcksAsync(setupTimeout.Token);
                if (direct.AuthFailed) throw new PeerDirectAuthMismatchException("peer_direct_auth_failed");
                if (relay.Completed || !direct.IsAuthorized())
                {
                    Cleanup(relay, "configuration_changed");
                    return;
                }
                if (!direct.TryBeginPrepare(out var prepId))
                {
                    Cleanup(relay, direct.AuthFailed ? "peer_direct_auth_failed" : "peer_direct_cancelled");
                    return;
                }
                var prepareMsg = new PeerDirectPrepareMessage(direct.Binding, direct.AttemptSeq, handshakeId, prepId);
                await target.SendPeerControlAsync(new Frame(FrameType.PeerDirectPrepare, JsonProtocolSerializer.Serialize(prepareMsg)), setupTimeout.Token);

                await direct.WaitTargetReadyAsync(setupTimeout.Token);
                if (direct.AuthFailed) throw new PeerDirectAuthMismatchException("peer_direct_auth_failed");
                if (relay.Completed || !direct.IsAuthorized())
                {
                    Cleanup(relay, "configuration_changed");
                    return;
                }

                lock (relay)
                {
                    if (relay.Completed || !direct.TryCommitOpen() || !relay.TryReleasePending())
                    {
                        Cleanup(relay, direct.AuthFailed ? "peer_direct_auth_failed" : direct.CancelReason ?? "peer_direct_cancelled");
                        return;
                    }
                    pendingLimit.Release();
                    ReleasePendingQuotas(caller.ClientId, target.ClientId);
                    relay.MarkDirectOpened(direct.TransportPath);
                    metrics.For(target.ClientId, relay.ChannelId).PeerDirectOpened();
                }

                var callerReady = new PeerDirectTargetReadyMessage(direct.Binding, direct.AttemptSeq, handshakeId);
                await caller.SendPeerControlAsync(new Frame(FrameType.PeerDirectTargetReady, JsonProtocolSerializer.Serialize(callerReady)), setupTimeout.Token);
            }

            await RunDirectActiveLoopAsync(relay, direct);
        }
        catch (AuditUnavailableException exception)
        {
            logger.LogWarning(exception, "Direct opening audit unavailable for {ConnectionId}.", relay.ConnectionId);
            Cleanup(relay, "audit_unavailable");
            await TryRejectAfterDirectAsync(caller, requestId, ErrorCode.ChannelUnavailable, callerCancellation);
        }
        catch (PeerDirectAuthMismatchException)
        {
            Cleanup(relay, "peer_direct_auth_failed");
            await TryRejectAfterDirectAsync(caller, requestId, ErrorCode.AuthFailed, callerCancellation);
        }
        catch (Exception ex) when (!relay.Opened)
        {
            if (direct.AuthFailed)
            {
                Cleanup(relay, "peer_direct_auth_failed");
                await TryRejectAfterDirectAsync(caller, requestId, ErrorCode.AuthFailed, callerCancellation);
            }
            else if (!openingAttempted && !callerCancellation.IsCancellationRequested && !relay.Completed &&
                     caller.IsReady && target.IsReady && direct.IsAuthorized())
            {
                logger.LogInformation(ex, "Peer direct attempt {ConnectionId} fell back to relay.", relay.ConnectionId);
                await SendDirectCancelAsync(direct, direct.CancelReason ?? "probe_failed", authFailed: false);
                var ackWaitPassed = false;
                try
                {
                    using var ackTimeout = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation, caller.LifetimeToken, target.LifetimeToken, relay.LifetimeToken);
                    ackTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                    await direct.WaitCancelAcksAsync(ackTimeout.Token);
                    lock (relay)
                        ackWaitPassed = direct.IsAuthorized() && caller.IsReady && target.IsReady && !relay.Completed && direct.TryCommitFallback();
                }
                catch { }

                if (ackWaitPassed)
                {
                    fallbackNeeded = true;
                }
                else
                {
                    Cleanup(relay, direct.AuthFailed ? "peer_direct_auth_failed" : "peer_direct_fallback_rejected");
                    await TryRejectAfterDirectAsync(caller, requestId, direct.AuthFailed ? ErrorCode.AuthFailed : ErrorCode.ChannelUnavailable, callerCancellation);
                }
            }
            else
            {
                Cleanup(relay, relay.Completed ? relay.EndReason : "peer_direct_aborted");
                await TryRejectAfterDirectAsync(caller, requestId, ErrorCode.ChannelUnavailable, callerCancellation);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Peer direct active loop ended with error for {ConnectionId}.", relay.ConnectionId);
            Cleanup(relay, "transport_error");
        }
        finally
        {
            if (!fallbackNeeded)
            {
                Cleanup(relay, "peer_direct_aborted");
                relay.CompleteProcessing();
            }
        }

        if (fallbackNeeded)
        {
            // Serialized same-mode relay fallback re-uses the same logical ConnectionId & Setup authorization.
            var newBinding = direct.Binding with { AttemptId = Guid.NewGuid() };
            relay.Setup = new PeerRelaySetup(newBinding, TimeSpan.FromMilliseconds(setupTimeoutMilliseconds), direct.IsAuthorized);
            await OpenRelayAsync(relay, requestId, null, setupTimeoutMilliseconds, callerCancellation);
        }
    }

    private async Task RunDirectActiveLoopAsync(PeerRelay relay, PeerDirectSessionState direct)
    {
        var closeReason = "completed";
        using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var closeTask = direct.WaitClosedAsync(relay.LifetimeToken);
        var tickTask = tick.WaitForNextTickAsync(relay.LifetimeToken).AsTask();
        try
        {
            while (true)
            {
                var done = await Task.WhenAny(closeTask, tickTask);
                if (done == closeTask)
                {
                    closeReason = await closeTask;
                    break;
                }
                if (!await tickTask) break;
                tickTask = tick.WaitForNextTickAsync(relay.LifetimeToken).AsTask();
                if (direct.LeaseExpired || !direct.IsAuthorized())
                {
                    closeReason = direct.IsAuthorized() ? "lease_expired" : "configuration_changed";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            closeReason = relay.EndReason;
        }

        Cleanup(relay, closeReason);
    }

    private async Task<(long DeltaToTarget, long DeltaToCaller, long TotalToTarget, long TotalToCaller)> SettleDirectLeaseAsync(
        Guid connectionId, (long ToTarget, long ToCaller, long Seq) report, AuditEvent closing, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await leaseStore!.MarkClosedAsync(connectionId, report.ToTarget, report.ToCaller, report.Seq, closing, cancellationToken);
            }
            catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning(exception, "Direct lease settlement pending for {ConnectionId}.", connectionId);
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }
    }

    internal async Task HandleDirectFrameAsync(Session sender, Frame frame, CancellationToken cancellationToken)
    {
        switch (frame.Type)
        {
            case FrameType.PeerDirectCandidates:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectCandidatesMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.AttemptId != direct.AttemptId || msg.AttemptSeq != direct.AttemptSeq)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct candidates belong to another session.");
                var peer = sender == relay.Caller ? relay.Target : relay.Caller;
                var observed = sender.ControlRemoteIp is { } source ? PeerProbePolicy.NormalizeIp(source) : null;
                var candidates = (msg.Candidates ?? []).Take(8).Where(candidate =>
                    IPAddress.TryParse(candidate.Address, out var address) &&
                    !PeerProbePolicy.IsAlwaysDenied(address) &&
                    (PeerProbePolicy.IsPrivateOrInternal(address) || PeerProbePolicy.NormalizeIp(address).Equals(observed)));
                var clamped = new PeerDirectCandidatesMessage(msg.ConnectionId, msg.AttemptId, msg.AttemptSeq, candidates.ToArray());
                using var candidateLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, relay.LifetimeToken);
                try
                {
                    await direct.WaitStartSentAsync(peer == relay.Target, candidateLifetime.Token);
                    await TrySendPeerControlAsync(peer, new Frame(FrameType.PeerDirectCandidates, JsonProtocolSerializer.Serialize(clamped)), candidateLifetime.Token);
                }
                catch (OperationCanceledException) when (candidateLifetime.IsCancellationRequested) { }
                break;
            }
            case FrameType.PeerDirectLeaseAck:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectLeaseAckMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.AttemptId != direct.AttemptId)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct lease acknowledgement belongs to another session.");
                direct.RecordLeaseAck(sender == relay.Target, msg);
                break;
            }
            case FrameType.PeerDirectReady:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectReadyMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.Binding.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.Binding.AttemptId != direct.AttemptId)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct readiness belongs to another session.");
                direct.TryRecordReady(sender == relay.Target, msg);
                break;
            }
            case FrameType.PeerDirectTargetReady:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectTargetReadyMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.Binding.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.Binding.AttemptId != direct.AttemptId)
                    return;
                if (sender != relay.Target)
                    throw new ProtocolException("Direct TargetReady must come from target.");
                direct.TryRecordTargetReady(true, msg);
                break;
            }
            case FrameType.PeerDirectCancel:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectCancelMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.AttemptId != direct.AttemptId)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct cancel belongs to another session.");
                direct.RecordCancel(sender == relay.Target, msg);
                if (msg.AttemptSeq == direct.AttemptSeq && direct.LeaseCommitted)
                    Cleanup(relay, direct.AuthFailed ? "peer_direct_auth_failed" : direct.CancelReason ?? "peer_direct_cancelled");
                break;
            }
            case FrameType.PeerDirectCancelAck:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectCancelAckMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.AttemptId != direct.AttemptId)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct cancel ack belongs to another session.");
                direct.RecordCancelAck(sender == relay.Target, msg);
                break;
            }
            case FrameType.PeerDirectLeaseRenew:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectLeaseRenewMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.ConnectionId, out var relay) || relay.Completed || relay.Direct is not { } direct ||
                    msg.AttemptId != direct.AttemptId || msg.AttemptSeq != direct.AttemptSeq)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct lease renew belongs to another session.");
                if (!direct.CanRenew()) return;
                if (msg.LeaseId != direct.LeaseId || !direct.IsAuthorized() || relay.Completed)
                {
                    await TrySendPeerControlAsync(sender, new Frame(FrameType.PeerDirectRevoke,
                        JsonProtocolSerializer.Serialize(new PeerDirectRevokeMessage(msg.ConnectionId, msg.AttemptId, "lease_rejected"))), cancellationToken);
                    direct.ForceClose("configuration_changed");
                    return;
                }
                var maxLeaseMs = (long)direct.LeaseDurationSeconds * 1000L;
                var isCaller = sender == relay.Caller;
                bool accepted;
                long deltaTarget, deltaCaller;
                try
                {
                    (accepted, deltaTarget, deltaCaller) = await leaseStore!.RenewLeaseAsync(
                        msg.ConnectionId, maxLeaseMs, msg.BytesToTarget, msg.BytesToCaller, isCaller ? msg.ReportSeq : -1, cancellationToken);
                }
                catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogWarning(exception, "Could not renew direct lease {ConnectionId}.", msg.ConnectionId);
                    Cleanup(relay, "lease_storage_unavailable");
                    return;
                }
                if (accepted && isCaller)
                {
                    direct.RecordCallerBytes(msg.BytesToTarget, msg.BytesToCaller, msg.ReportSeq);
                    var chMetrics = metrics.For(relay.Target.ClientId, relay.ChannelId);
                    chMetrics.AddPeerDirectToTarget(deltaTarget);
                    chMetrics.AddPeerDirectToCaller(deltaCaller);
                    var latest = direct.LatestCallerBytes;
                    relay.SetDirectBytes(latest.ToTarget, latest.ToCaller);
                }
                if (!accepted || !direct.IsAuthorized() || relay.Completed)
                {
                    Cleanup(relay, "lease_rejected");
                    return;
                }
                var replyGrant = new PeerDirectLeaseGrantMessage(
                    msg.ConnectionId, msg.AttemptId, msg.AttemptSeq, msg.LeaseId,
                    direct.LeaseDurationSeconds * 1000,
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
                    IsRenewal: true, RenewalSeq: msg.RenewalSeq);
                using var renewalDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, relay.LifetimeToken);
                renewalDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await SendLeaseGrantAsync(direct, sender, new Frame(FrameType.PeerDirectLeaseGrant, JsonProtocolSerializer.Serialize(replyGrant)),
                        renewal: true, renewalDeadline.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ProtocolException)
                {
                    Cleanup(relay, "lease_grant_failed");
                }
                break;
            }
            case FrameType.PeerDirectClosed:
            {
                var msg = JsonProtocolSerializer.Deserialize<PeerDirectClosedMessage>(frame.Payload.Span);
                if (!relays.TryGetValue(msg.ConnectionId, out var relay) || relay.Direct is not { } direct ||
                    msg.AttemptId != direct.AttemptId)
                    return;
                if (sender != relay.Caller && sender != relay.Target)
                    throw new ProtocolException("Direct closed belongs to another session.");
                direct.RecordClosed(sender == relay.Target, msg);
                break;
            }
        }
    }

    private static async Task SendLeaseGrantAsync(PeerDirectSessionState direct, Session recipient, Frame frame,
        bool renewal, CancellationToken ct)
    {
        if (!direct.TryBeginLeaseWrite(renewal)) return;
        var delivered = false;
        try
        {
            await recipient.SendPeerControlDrainedAsync(frame, ct);
            delivered = true;
        }
        catch (FrameWriteException)
        {
            // The payload may have reached the peer before the flush failed.
            delivered = true;
            throw;
        }
        finally { direct.FinishLeaseWrite(delivered); }
    }

    private static async Task SendDirectCancelAsync(PeerDirectSessionState direct, string reasonCode, bool authFailed)
    {
        var frame = new Frame(FrameType.PeerDirectCancel, JsonProtocolSerializer.Serialize(
            new PeerDirectCancelMessage(direct.Relay.ConnectionId, direct.AttemptId, direct.AttemptSeq, reasonCode, authFailed)));
        await Task.WhenAll(
            TrySendPeerControlAsync(direct.Relay.Caller, frame, CancellationToken.None),
            TrySendPeerControlAsync(direct.Relay.Target, frame, CancellationToken.None));
    }

    private static async Task SendDirectRevokeAsync(PeerDirectSessionState direct, string reasonCode)
    {
        var frame = new Frame(FrameType.PeerDirectRevoke, JsonProtocolSerializer.Serialize(
            new PeerDirectRevokeMessage(direct.Relay.ConnectionId, direct.AttemptId, reasonCode)));
        await Task.WhenAll(
            TrySendPeerControlAsync(direct.Relay.Caller, frame, CancellationToken.None),
            TrySendPeerControlAsync(direct.Relay.Target, frame, CancellationToken.None));
    }

    private static async Task TrySendPeerControlAsync(Session session, Frame frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, session.LifetimeToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { await session.SendPeerControlAsync(frame, timeout.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ProtocolException) { }
    }

    private static async Task TryRejectAfterDirectAsync(Session caller, Guid requestId, ErrorCode code, CancellationToken callerCancellation)
    {
        if (!caller.IsReady || callerCancellation.IsCancellationRequested) return;
        using var reply = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation, caller.LifetimeToken);
        reply.CancelAfter(TimeSpan.FromSeconds(1));
        try { await SendRejectionAsync(caller, requestId, code, reply.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ProtocolException) { }
    }

    private async Task OpenRelayAsync(PeerRelay relay, Guid requestId, HttpIngressContext? httpIngress, int setupTimeoutMilliseconds, CancellationToken callerCancellation)
    {
        var caller = relay.Caller;
        var target = relay.Target;
        var reason = "target_send_failed";
        try
        {
            using (var sending = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation, caller.LifetimeToken, target.LifetimeToken, relay.LifetimeToken))
            {
                sending.CancelAfter(relay.OpenTimeout > TimeSpan.Zero ? relay.OpenTimeout : TimeSpan.FromSeconds(5));
                var open = new PeerOpenMessage(relay.ConnectionId, target.SessionId, caller.ClientId, relay.ChannelId, relay.TargetToken, relay.Encrypted, relay.TransportProtocol, httpIngress)
                    { SetupTimeoutMilliseconds = setupTimeoutMilliseconds, RelayBinding = relay.Setup?.Binding };
                await target.SendPeerControlAsync(new Frame(FrameType.PeerOpen, JsonProtocolSerializer.Serialize(open, target.ProtocolVersion)), sending.Token);
                reason = "caller_send_failed";
                var grant = new PeerOpenGrantedMessage(requestId, relay.ConnectionId, caller.SessionId, relay.CallerToken, relay.Encrypted, relay.TransportProtocol, httpIngress)
                    { SetupTimeoutMilliseconds = setupTimeoutMilliseconds, RelayBinding = relay.Setup?.Binding };
                await caller.SendPeerControlAsync(new Frame(FrameType.PeerOpenGranted, JsonProtocolSerializer.Serialize(grant, caller.ProtocolVersion)), sending.Token);
            }
            await RunAsync(relay);
        }
        catch (Exception ex)
        {
            Cleanup(relay, callerCancellation.IsCancellationRequested || !caller.IsReady || !target.IsReady ? "session_closed" : reason);
            logger.LogWarning(ex, "Could not deliver peer open for {ConnectionId}.", relay.ConnectionId);
            if (reason == "target_send_failed" && caller.IsReady && !callerCancellation.IsCancellationRequested)
            {
                using var reply = CancellationTokenSource.CreateLinkedTokenSource(callerCancellation, caller.LifetimeToken);
                reply.CancelAfter(TimeSpan.FromSeconds(1));
                try { await SendRejectionAsync(caller, requestId, ErrorCode.ChannelUnavailable, reply.Token); }
                catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or ProtocolException) { }
            }
        }
        finally { relay.CompleteProcessing(); }
    }

    internal void ReportSetup(Session sender, FrameType type, PeerRelaySignal signal)
    {
        if (signal.Binding is null) throw new ProtocolException("Missing relay control binding.");
        if (!relays.TryGetValue(signal.Binding.ConnectionId, out var relay)) return;
        if (sender != relay.Target && sender != relay.Caller) throw new ProtocolException("Relay control belongs to another session.");
        if (relay.Setup is not { } setup || signal.Binding != setup.Binding) return;
        if (type == FrameType.PeerRelayAborted) Cleanup(relay, "peer_setup_aborted");
        else if (!relay.AuditOpened || !setup.Report(sender == relay.Target, type, signal))
            Cleanup(relay, "peer_setup_rejected");
    }

    private async Task ConfirmSetupAsync(PeerRelay relay, PeerRelaySetup setup)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(relay.LifetimeToken, relay.Caller.LifetimeToken, relay.Target.LifetimeToken);
        deadline.CancelAfter(setup.Timeout);
        try
        {
            await setup.ConfirmAsync(relay.Caller, relay.Target, deadline.Token);
            ActivateRelay(relay, deadline.Token);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ProtocolException or InvalidOperationException)
        {
            Cleanup(relay, "peer_setup_aborted");
        }
        catch (Exception error)
        {
            logger.LogError(error, "Peer readiness confirmation failed for {ConnectionId}.", relay.ConnectionId);
            Cleanup(relay, "peer_setup_aborted");
        }
    }

    private static async Task NotifyAbortAsync(Session session, Frame aborted)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.LifetimeToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try { await session.SendPeerControlAsync(aborted, timeout.Token); }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException) { }
    }

    public bool TryBind(PeerBindDataMessage? message, DataTunnel tunnel, out PeerRelay? relay)
    {
        relay = null;
        if (message is null || message.Role is not ("caller" or "target") || string.IsNullOrEmpty(message.Token)) return false;
        if (!relays.TryGetValue(message.ConnectionId, out var candidate) ||
            tunnel.Writer.ProtocolVersion != (message.Role == "caller" ? candidate.Caller : candidate.Target).ProtocolVersion ||
            !candidate.TryBind(message, tunnel)) return false;
        relay = candidate;
        return true;
    }

    public void CancelSession(Guid sessionId)
    {
        recentPeerRequests.TryRemove(sessionId, out _);
        foreach (var relay in relays.Values.Where(relay => relay.Caller.SessionId == sessionId || relay.Target.SessionId == sessionId)) Cleanup(relay, "session_closed");
    }

    public void RevokeClientConnections(string clientId)
    {
        foreach (var relay in relays.Values.Where(relay => relay.Caller.ClientId == clientId || relay.Target.ClientId == clientId)) Cleanup(relay, "client_revoked");
    }

    public ConnectionStatus[] ListConnections(string clientId, string channelId) => relays.Values
        .Where(relay => relay.Target.ClientId == clientId && relay.ChannelId == channelId && !relay.Completed)
        .Select(relay => relay.Snapshot()).ToArray();

    public bool TryDisconnect(string clientId, string channelId, Guid connectionId)
    {
        if (!relays.TryGetValue(connectionId, out var relay) || relay.Completed || relay.Target.ClientId != clientId || relay.ChannelId != channelId) return false;
        Cleanup(relay, "admin_disconnected");
        return true;
    }

    public void RevokeChangedConnections(ClientConfiguration previous, ClientConfiguration updated)
    {
        foreach (var relay in relays.Values)
        {
            if (relay.Target.ClientId == previous.ClientId)
            {
                var before = previous.Channels.SingleOrDefault(channel => channel.ChannelId == relay.ChannelId);
                var after = updated.Channels.SingleOrDefault(channel => channel.ChannelId == relay.ChannelId);
                if (before is null || !before.HasSameRuntimeSettings(after)) { Cleanup(relay, "configuration_changed"); continue; }
            }
            if (relay.Caller.ClientId == previous.ClientId)
            {
                var before = previous.OutboundMappings.SingleOrDefault(mapping => mapping.MappingId == relay.MappingId);
                var after = updated.OutboundMappings.SingleOrDefault(mapping => mapping.MappingId == relay.MappingId);
                if (before != after) Cleanup(relay, "configuration_changed");
            }
        }
    }

    private async Task RunAsync(PeerRelay relay)
    {
        Task setup = Task.CompletedTask;
        try
        {
            using var timeout = new CancellationTokenSource(relay.OpenTimeout);
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, relay.LifetimeToken);
            var (caller, target) = await relay.WaitForBothAsync(opening.Token);
            if (!relay.TryBeginAuditOpening()) return;
            var auditRecorded = false;
            try
            {
                await audit.RecordAsync(new AuditEvent("peer_connection_opened", "success")
                {
                    ConnectionId = relay.ConnectionId, ClientId = relay.Target.ClientId, ChannelId = relay.ChannelId,
                    MappingId = relay.MappingId, CallerClientId = relay.Caller.ClientId, TargetClientId = relay.Target.ClientId,
                    TransportPath = PeerTransportPaths.Relay, Encrypted = relay.Encrypted
                }, opening.Token);
                auditRecorded = true;
            }
            finally { relay.CompleteAuditOpening(auditRecorded); }
            var accepted = new Frame(FrameType.PeerBindAccepted, JsonProtocolSerializer.Serialize(new PeerBindAcceptedMessage(relay.ConnectionId)));
            await caller.Writer.WriteAsync(accepted, opening.Token);
            await target.Writer.WriteAsync(accepted, opening.Token);
            if (relay.Setup is null) ActivateRelay(relay, relay.LifetimeToken);
            using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(relay.LifetimeToken);
            if (relay.Setup is { } negotiation) setup = ConfirmSetupAsync(relay, negotiation);
            using var idle = new RelayIdleWatch(IdleTimeoutFor(relay.TransportProtocol, runtime.Configuration.Server.Limits.TcpIdleTimeoutSeconds), relayCancellation.Token, startAfter: setup);
            TcpKeepAlive.Enable(caller.Socket);
            TcpKeepAlive.Enable(target.Socket);
            var channelMetrics = metrics.For(relay.Target.ClientId, relay.ChannelId);
            var callerToTarget = ForwardAsync(caller.Reader, target.Writer, count => { channelMetrics.AddPeerCiphertextToTarget(count); relay.AddToTarget(count); idle.Touch(); }, idle.Token);
            var targetToCaller = ForwardAsync(target.Reader, caller.Writer, count => { channelMetrics.AddPeerCiphertextToCaller(count); relay.AddToCaller(count); idle.Touch(); }, idle.Token);
            var first = await Task.WhenAny(callerToTarget, targetToCaller);
            var remaining = first == callerToTarget ? targetToCaller : callerToTarget;
            if (first.IsFaulted || first.IsCanceled) relayCancellation.Cancel();
            else if (await first)
            {
                relay.SetEndReason("reset");
                relayCancellation.Cancel();
            }
            else
            {
                using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(relayCancellation.Token);
                var drainDelay = Task.Delay(TimeSpan.FromSeconds(runtime.Configuration.Server.Limits.HalfCloseDrainTimeoutSeconds), drainCts.Token);
                var winner = await Task.WhenAny(remaining, drainDelay);
                drainCts.Cancel();
                try { await drainDelay; }
                catch (OperationCanceledException) { }
                if (winner != remaining) relayCancellation.Cancel();
            }
            await Task.WhenAll(callerToTarget, targetToCaller);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ProtocolException or AuditUnavailableException)
        {
            relay.SetEndReason(exception is AuditUnavailableException ? "audit_unavailable" : exception is OperationCanceledException ? "cancelled" : "transport_error");
            logger.LogWarning(exception, "Peer relay {ConnectionId} ended.", relay.ConnectionId);
        }
        catch (Exception exception)
        {
            relay.SetEndReason("unexpected");
            logger.LogError(exception, "Peer relay {ConnectionId} failed unexpectedly.", relay.ConnectionId);
        }
        finally
        {
            Cleanup(relay, relay.EndReason);
            await setup;
        }
    }

    internal static int PeerSetupTimeoutMilliseconds(int openTimeoutSeconds, int targetConnectTimeoutSeconds)
    {
        var milliseconds = (long)Math.Max(1, openTimeoutSeconds) * 1000L + (long)Math.Max(1, targetConnectTimeoutSeconds) * 1000L;
        return milliseconds >= int.MaxValue ? int.MaxValue : (int)milliseconds;
    }

    private void ActivateRelay(PeerRelay relay, CancellationToken token)
    {
        lock (relay)
        {
            token.ThrowIfCancellationRequested();
            if (relay.Setup is { } setup && !setup.IsAuthorized()) throw new ProtocolException("Relay authorization was revoked before activation.");
            if (relay.Completed || !relay.TryReleasePending()) return;
            pendingLimit.Release();
            ReleasePendingQuotas(relay.Caller.ClientId, relay.Target.ClientId);
            relay.MarkOpened();
            metrics.For(relay.Target.ClientId, relay.ChannelId).PeerOpened();
        }
    }

    internal static TimeSpan IdleTimeoutFor(string transportProtocol, int tcpIdleTimeoutSeconds) =>
        transportProtocol == "udp" ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Max(0, tcpIdleTimeoutSeconds));

    private static async Task<bool> ForwardAsync(FrameReader reader, FrameWriter writer, Action<int> bytesWritten, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await reader.ReadAsync(ProtocolConstants.MaxDataPayloadLength, cancellationToken)
                ?? throw new IOException("Peer data tunnel ended before FIN.");
            if (frame.Type is not (FrameType.Data or FrameType.Fin or FrameType.Reset)) throw new ProtocolException("Unexpected peer data frame.");
            await writer.WriteAsync(frame, cancellationToken);
            if (frame.Type == FrameType.Data) bytesWritten(frame.Payload.Length);
            if (frame.Type != FrameType.Data) return frame.Type == FrameType.Reset;
        }
    }

    private bool TryRememberPeerRequest(Guid sessionId, Guid requestId)
    {
        var now = Stopwatch.GetTimestamp();
        var window = recentPeerRequests.GetOrAdd(sessionId, _ => new ConcurrentDictionary<Guid, long>());
        while (true)
        {
            if (window.TryAdd(requestId, now))
            {
                if (window.Count > RecentRequestsPerSession) PrunePeerRequests(window, now);
                return true;
            }

            if (!window.TryGetValue(requestId, out var seen)) continue;
            if (now - seen <= RecentRequestWindowTicks) return false;
            if (window.TryUpdate(requestId, now, seen)) return true;
        }
    }

    private static void PrunePeerRequests(ConcurrentDictionary<Guid, long> window, long now)
    {
        foreach (var entry in window)
        {
            if (now - entry.Value > RecentRequestWindowTicks) window.TryRemove(entry.Key, out _);
        }

        while (window.Count > RecentRequestsPerSession)
        {
            var oldestTicks = long.MaxValue;
            var oldestId = Guid.Empty;
            var found = false;
            foreach (var entry in window)
            {
                if (entry.Value >= oldestTicks) continue;
                oldestTicks = entry.Value;
                oldestId = entry.Key;
                found = true;
            }

            if (!found || !window.TryRemove(oldestId, out _)) return;
        }
    }

    private async Task RejectAsync(Session caller, Guid requestId, ErrorCode errorCode, CancellationToken cancellationToken)
    {
        try { await audit.RecordAsync(new AuditEvent("peer_connection_rejected", "denied")
            { ClientId = caller.ClientId, CallerClientId = caller.ClientId, ReasonCode = errorCode.ToString() }, cancellationToken); }
        catch (AuditUnavailableException) { /* The request is rejected regardless; diagnostics carry the storage failure. */ }
        await SendRejectionAsync(caller, requestId, errorCode, cancellationToken);
    }

    private static ValueTask SendRejectionAsync(Session caller, Guid requestId, ErrorCode errorCode, CancellationToken cancellationToken) =>
        caller.SendPeerControlAsync(new Frame(FrameType.PeerOpenRejected, JsonProtocolSerializer.Serialize(new PeerOpenRejectedMessage(requestId, errorCode))), cancellationToken);

    private void Cleanup(PeerRelay relay, string reason)
    {
        lock (relay)
        {
            if (relay.Completed || !relays.TryGetValue(relay.ConnectionId, out var current) || !ReferenceEquals(current, relay)) return;
            relay.Direct?.StopLeaseGrants();
            relay.Complete(reason);
            if (relay.Direct is null) relays.TryRemove(new KeyValuePair<Guid, PeerRelay>(relay.ConnectionId, relay));
        }
        _ = FinishCleanupAsync(relay);
    }

    private async Task FinishCleanupAsync(PeerRelay relay)
    {
        // A successful write can finish after cancellation and still counts toward the closing audit.
        await relay.WaitForProcessingAsync();
        var channelMetrics = metrics.For(relay.Target.ClientId, relay.ChannelId);
        if (relay.Opened) channelMetrics.PeerClosed(); else channelMetrics.PeerFailed();
        if (relay.TryReleasePending())
        {
            pendingLimit.Release();
            ReleasePendingQuotas(relay.Caller.ClientId, relay.Target.ClientId);
        }
        if (relay.Direct is { } direct)
        {
            var notification = direct.Active || direct.LeaseCommitted
                ? SendDirectRevokeAsync(direct, relay.EndReason)
                : SendDirectCancelAsync(direct, relay.EndReason, direct.AuthFailed);
            var releaseQuota = ReleaseDirectQuotasAsync(relay, direct);
            if (direct.Active)
            {
                try { await direct.WaitCallerClosedAsync(settlementLifetime); }
                catch (TimeoutException) { logger.LogDebug("Final direct byte counts unavailable for {ConnectionId}.", relay.ConnectionId); }
                catch (OperationCanceledException) when (settlementLifetime.IsCancellationRequested) { }
            }
            var authoritative = direct.SealFinalBytes();
            await releaseQuota;
            relays.TryRemove(new KeyValuePair<Guid, PeerRelay>(relay.ConnectionId, relay));
            await Task.WhenAll(notification, RecordTerminationAsync(relay, authoritative));
            return;
        }

        ReleaseConnectionQuotas(relay);
        if (!relay.Opened && relay.Setup is { } setup)
        {
            var aborted = new Frame(FrameType.PeerRelayAborted, JsonProtocolSerializer.Serialize(new PeerRelaySignal(setup.Binding, "")));
            await Task.WhenAll(NotifyAbortAsync(relay.Caller, aborted), NotifyAbortAsync(relay.Target, aborted), RecordTerminationAsync(relay));
        }
        else await RecordTerminationAsync(relay);
    }

    private async Task ReleaseDirectQuotasAsync(PeerRelay relay, PeerDirectSessionState direct)
    {
        try { await direct.WaitLeaseClosureAsync(settlementLifetime); }
        catch (OperationCanceledException) when (settlementLifetime.IsCancellationRequested) { }
        finally { ReleaseConnectionQuotas(relay); }
    }

    private void ReleaseConnectionQuotas(PeerRelay relay)
    {
        limit.Release();
        ReleaseQuotas(relay.Caller.ClientId, relay.Target.ClientId, relay.ChannelId);
    }

    private async Task RecordTerminationAsync(PeerRelay relay, bool? bytesReportedAuthoritative = null)
    {
        await relay.WaitForAuditOpeningAsync();
        var snapshot = relay.Snapshot();
        var transportPath = relay.Direct is { LeaseCommitted: true } committed ? committed.TransportPath : relay.TransportPath;
        try
        {
            var closing = new AuditEvent(relay.AuditOpened ? "peer_connection_closed" : "peer_connection_rejected", relay.Opened && relay.AuditOpened && relay.EndReason == "completed" ? "completed" : "aborted")
            {
                ReasonCode = relay.EndReason, ConnectionId = relay.ConnectionId, ClientId = relay.Target.ClientId,
                ChannelId = relay.ChannelId, MappingId = relay.MappingId, CallerClientId = relay.Caller.ClientId,
                TargetClientId = relay.Target.ClientId, DurationMs = (long)(DateTimeOffset.UtcNow - relay.StartedAtUtc).TotalMilliseconds,
                BytesToTarget = snapshot.BytesToTarget, BytesToCaller = snapshot.BytesToCaller,
                TransportPath = relay.AuditOpened ? transportPath : null,
                BytesReportedAuthoritative = bytesReportedAuthoritative,
                Encrypted = relay.AuditOpened ? relay.Encrypted : null
            };
            if (relay.Direct is { LeaseCommitted: true } direct)
            {
                var (toTarget, toCaller, _, _) = await SettleDirectLeaseAsync(
                    relay.ConnectionId, direct.LatestCallerBytes, closing, settlementLifetime);
                var channelMetrics = metrics.For(relay.Target.ClientId, relay.ChannelId);
                channelMetrics.AddPeerDirectToTarget(toTarget);
                channelMetrics.AddPeerDirectToCaller(toCaller);
            }
            else await audit.RecordAsync(closing);
        }
        catch (Exception exception) { logger.LogError(exception, "Could not persist peer termination audit for {ConnectionId}.", relay.ConnectionId); }
    }

    private bool TryAcquireQuotas(ClientConfiguration caller, ClientConfiguration target, ChannelConfiguration channel)
    {
        var sameClient = string.Equals(caller.ClientId, target.ClientId, StringComparison.Ordinal);
        var (first, second) = string.CompareOrdinal(caller.ClientId, target.ClientId) <= 0 ? (caller, target) : (target, caller);
        var firstLimit = runtime.ClientConnectionLimits.GetOrAdd(first.ClientId, _ => new AdjustableConnectionLimit(first.MaxConnections));
        if (!firstLimit.TryAcquire()) return false;
        var secondLimit = sameClient ? null : runtime.ClientConnectionLimits.GetOrAdd(second.ClientId, _ => new AdjustableConnectionLimit(second.MaxConnections));
        if (secondLimit is not null && !secondLimit.TryAcquire())
        {
            firstLimit.Release();
            return false;
        }
        var firstPending = runtime.ClientPendingLimits.GetOrAdd(first.ClientId, _ => new AdjustableConnectionLimit(first.MaxPendingConnections));
        if (!firstPending.TryAcquire())
        {
            secondLimit?.Release();
            firstLimit.Release();
            return false;
        }
        var secondPending = sameClient ? null : runtime.ClientPendingLimits.GetOrAdd(second.ClientId, _ => new AdjustableConnectionLimit(second.MaxPendingConnections));
        if (secondPending is not null && !secondPending.TryAcquire())
        {
            firstPending.Release();
            secondLimit?.Release();
            firstLimit.Release();
            return false;
        }

        var key = $"{target.ClientId}/{channel.ChannelId}";
        lock (quotaLock)
        {
            if (channelCounts.GetValueOrDefault(key) < channel.MaxConnections)
            {
                channelCounts[key] = channelCounts.GetValueOrDefault(key) + 1;
                return true;
            }
        }

        secondPending?.Release();
        firstPending.Release();
        secondLimit?.Release();
        firstLimit.Release();
        return false;
    }

    private void ReleasePendingQuotas(string callerId, string targetId)
    {
        runtime.ClientPendingLimits[callerId].Release();
        if (!string.Equals(callerId, targetId, StringComparison.Ordinal))
            runtime.ClientPendingLimits[targetId].Release();
    }

    private void ReleaseQuotas(string callerId, string targetId, string channelId)
    {
        var key = $"{targetId}/{channelId}";
        lock (quotaLock)
        {
            channelCounts[key]--;
        }
        runtime.ClientConnectionLimits[callerId].Release();
        if (!string.Equals(callerId, targetId, StringComparison.Ordinal))
            runtime.ClientConnectionLimits[targetId].Release();
    }
}

public sealed class PeerRelay(Session caller, Session target, string channelId, TimeSpan openTimeout, string mappingId = "", string transportProtocol = "tcp", bool encrypted = true)
{
    private readonly byte[] callerToken = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] targetToken = RandomNumberGenerator.GetBytes(32);
    private readonly object tokenLock = new();
    private bool tokensZeroed;
    private readonly TaskCompletionSource<DataTunnel> callerTunnel = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<DataTunnel> targetTunnel = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private int callerBound;
    private int targetBound;
    private int pendingHeld = 1;
    private int opened;
    private int auditOpened;
    private TaskCompletionSource<bool>? auditOpening;
    private TaskCompletionSource? processing;
    private string endReason = "completed";
    private long bytesToTarget;
    private long bytesToCaller;
    public Guid ConnectionId { get; } = Guid.NewGuid();
    public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
    public Session Caller { get; } = caller;
    public Session Target { get; } = target;
    public string ChannelId { get; } = channelId;
    public string TransportProtocol { get; } = transportProtocol;
    public bool Encrypted { get; } = encrypted;
    public string MappingId { get; } = mappingId;
    internal PeerRelaySetup? Setup { get; set; }
    internal PeerDirectSessionState? Direct { get; set; }
    private string transportPath = PeerTransportPaths.Relay;
    public string TransportPath => Volatile.Read(ref transportPath);
    public TimeSpan OpenTimeout { get; } = openTimeout;
    public string CallerToken => Convert.ToBase64String(callerToken);
    public string TargetToken => Convert.ToBase64String(targetToken);
    public Task WaitForCompletionAsync() => completion.Task;
    public CancellationToken LifetimeToken => lifetime.Token;
    public bool Completed => completion.Task.IsCompleted;
    public bool AuditOpened => Volatile.Read(ref auditOpened) == 1;
    public string EndReason => Volatile.Read(ref endReason);
    public bool TryStartProcessing()
    {
        lock (this)
        {
            if (Completed || processing is not null) return false;
            Volatile.Write(ref processing, new(TaskCreationOptions.RunContinuationsAsynchronously));
            return true;
        }
    }
    public void CompleteProcessing() => Volatile.Read(ref processing)?.TrySetResult();
    public Task WaitForProcessingAsync() => Volatile.Read(ref processing)?.Task ?? Task.CompletedTask;

    public bool TryBeginAuditOpening()
    {
        lock (this)
        {
            if (Completed) return false;
            auditOpening = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }
    public void CompleteAuditOpening(bool success)
    {
        if (success) Volatile.Write(ref auditOpened, 1);
        Volatile.Read(ref auditOpening)?.TrySetResult(success);
    }
    public Task<bool> WaitForAuditOpeningAsync() => Volatile.Read(ref auditOpening)?.Task ?? Task.FromResult(false);
    public void SetEndReason(string reason) { lock (this) { if (!Completed) Volatile.Write(ref endReason, reason); } }
    public void Complete(string reason = "completed")
    {
        if (!completion.TrySetResult()) return;
        Volatile.Write(ref endReason, reason == "completed" && !Opened ? "peer_setup_aborted" : reason);
        lifetime.Cancel();
        lock (tokenLock)
        {
            if (!tokensZeroed)
            {
                tokensZeroed = true;
                CryptographicOperations.ZeroMemory(callerToken);
                CryptographicOperations.ZeroMemory(targetToken);
            }
        }
    }
    public bool TryReleasePending() => Interlocked.Exchange(ref pendingHeld, 0) == 1;
    public bool Opened => Volatile.Read(ref opened) == 1;
    public void MarkOpened() => Volatile.Write(ref opened, 1);
    public void MarkDirectOpened(string path) { Volatile.Write(ref transportPath, path); Volatile.Write(ref opened, 1); }
    public void AddToTarget(int count) => Interlocked.Add(ref bytesToTarget, count);
    public void AddToCaller(int count) => Interlocked.Add(ref bytesToCaller, count);
    public void SetDirectBytes(long toTarget, long toCaller) { Interlocked.Exchange(ref bytesToTarget, Math.Max(0, toTarget)); Interlocked.Exchange(ref bytesToCaller, Math.Max(0, toCaller)); }
    public ConnectionStatus Snapshot() => new(ConnectionId, "end-to-end", Opened ? (TransportPath == PeerTransportPaths.Relay ? "relaying" : "direct") : "connecting", Caller.ClientId, StartedAtUtc, Interlocked.Read(ref bytesToTarget), Interlocked.Read(ref bytesToCaller))
    {
        EndToEndEncryptionEnabled = Encrypted,
        TransportPath = Opened ? TransportPath : (Direct?.TransportPath ?? PeerTransportPaths.Relay)
    };

    public bool TryBind(PeerBindDataMessage message, DataTunnel tunnel)
    {
        var callerSide = message.Role == "caller";
        if (!callerSide && message.Role != "target") return false;
        var session = callerSide ? Caller : Target;
        var expected = callerSide ? callerToken : targetToken;
        if (message.SessionId != session.SessionId) return false;
        lock (tokenLock)
        {
            if (tokensZeroed || !TryDecodeToken(message.Token, expected, out var actual)) return false;
            if (!CryptographicOperations.FixedTimeEquals(actual, expected)) return false;
        }
        if (Interlocked.CompareExchange(ref (callerSide ? ref callerBound : ref targetBound), 1, 0) != 0) return false;
        return (callerSide ? callerTunnel : targetTunnel).TrySetResult(tunnel);
    }

    public async Task<(DataTunnel Caller, DataTunnel Target)> WaitForBothAsync(CancellationToken cancellationToken)
    {
        var caller = await callerTunnel.Task.WaitAsync(cancellationToken);
        var target = await targetTunnel.Task.WaitAsync(cancellationToken);
        return (caller, target);
    }

    private static bool TryDecodeToken(string? candidate, byte[] expected, out byte[] actual)
    {
        if (string.IsNullOrEmpty(candidate)) { actual = []; return false; }
        try { actual = Convert.FromBase64String(candidate); }
        catch (FormatException) { actual = []; return false; }
        return actual.Length == expected.Length;
    }
}
