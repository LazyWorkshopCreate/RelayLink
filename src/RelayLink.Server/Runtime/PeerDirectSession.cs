using System.Security.Cryptography;
using RelayLink.Protocol;

namespace RelayLink.Server.Runtime;

internal sealed class PeerDirectSessionState
{
    private readonly object sync = new();
    private readonly TaskCompletionSource<string> readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Guid> targetReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource leaseAckTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finalCallerBytesTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource bothPeersClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource callerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource targetStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource leaseWritesDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource cancelAckTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<bool> authorized;

    private string? callerHandshake;
    private string? targetHandshake;
    private Guid? preparationId;
    private bool callerLeaseAck;
    private bool targetLeaseAck;
    private bool callerCancelAck;
    private bool targetCancelAck;
    private bool cancelTargetDialed;
    private bool authFailed;
    private bool preActiveCancelled;
    private bool finalBytesSealed;
    private bool callerClosed;
    private bool targetClosed;
    private bool stopLeaseGrants;
    private int leaseWrites;
    private long leaseDeadlineMs;
    private string? cancelReason;
    private long lastCallerReportSeq = -1;
    private long lastBytesToTarget;
    private long lastBytesToCaller;

    public PeerDirectSessionState(
        PeerRelay relay,
        int attemptSeq,
        string directMode,
        string transportPath,
        int probeTimeoutMs,
        int leaseDurationSeconds,
        int leaseRenewIntervalSeconds,
        string? targetCertificateSha256,
        Func<bool> authorized)
    {
        Relay = relay;
        AttemptSeq = attemptSeq;
        AttemptId = Guid.NewGuid();
        DirectMode = directMode;
        TransportPath = transportPath;
        ProbeTimeoutMs = probeTimeoutMs;
        LeaseDurationSeconds = leaseDurationSeconds;
        LeaseRenewIntervalSeconds = leaseRenewIntervalSeconds;
        TargetCertificateSha256 = targetCertificateSha256;
        this.authorized = authorized;
        ServerChallenge = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        EphemeralBindKey = directMode == PeerDirectModes.TcpPlaintext
            ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            : null;
        Binding = new PeerRelayBinding(
            relay.ConnectionId,
            AttemptId,
            relay.Caller.SessionId,
            relay.Target.SessionId,
            relay.Caller.ClientId,
            relay.Target.ClientId,
            relay.MappingId,
            relay.ChannelId,
            relay.TransportProtocol,
            relay.Encrypted);
    }

    public PeerRelay Relay { get; }
    public Guid AttemptId { get; }
    public int AttemptSeq { get; }
    public string DirectMode { get; }
    public string TransportPath { get; }
    public string ServerChallenge { get; }
    public string? EphemeralBindKey { get; }
    public string? TargetCertificateSha256 { get; }
    public int ProbeTimeoutMs { get; }
    public int LeaseDurationSeconds { get; }
    public int LeaseRenewIntervalSeconds { get; }
    public PeerRelayBinding Binding { get; }
    public Guid LeaseId { get; private set; }
    public bool LeaseCommitted { get; private set; }
    public bool Active { get; private set; }
    public bool AuthFailed { get { lock (sync) return authFailed; } }
    public string? CancelReason { get { lock (sync) return cancelReason; } }
    public bool LeaseExpired { get { lock (sync) return leaseWrites == 0 && Environment.TickCount64 >= leaseDeadlineMs; } }

    public void MarkStartSent(bool toTarget) => (toTarget ? targetStarted : callerStarted).TrySetResult();
    public Task WaitStartSentAsync(bool toTarget, CancellationToken ct) => (toTarget ? targetStarted : callerStarted).Task.WaitAsync(ct);
    public (long ToTarget, long ToCaller, long Seq) LatestCallerBytes { get { lock (sync) return (lastBytesToTarget, lastBytesToCaller, lastCallerReportSeq); } }

    public bool IsAuthorized() => authorized();

    public PeerDirectStartMessage CreateStartMessage() => new(
        Binding,
        AttemptSeq,
        DirectMode,
        ServerChallenge,
        ProbeTimeoutMs,
        LeaseDurationSeconds,
        LeaseRenewIntervalSeconds,
        EphemeralBindKey,
        TargetCertificateSha256)
    { DirectAuthV2 = Relay.Caller.DirectAuthV2 && Relay.Target.DirectAuthV2 };

    public bool TryRecordReady(bool fromTarget, PeerDirectReadyMessage msg)
    {
        lock (sync)
        {
            if (preActiveCancelled || authFailed) return false;
            if (msg.AttemptSeq != AttemptSeq || msg.Binding != Binding || msg.DirectPath != TransportPath)
            {
                MarkAuthFailure("binding_mismatch");
                return false;
            }
            if (msg.HandshakeId is not { Length: 64 } || !msg.HandshakeId.All(char.IsAsciiHexDigitUpper))
            {
                MarkAuthFailure("handshake_invalid");
                return false;
            }

            if (fromTarget)
            {
                if (targetHandshake is not null && targetHandshake != msg.HandshakeId)
                {
                    MarkAuthFailure("handshake_duplicate_mismatch");
                    return false;
                }
                targetHandshake = msg.HandshakeId;
            }
            else
            {
                if (callerHandshake is not null && callerHandshake != msg.HandshakeId)
                {
                    MarkAuthFailure("handshake_duplicate_mismatch");
                    return false;
                }
                callerHandshake = msg.HandshakeId;
            }

            if (callerHandshake is not null && targetHandshake is not null)
            {
                if (!string.Equals(callerHandshake, targetHandshake, StringComparison.Ordinal))
                {
                    MarkAuthFailure("handshake_mismatch");
                    return false;
                }
                readyTcs.TrySetResult(callerHandshake);
            }
            return true;
        }
    }

    public void CommitLease(Guid leaseId)
    {
        lock (sync)
        {
            LeaseId = leaseId;
            LeaseCommitted = true;
            callerLeaseAck = !Relay.Caller.PeerDirectLeaseAckReady;
            targetLeaseAck = !Relay.Target.PeerDirectLeaseAckReady;
            if (callerLeaseAck && targetLeaseAck) leaseAckTcs.TrySetResult();

        }
    }

    public void RecordLeaseAck(bool fromTarget, PeerDirectLeaseAckMessage message)
    {
        lock (sync)
        {
            if (!LeaseCommitted || preActiveCancelled || authFailed || message.LeaseId != LeaseId ||
                message.AttemptSeq != AttemptSeq) return;
            if (fromTarget) targetLeaseAck = true;
            else callerLeaseAck = true;
            if (callerLeaseAck && targetLeaseAck) leaseAckTcs.TrySetResult();
        }
    }

    public Task WaitLeaseAcksAsync(CancellationToken cancellationToken) => leaseAckTcs.Task.WaitAsync(cancellationToken);

    public bool TryBeginPrepare(out Guid id)
    {
        lock (sync)
        {
            id = default;
            if (!LeaseCommitted || preActiveCancelled || authFailed || Relay.Completed || preparationId.HasValue ||
                !callerLeaseAck || !targetLeaseAck) return false;
            id = Guid.NewGuid();
            preparationId = id;
            return true;
        }
    }

    public bool TryRecordTargetReady(bool fromTarget, PeerDirectTargetReadyMessage msg)
    {
        lock (sync)
        {
            if (!fromTarget || preActiveCancelled || authFailed || !preparationId.HasValue || !callerLeaseAck || !targetLeaseAck) return false;
            if (msg.AttemptSeq != AttemptSeq || msg.Binding != Binding ||
                msg.PreparationId != preparationId || !string.Equals(msg.HandshakeId, targetHandshake, StringComparison.Ordinal))
            {
                MarkAuthFailure("target_ready_mismatch");
                return false;
            }
            targetReadyTcs.TrySetResult(msg.PreparationId!.Value);
            return true;
        }
    }

    public bool TryCommitOpen()
    {
        lock (sync)
        {
            if (preActiveCancelled || authFailed || stopLeaseGrants || Active || !targetReadyTcs.Task.IsCompletedSuccessfully)
                return false;
            Active = true;
            return true;
        }
    }

    public bool CanRenew()
    {
        lock (sync) return LeaseCommitted && !stopLeaseGrants && !preActiveCancelled && !authFailed &&
            (leaseWrites > 0 || Environment.TickCount64 < leaseDeadlineMs);
    }

    public bool TryBeginLeaseWrite(bool renewal)
    {
        lock (sync)
        {
            if (!LeaseCommitted || stopLeaseGrants || preActiveCancelled || authFailed ||
                renewal && leaseWrites == 0 && Environment.TickCount64 >= leaseDeadlineMs) return false;
            leaseWrites++;
            return true;
        }
    }

    public void FinishLeaseWrite(bool delivered)
    {
        lock (sync)
        {
            if (delivered)
                leaseDeadlineMs = Environment.TickCount64 + LeaseDurationSeconds * 1000L + DirectLeaseStore.SafetyMarginMs;
            if (--leaseWrites == 0 && stopLeaseGrants) leaseWritesDrained.TrySetResult();
        }
    }

    public void StopLeaseGrants()
    {
        lock (sync)
        {
            stopLeaseGrants = true;
            if (leaseWrites == 0) leaseWritesDrained.TrySetResult();
        }
    }

    public async Task WaitLeaseClosureAsync(CancellationToken ct)
    {
        await leaseWritesDrained.Task.WaitAsync(ct);
        var remaining = Volatile.Read(ref leaseDeadlineMs) - Environment.TickCount64;
        if (remaining <= 0) return;
        try { await bothPeersClosed.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining), ct); }
        catch (TimeoutException) { }
    }

    public void RecordCallerBytes(long toTarget, long toCaller, long seq)
    {
        lock (sync)
        {
            if (!callerClosed && seq > lastCallerReportSeq)
            {
                lastCallerReportSeq = seq;
                lastBytesToTarget = Math.Max(lastBytesToTarget, Math.Max(0, toTarget));
                lastBytesToCaller = Math.Max(lastBytesToCaller, Math.Max(0, toCaller));
            }
        }
    }

    public void RecordCancel(bool fromTarget, PeerDirectCancelMessage msg)
    {
        lock (sync)
        {
            if (msg.AttemptId != AttemptId || msg.AttemptSeq != AttemptSeq) return;
            if (msg.AuthFailed)
            {
                MarkAuthFailure(msg.ReasonCode);
                return;
            }
            preActiveCancelled = true;
            cancelReason ??= string.IsNullOrWhiteSpace(msg.ReasonCode) ? "peer_direct_cancelled" : msg.ReasonCode;
            readyTcs.TrySetCanceled();
            targetReadyTcs.TrySetCanceled();
            leaseAckTcs.TrySetCanceled();
            if (LeaseCommitted) closedTcs.TrySetResult(cancelReason);
        }
    }

    public void RecordCancelAck(bool fromTarget, PeerDirectCancelAckMessage msg)
    {
        lock (sync)
        {
            if (msg.AttemptId != AttemptId || msg.AttemptSeq != AttemptSeq) return;
            if (msg.TargetDialed) cancelTargetDialed = true;
            if (fromTarget) targetCancelAck = true;
            else callerCancelAck = true;
            if (callerCancelAck && targetCancelAck)
                cancelAckTcs.TrySetResult();
        }
    }

    public void RecordClosed(bool fromTarget, PeerDirectClosedMessage msg)
    {
        lock (sync)
        {
            if (msg.AttemptId != AttemptId || msg.AttemptSeq != AttemptSeq) return;
            if (fromTarget) targetClosed = true;
            else
            {
                callerClosed = true;
                if (!finalBytesSealed && !finalCallerBytesTcs.Task.IsCompletedSuccessfully && msg.ReportSeq > lastCallerReportSeq &&
                    msg.BytesToTarget >= lastBytesToTarget && msg.BytesToCaller >= lastBytesToCaller)
                {
                    lastCallerReportSeq = msg.ReportSeq;
                    lastBytesToTarget = msg.BytesToTarget;
                    lastBytesToCaller = msg.BytesToCaller;
                    finalCallerBytesTcs.TrySetResult();
                }
            }
            if (callerClosed && targetClosed) bothPeersClosed.TrySetResult();
            preActiveCancelled = true;
            readyTcs.TrySetCanceled();
            targetReadyTcs.TrySetCanceled();
            leaseAckTcs.TrySetCanceled();
            closedTcs.TrySetResult(string.IsNullOrWhiteSpace(msg.ReasonCode) ? "completed" : msg.ReasonCode);
        }
    }

    public void ForceClose(string reason)
    {
        lock (sync)
        {
            preActiveCancelled = true;
            cancelReason ??= reason;
            readyTcs.TrySetCanceled();
            targetReadyTcs.TrySetCanceled();
            leaseAckTcs.TrySetCanceled();
            cancelAckTcs.TrySetCanceled();
            closedTcs.TrySetResult(reason);
        }
    }

    private void MarkAuthFailure(string reason)
    {
        authFailed = true;
        cancelReason = reason;
        readyTcs.TrySetException(new PeerDirectAuthMismatchException(reason));
        targetReadyTcs.TrySetException(new PeerDirectAuthMismatchException(reason));
        leaseAckTcs.TrySetException(new PeerDirectAuthMismatchException(reason));
        cancelAckTcs.TrySetException(new PeerDirectAuthMismatchException(reason));
        if (LeaseCommitted) closedTcs.TrySetResult("peer_direct_auth_failed");
    }

    public Task<string> WaitReadyAsync(CancellationToken ct) => readyTcs.Task.WaitAsync(ct);
    public Task<Guid> WaitTargetReadyAsync(CancellationToken ct) => targetReadyTcs.Task.WaitAsync(ct);
    public Task WaitCancelAcksAsync(CancellationToken ct) => cancelAckTcs.Task.WaitAsync(ct);
    public bool SealFinalBytes()
    {
        lock (sync)
        {
            finalBytesSealed = true;
            return finalCallerBytesTcs.Task.IsCompletedSuccessfully;
        }
    }

    public Task WaitCallerClosedAsync(CancellationToken ct) => finalCallerBytesTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(500), ct);

    public bool TryCommitFallback()
    {
        lock (sync)
        {
            if (authFailed || cancelTargetDialed || LeaseCommitted || !callerCancelAck || !targetCancelAck)
                return false;
            Relay.Direct = null;
            return true;
        }
    }
    public Task<string> WaitClosedAsync(CancellationToken ct) => closedTcs.Task.WaitAsync(ct);
}

internal sealed class PeerDirectAuthMismatchException(string reason) : Exception(reason);
