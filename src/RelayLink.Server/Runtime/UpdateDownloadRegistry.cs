using System.Security.Cryptography;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;

namespace RelayLink.Server.Runtime;

public sealed class UpdateDownloadRegistry(UpdateConfiguration settings)
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Lease> leases = [];

    internal Lease? TryGrant(Session session, UpdateDownloadRequestMessage request, ReleaseAsset asset, UpdateCacheStore.ReadLease file,
        Session.UpdatePreparation pending, CancellationToken preparation = default)
    {
        lock (gate)
        {
            if (pending.RequestId != request.RequestId || pending.IsCancelled || !session.IsPreparationActive(pending) ||
                preparation.IsCancellationRequested || !session.IsReady || leases.Count >= settings.MaxConcurrentAgentDownloads || leases.ContainsKey(session.SessionId))
                return null;

            var lease = new Lease(this, session, new UpdateDownloadGrantedMessage(request.RequestId,
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), request.TargetVersion, asset.Name, asset.Size,
                asset.Sha256, DateTimeOffset.UtcNow.AddSeconds(30)), file, pending);
            leases.Add(session.SessionId, lease);
            _ = ExpireAsync(lease, lease.Expiry.Token);
            return leases.ContainsKey(session.SessionId) ? lease : null;
        }
    }

    internal Lease? TryClaim(BindUpdateDownloadMessage bind)
    {
        lock (gate)
        {
            if (!leases.TryGetValue(bind.SessionId, out var lease) || lease.Claimed || lease.Cancelled || lease.Pending.IsCancelled || !lease.Session.IsReady ||
                lease.Grant.RequestId != bind.RequestId || lease.Grant.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
                !UpdateAssets.IsSha256(bind.DownloadToken) ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(lease.Grant.DownloadToken), Convert.FromHexString(bind.DownloadToken)))
                return null;
            lease.Claimed = true;
            lease.Expiry.Cancel();
            return lease;
        }
    }

    internal void Cancel(Session session, Guid requestId)
    {
        Lease? cancelled;
        lock (gate)
        {
            session.CancelUpdatePreparation(requestId);
            if (!leases.TryGetValue(session.SessionId, out cancelled) || cancelled.Grant.RequestId != requestId) return;
            cancelled.Cancelled = true;
            cancelled.TransferCancellation.Cancel();
            // The data connection owns the file handle once it claims the lease.
            if (cancelled.Claimed) return;
            leases.Remove(session.SessionId);
        }
        DisposeResources(cancelled);
    }

    private async Task ExpireAsync(Lease lease, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Session.LifetimeToken);
        try { await Task.Delay(TimeSpan.FromSeconds(30), linked.Token); }
        catch (OperationCanceledException) { }
        Release(lease, unclaimedOnly: true);
    }

    private void Release(Lease lease, bool unclaimedOnly = false)
    {
        lock (gate)
        {
            if (!leases.TryGetValue(lease.Session.SessionId, out var current) || !ReferenceEquals(current, lease) ||
                unclaimedOnly && lease.Claimed) return;
            leases.Remove(lease.Session.SessionId);
        }
        DisposeResources(lease);
    }

    private static void DisposeResources(Lease lease)
    {
        lease.Expiry.Cancel();
        lease.Expiry.Dispose();
        lease.TransferCancellation.Dispose();
        lease.File.Dispose();
    }

    internal sealed class Lease(UpdateDownloadRegistry owner, Session session, UpdateDownloadGrantedMessage grant, UpdateCacheStore.ReadLease file, Session.UpdatePreparation pending) : IDisposable
    {
        public Session Session { get; } = session;
        public UpdateDownloadGrantedMessage Grant { get; } = grant;
        public UpdateCacheStore.ReadLease File { get; } = file;
        public long Generation => File.Generation;
        internal Session.UpdatePreparation Pending { get; } = pending;
        public CancellationTokenSource Expiry { get; } = new();
        public CancellationTokenSource TransferCancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(pending.Token);
        public bool Claimed { get; set; }
        public bool Cancelled { get; set; }

        public void Dispose() => owner.Release(this);
    }
}
