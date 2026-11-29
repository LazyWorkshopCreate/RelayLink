using System.Net.Quic;
using System.Net.Sockets;
using RelayLink.Protocol;
using RelayLink.Transport;

namespace RelayLink.Agent;

internal sealed class PeerDirectAgentAttempt
{
    private readonly object sync = new();
    private readonly TaskCompletionSource<IReadOnlyList<PeerDirectCandidate>> remoteCandidatesTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<PeerDirectLeaseGrantMessage> firstLeaseTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<PeerDirectPrepareMessage> prepareTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<PeerDirectTargetReadyMessage> targetReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource attemptCts;
    private readonly CancellationTokenSource activeCts;
    private readonly ISuspendAwareClock clock;

    private long leaseDeadlineMs;
    private long lastRenewalGrantAtMs;
    private long lastRenewalSentAtMs;
    private TaskCompletionSource<PeerDirectLeaseGrantMessage>? pendingRenewalTcs;
    private bool disposed;

    public PeerDirectAgentAttempt(
        PeerDirectStartMessage start,
        bool isTarget,
        ISuspendAwareClock clock,
        CancellationToken sessionToken)
    {
        Start = start;
        IsTarget = isTarget;
        this.clock = clock;
        attemptCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        activeCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
    }

    public PeerDirectStartMessage Start { get; }
    public bool IsTarget { get; }
    public CancellationToken AttemptToken => attemptCts.Token;
    public CancellationToken ActiveToken => activeCts.Token;
    public Guid LeaseId { get; private set; }
    public bool AuthFailed { get; private set; }
    public string? CancelReason { get; private set; }
    public bool LeaseAnchored { get; private set; }
    public long FirstLeaseStartMs { get; private set; }
    public bool TargetDialed { get; set; }

    public void AnchorFirstLease()
    {
        lock (sync)
        {
            if (LeaseAnchored) return;
            LeaseAnchored = true;
            FirstLeaseStartMs = clock.NowMilliseconds();
            leaseDeadlineMs = FirstLeaseStartMs + (long)Start.LeaseDurationSeconds * 1000L;
        }
    }

    public bool IsFirstLeaseValid()
    {
        lock (sync)
        {
            return LeaseAnchored && clock.NowMilliseconds() < leaseDeadlineMs && !attemptCts.IsCancellationRequested;
        }
    }

    public long RemainingLeaseMs
    {
        get
        {
            lock (sync)
            {
                return LeaseAnchored ? leaseDeadlineMs - clock.NowMilliseconds() : (long)Start.LeaseDurationSeconds * 1000L;
            }
        }
    }

    public void ReceiveCandidates(PeerDirectCandidatesMessage msg)
    {
        if (msg.AttemptSeq != Start.AttemptSeq) return;
        remoteCandidatesTcs.TrySetResult(msg.Candidates ?? []);
    }

    public void ReceiveLeaseGrant(PeerDirectLeaseGrantMessage grant)
    {
        if (grant.AttemptSeq != Start.AttemptSeq) return;
        lock (sync)
        {
            if (!grant.IsRenewal)
            {
                LeaseId = grant.LeaseId;
                var grantedDuration = grant.LeaseDurationMs > 0 ? grant.LeaseDurationMs : (long)Start.LeaseDurationSeconds * 1000L;
                // First lease deadline cannot exceed firstReadySentMs + leaseDurationMs (clamped from send time).
                var serverCap = clock.NowMilliseconds() + grantedDuration;
                if (LeaseAnchored)
                    leaseDeadlineMs = Math.Min(leaseDeadlineMs, serverCap);
                else
                    leaseDeadlineMs = serverCap;
                lastRenewalGrantAtMs = clock.NowMilliseconds();
                firstLeaseTcs.TrySetResult(grant);
            }
            else if (grant.LeaseId == LeaseId)
            {
                var now = clock.NowMilliseconds();
                var duration = grant.LeaseDurationMs > 0 ? grant.LeaseDurationMs : (long)Start.LeaseDurationSeconds * 1000L;
                var anchor = lastRenewalSentAtMs > 0 ? Math.Min(lastRenewalSentAtMs, now) : now;
                leaseDeadlineMs = anchor + duration;
                lastRenewalGrantAtMs = now;
                pendingRenewalTcs?.TrySetResult(grant);
            }
        }
    }

    public void ReceivePrepare(PeerDirectPrepareMessage prepare)
    {
        if (prepare.AttemptSeq != Start.AttemptSeq || prepare.Binding != Start.Binding)
        {
            CancelPreActive("prepare_mismatch", authFailed: true);
            return;
        }
        prepareTcs.TrySetResult(prepare);
    }

    public void ReceiveTargetReady(PeerDirectTargetReadyMessage ready)
    {
        if (ready.AttemptSeq != Start.AttemptSeq || ready.Binding != Start.Binding)
        {
            CancelPreActive("target_ready_mismatch", authFailed: true);
            return;
        }
        targetReadyTcs.TrySetResult(ready);
    }

    public void CancelPreActive(string reason, bool authFailed)
    {
        lock (sync)
        {
            if (authFailed) AuthFailed = true;
            CancelReason ??= reason;
            if (disposed) return;
        }
        // Cancel activeCts before attemptCts: if an attempt callback triggers immediate cleanup/Dispose(),
        // SafeCancel still guards against concurrent ObjectDisposedException on either CTS.
        SafeCancel(activeCts);
        SafeCancel(attemptCts);
        remoteCandidatesTcs.TrySetCanceled();
        firstLeaseTcs.TrySetCanceled();
        prepareTcs.TrySetCanceled();
        targetReadyTcs.TrySetCanceled();
    }

    public void RevokeActive(string reason)
    {
        lock (sync)
        {
            CancelReason ??= reason;
            if (disposed) return;
        }
        SafeCancel(attemptCts);
        SafeCancel(activeCts);
    }

    private static void SafeCancel(CancellationTokenSource cts)
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public Task<IReadOnlyList<PeerDirectCandidate>> WaitRemoteCandidatesAsync(CancellationToken ct) =>
        remoteCandidatesTcs.Task.WaitAsync(ct);

    public Task<PeerDirectLeaseGrantMessage> WaitFirstLeaseAsync(CancellationToken ct) =>
        firstLeaseTcs.Task.WaitAsync(ct);

    public Task<PeerDirectPrepareMessage> WaitPrepareAsync(CancellationToken ct) =>
        prepareTcs.Task.WaitAsync(ct);

    public Task<PeerDirectTargetReadyMessage> WaitTargetReadyAsync(CancellationToken ct) =>
        targetReadyTcs.Task.WaitAsync(ct);

    public Task<PeerDirectLeaseGrantMessage> PrepareRenewalWaiter()
    {
        lock (sync)
        {
            lastRenewalSentAtMs = clock.NowMilliseconds();
            pendingRenewalTcs = new TaskCompletionSource<PeerDirectLeaseGrantMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            return pendingRenewalTcs.Task;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
        }
        try { attemptCts.Dispose(); } catch (ObjectDisposedException) { }
        try { activeCts.Dispose(); } catch (ObjectDisposedException) { }
    }
}

internal static class PeerDirectRelayHelper
{
    public static async Task RelayDirectTcpStreamAsync(
        Socket localSocket,
        Stream directStream,
        CancellationToken cancellationToken,
        TimeSpan halfCloseDrainTimeout,
        TimeSpan tcpIdleTimeout,
        Action abortDirect,
        Action<int>? onToTarget = null,
        Action<int>? onToCaller = null,
        bool isTargetSide = false)
    {
        using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var idle = new RelayIdleWatch(tcpIdleTimeout, relayCts.Token);
        TcpKeepAlive.Enable(localSocket);

        var localToDirect = Task.Run(async () =>
        {
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await localSocket.ReceiveAsync(buffer, SocketFlags.None, idle.Token);
                if (read == 0)
                {
                    if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && directStream is QuicStream quicStream)
                        quicStream.CompleteWrites();
                    else if (directStream is NetworkStream netStream)
                        netStream.Socket.Shutdown(SocketShutdown.Send);
                    idle.Touch();
                    return;
                }
                await directStream.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                idle.Touch();
                if (!isTargetSide) onToTarget?.Invoke(read);
                else onToCaller?.Invoke(read);
            }
        }, relayCts.Token);

        var directToLocal = Task.Run(async () =>
        {
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await directStream.ReadAsync(buffer, idle.Token);
                if (read == 0)
                {
                    localSocket.Shutdown(SocketShutdown.Send);
                    idle.Touch();
                    return;
                }
                var remaining = buffer.AsMemory(0, read);
                while (!remaining.IsEmpty)
                {
                    var sent = await localSocket.SendAsync(remaining, SocketFlags.None, idle.Token);
                    if (sent == 0) throw new IOException("Local socket closed during direct relay.");
                    remaining = remaining[sent..];
                }
                idle.Touch();
                if (!isTargetSide) onToCaller?.Invoke(read);
                else onToTarget?.Invoke(read);
            }
        }, relayCts.Token);

        await RelayPump.CompleteBidirectionalAsync(
            localToDirect,
            directToLocal,
            () => { relayCts.Cancel(); localSocket.Dispose(); abortDirect(); },
            halfCloseDrainTimeout);
    }
}
