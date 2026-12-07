using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Transport;

namespace RelayLink.Server.Runtime;

public sealed class UpdateCheckService(UpdateConfiguration settings, SessionRegistry sessions, GitHubReleaseClient github,
    UpdateCacheStore cache, UpdateDownloadRegistry downloads, AuditService audit, ILogger<UpdateCheckService> logger) : BackgroundService
{
    private readonly RelayLinkPlatformInfo platform = RelayLinkPlatformInfo.Detect(agent: false);
    private readonly object gate = new();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly Dictionary<Guid, AdminJob> jobs = [];
    private readonly Dictionary<UpdateCacheKey, string> assetErrors = [];
    private CheckResult check = new(null, "idle", null, null);
    private DateTimeOffset nextCheck;
    private UpdateDownloadStatus ownDownload = new();
    private CancellationToken stoppingToken;
    private readonly SemaphoreSlim fileDownloads = new(4, 4);
    internal Func<string>? currentVersionProvider;
    private string Current => currentVersionProvider?.Invoke() ?? RelayLinkVersion.CurrentSemVer;
    private bool IsDevelopment => Current == RelayLinkVersion.DevelopmentVersion;
    private string? StorageError => settings.CacheDirectory is null ? settings.StorageError ?? "cache_unavailable" : null;
    public bool Enabled => settings.Enabled;

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!Enabled) return;
        if (StorageError is { } unavailable)
        {
            logger.LogWarning("Update storage unavailable ({Code}). Set update.cacheDirectory outside the Server installation.", unavailable);
        }
        stoppingToken = cancellationToken;
        while (!cancellationToken.IsCancellationRequested)
        {
            lock (gate)
            {
                nextCheck = DateTimeOffset.UtcNow.AddMinutes(1);
                check = check with { State = "checking" };
            }
            try
            {
                var selection = await github.CheckAsync(Current, cancellationToken);
                if (StorageError is null)
                {
                    cache.Initialize();
                    var releases = new[] { selection.Latest, selection.AgentTarget }.OfType<UpdateRelease>().DistinctBy(item => item.Version).ToArray();
                    cache.ObserveReleases(releases);
                    foreach (var release in releases)
                    {
                        foreach (var asset in release.Assets.Values)
                            await cache.VerifyExistingAsync(cache.Key(release.Version, asset), asset.Size, cancellationToken);
                    }
                }
                lock (gate)
                {
                    var latestError = StorageError ?? selection.LatestError;
                    check = new(selection, latestError is null ? "ready" : latestError == "rate_limited" ? "rate_limited" : "error", latestError, DateTimeOffset.UtcNow);
                    foreach (var key in assetErrors.Keys.Where(key => key.Version != selection.Latest?.Version).ToArray())
                        assetErrors.Remove(key);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception) when (IsUpdateException(exception))
            {
                var error = ErrorCodeFor(exception);
                lock (gate) check = check with { State = error == "rate_limited" ? "rate_limited" : "error", Error = error, CheckedAt = DateTimeOffset.UtcNow, SharedCheckFailed = true };
                logger.LogWarning("Update check ended with {Code}.", error);
            }
            foreach (var session in sessions.Snapshot()) Push(session);
            await wake.WaitAsync(TimeSpan.FromMinutes(settings.CheckIntervalMinutes), cancellationToken);
        }
    }

    internal bool RequestCheck()
    {
        lock (gate)
        {
            if (!Enabled || check.State == "checking" || DateTimeOffset.UtcNow < nextCheck || github.RateLimitReset is not null || wake.CurrentCount != 0)
                return false;
            nextCheck = DateTimeOffset.UtcNow.AddMinutes(1);
            wake.Release();
            return true;
        }
    }

    internal UpdateStatusMessage AgentStatus(Session session)
    {
        var result = GetCheck();
        var selection = result.Selection;
        var target = selection?.AgentTarget;
        var name = target is null || session.AgentPlatform is not { AssetAvailableForPlatform: true } agent ? null :
            UpdateAssets.ForPlatform(target.Version, true, agent.RuntimeId, agent.DeploymentMode, agent.InstallKind);
        var asset = name is null || StorageError is not null ? null : target!.Assets.GetValueOrDefault(name);
        if (asset?.Size > UpdateAssets.AgentSizeLimit) asset = null;
        var agentState = result.SharedCheckFailed ? result.State : selection?.AgentCheckState ?? result.State;
        if (agentState == "ready" && asset is null) agentState = "asset_unavailable";
        return new UpdateStatusMessage(settings.Repository, Current, settings.AgentTargetPolicy,
            StorageError ?? agentState,
            asset is null ? null : target?.Version, selection?.Latest?.Version, IsNewer(selection?.Latest?.Version),
            settings.AgentTargetPolicy == "latest" && target is not null && (IsDevelopment || IsNewer(target.Version)),
            asset?.Name, asset?.Size, asset?.Sha256, target?.Url, target?.PublishedAtUtc);
    }

    internal void Push(Session session)
    {
        if (session.UpdateCapability && session.IsReady)
            RunControlWork(session, () => SendAsync(session, FrameType.UpdateStatusPush, AgentStatus(session)));
    }

    internal void CheckForAgent(Session session, UpdateCheckRequestMessage request)
    {
        if (request.RequestId == Guid.Empty || !session.TryBeginUpdateCheck()) return;
        RunControlWork(session, async () =>
        {
            try
            {
                RequestCheck();
                await SendAsync(session, FrameType.UpdateCheckResponse, new UpdateCheckResponseMessage(request.RequestId, AgentStatus(session)));
            }
            finally { session.EndUpdateCheck(); }
        });
    }

    internal void DownloadForAgent(Session session, UpdateDownloadRequestMessage request)
    {
        if (request.RequestId == Guid.Empty) return;
        var pending = session.TryBeginUpdatePreparation(request.RequestId, out var duplicate);
        if (pending is null)
        {
            if (duplicate || !session.TryBeginUpdateBusyReply()) return;
            RunControlWork(session, async () =>
            {
                try
                {
                    await SendAsync(session, FrameType.UpdateDownloadRejected,
                        new UpdateDownloadRejectedMessage(request.RequestId, "download_in_progress", "Update preparation already in progress.", true));
                }
                finally { session.EndUpdateBusyReply(); }
            });
            return;
        }
        RunControlWork(session, async () =>
        {
            try
            {
                var status = AgentStatus(session);
                if (request.RequestId == Guid.Empty || status.RequiresServerUpgradeFirst ||
                    status.RecommendedVersion is null || status.AssetName is null ||
                    request.TargetVersion != status.RecommendedVersion || request.AssetName != status.AssetName ||
                    !string.Equals(request.ExpectedSha256, status.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    !AgentNeedsUpdate(session, status))
                    throw new UpdateFailure("invalid_update_target");
                var release = GetCheck().Selection?.AgentTarget;
                if (release?.Version != request.TargetVersion || !release.Assets.TryGetValue(request.AssetName, out var asset) ||
                    asset.Sha256 != status.Sha256)
                    throw new UpdateFailure("invalid_update_target");

                pending.Cancellation.Token.ThrowIfCancellationRequested();
                await SendPreparationAsync(session, pending, FrameType.UpdateDownloadPreparing, new UpdateDownloadPreparingMessage(request.RequestId));
                var key = cache.Key(release.Version, asset);
                using var preparation = CancellationTokenSource.CreateLinkedTokenSource(pending.Cancellation.Token);
                preparation.CancelAfter(TimeSpan.FromMinutes(5));
                var file = await PrepareVerifiedFileAsync(key, asset, preparation.Token);
                if (AgentStatus(session).Sha256 != asset.Sha256)
                {
                    file.Dispose();
                    throw new UpdateFailure("invalid_update_target");
                }
                var lease = downloads.TryGrant(session, request, asset, file, pending, preparation.Token);
                if (lease is null)
                {
                    file.Dispose();
                    throw new UpdateFailure("CapacityExceeded");
                }
                try { await SendPreparationAsync(session, pending, FrameType.UpdateDownloadGranted, lease.Grant); }
                catch { lease.Dispose(); throw; }
                await TryAuditAsync(new AuditEvent("update_agent_download_granted", "success")
                { ClientId = session.ClientId, SessionId = session.SessionId, TargetVersion = release.Version, AssetName = asset.Name }, session.LifetimeToken);
            }
            catch (Exception exception) when (IsUpdateException(exception) && !pending.IsCancelled && !pending.Cancellation.IsCancellationRequested)
            {
                var error = ErrorCodeFor(exception);
                await SendPreparationAsync(session, pending, FrameType.UpdateDownloadRejected,
                    new UpdateDownloadRejectedMessage(request.RequestId, error, error, error != "invalid_update_target"));
            }
            finally { await session.EndUpdatePreparationAsync(pending); }
        });
    }

    internal void CancelForAgent(Session session, UpdateDownloadCancelMessage cancel)
    {
        downloads.Cancel(session, cancel.RequestId);
    }

    internal void ForgetCorruptAsset(UpdateDownloadRegistry.Lease lease) =>
        cache.Forget(new(settings.Repository, lease.Grant.Version, lease.Grant.AssetName, lease.Grant.Sha256), lease.Generation);

    internal async Task<UpdateCacheStore.ReadLease> PrepareVerifiedFileAsync(UpdateCacheKey key, ReleaseAsset asset, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await EnsureCachedAsync(key, asset, cancellationToken);
            var file = await OpenVerifiedAsync(key, asset.Size, cancellationToken);
            if (file is not null) return file;
        }
        throw new UpdateFailure("cache_unavailable");
    }

    private void RunControlWork(Session session, Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try { await action(); }
            catch (Exception exception) when (IsUpdateException(exception) || exception is ProtocolException or InvalidOperationException)
            {
                if (!session.LifetimeToken.IsCancellationRequested)
                    logger.LogDebug("Update control work ended for {ClientId}: {Code}.", session.ClientId, ErrorCodeFor(exception));
            }
        });
    }

    private static ValueTask SendPreparationAsync<T>(Session session, Session.UpdatePreparation pending, FrameType type, T message) =>
        session.SendUpdatePreparationAsync(new Frame(type, JsonProtocolSerializer.Serialize(message)), pending.Cancellation.Token);

    private static async Task SendAsync<T>(Session session, FrameType type, T message) =>
        await session.SendPeerControlAsync(new Frame(type, JsonProtocolSerializer.Serialize(message)), session.LifetimeToken);

    internal async Task TryAuditAsync(AuditEvent entry, CancellationToken cancellationToken)
    {
        try { await audit.RecordAsync(entry, cancellationToken); }
        catch (AuditUnavailableException) { logger.LogWarning("Update audit unavailable for {EventType}.", entry.EventType); }
    }

    private Task EnsureCachedAsync(UpdateCacheKey key, ReleaseAsset asset, CancellationToken cancellationToken) =>
        cache.EnsureAsync(key, asset, cancellationToken, () => TryAuditAsync(new AuditEvent("update_asset_cached", "success")
        { TargetVersion = key.Version, AssetName = asset.Name }, CancellationToken.None));

    internal bool IsAvailable(Session? session) => session is { UpdateCapability: true, IsReady: true } &&
        AgentNeedsUpdate(session, AgentStatus(session));
    internal string? Recommended(Session? session) => session is { UpdateCapability: true, IsReady: true } ? AgentStatus(session).RecommendedVersion : null;

    private static bool AgentNeedsUpdate(Session session, UpdateStatusMessage status) =>
        !status.RequiresServerUpgradeFirst && RelayLinkSemVer.Parse(status.RecommendedVersion) is { } target &&
        RelayLinkSemVer.Parse(session.AgentVersion) is { } current && target.CompareTo(current) > 0;

    private bool IsNewer(string? version) => !IsDevelopment &&
        RelayLinkSemVer.Parse(Current) is { } current && RelayLinkSemVer.Parse(version)?.CompareTo(current) > 0;

    private CheckResult GetCheck() { lock (gate) return check; }

    internal ServerUpdateStatus Status()
    {
        CheckResult result;
        UpdateDownloadStatus download;
        lock (gate)
        {
            result = check;
            download = ownDownload;
        }
        var latest = result.Selection?.Latest;
        var name = latest is null ? null : UpdateAssets.ForPlatform(latest.Version, false, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind);
        var asset = name is null ? null : latest!.Assets.GetValueOrDefault(name);
        var canUpgrade = Enabled && IsNewer(latest?.Version) &&
            (platform.InstallKind == "docker" || settings.CacheDirectory is not null && platform.AssetAvailableForPlatform && asset is not null);
        var diagnostic = download.LastError;
        if (!IsNewer(download.Version)) download = new();
        if (download.JobId is not null && asset is not null && latest!.Version == download.Version && asset.Sha256 == download.Sha256)
        {
            var progress = cache.Status(cache.Key(latest.Version, asset), asset.Size);
            if (progress.State != "idle") download = progress with { JobId = download.JobId };
        }
        else if (download.State == "ready" && (asset is null || asset.Sha256 != download.Sha256 || download.Version != latest?.Version ||
            cache.ReadyPath(cache.Key(download.Version!, asset)) is null))
            download = new();
        if (download.State == "idle" && (!canUpgrade || download.Version != latest?.Version)) download = new();
        return new(Enabled, Current, IsDevelopment, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind,
            platform.AssetAvailableForPlatform, settings.Channel, settings.AgentTargetPolicy, latest?.Version, canUpgrade,
            latest?.Url, latest?.PublishedAtUtc, result.CheckedAt, Enabled ? result.State : "disabled", result.Error,
            github.RateLimitReset, download, asset is null ? null : name) { DownloadDiagnostic = diagnostic };
    }

    internal ServerUpdateStatus AdminStatus(string owner, UpdateBackupTargets backup)
    {
        var status = Status();
        var latest = GetCheck().Selection?.Latest;
        var assets = latest is null ? Array.Empty<UpdateDownloadStatus>() : UpdateAssets.ForVersion(latest.Version)
            .Select(name =>
            {
                var asset = latest.Assets.GetValueOrDefault(name);
                if (asset is null || StorageError is not null)
                    return new UpdateDownloadStatus("unavailable", Version: latest.Version, AssetName: name, LastError: StorageError);
                var key = cache.Key(latest.Version, asset);
                var result = cache.Status(key, asset.Size);
                lock (gate)
                {
                    var job = jobs.Values.FirstOrDefault(job => job.Owner == owner && job.Key == key && !job.Own);
                    return job is null ? result with { LastError = result.State == "idle" ? assetErrors.GetValueOrDefault(key) : null }
                        : result with { JobId = job.Id, State = result.State == "idle" ? "preparing" : result.State };
                }
            }).ToArray();
        var download = status.OwnDownload;
        lock (gate)
        {
            if (download.JobId is Guid id && (!jobs.TryGetValue(id, out var job) || job.Owner != owner))
                download = download with { JobId = null };
        }
        var path = download.State == "ready" && download.Version is not null && download.AssetName is not null && download.Sha256 is not null
            ? cache.ReadyPath(new UpdateCacheKey(settings.Repository, download.Version, download.AssetName, download.Sha256)) : null;
        var commands = platform.InstallKind == "docker" && status.UpdateAvailable && status.LatestVersion is { } dockerVersion
            ? UpdateCommands.Create(platform, false, backup, dockerVersion)
            : path is not null && download.Version is not null && download.Sha256 is not null
                ? UpdateCommands.Create(platform, false, backup, download.Version, path, download.Sha256)
                : [];
        return status with { OwnDownload = download, CacheDirectory = cache.DirectoryPath, LocalFilePath = path, Assets = assets, Commands = commands };
    }

    internal (Guid? JobId, bool Cached) StartDownload(string owner, string? version, string? assetName, bool own)
    {
        if (!Enabled) throw new UpdateFailure("update_disabled");
        if (settings.CacheDirectory is null) throw new UpdateFailure(settings.StorageError ?? "cache_unavailable");
        if (!UpdateAssets.IsCanonicalVersion(version) || assetName is null) throw new UpdateFailure("invalid_asset");
        var latest = GetCheck().Selection?.Latest;
        if (latest is null || latest.Version != version || !latest.Assets.TryGetValue(assetName, out var asset))
            throw new UpdateFailure("invalid_asset");
        if (own && (!IsNewer(version) || platform.InstallKind == "docker" || assetName != UpdateAssets.ForPlatform(version!, false, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind)))
            throw new UpdateFailure("invalid_update_target");

        var key = cache.Key(version!, asset);
        var cached = cache.Status(key, asset.Size);
        lock (gate)
        {
            if (cached.State == "ready")
            {
                if (own) ownDownload = cached;
                return (null, true);
            }
            var existing = jobs.Values.FirstOrDefault(job => job.Owner == owner && job.Key == key && job.Own == own);
            if (existing is not null) return (existing.Id, false);
            if (jobs.Count >= 24 || own && jobs.Values.Any(job => job.Own)) throw new UpdateFailure("CapacityExceeded");
            var job = new AdminJob(Guid.NewGuid(), owner, key, own, CancellationTokenSource.CreateLinkedTokenSource(stoppingToken));
            jobs.Add(job.Id, job);
            if (!own) assetErrors.Remove(key);
            if (own) ownDownload = new("preparing", job.Id, version, assetName, asset.Size, asset.Sha256);
            _ = Task.Run(() => RunAdminJobAsync(job, asset));
            return (job.Id, false);
        }
    }

    internal bool CancelDownload(string owner, Guid jobId)
    {
        lock (gate)
        {
            if (!jobs.TryGetValue(jobId, out var job) || job.Owner != owner) return false;
            job.Cancellation.Cancel();
            if (job.Own) ownDownload = new();
            return true;
        }
    }

    private async Task RunAdminJobAsync(AdminJob job, ReleaseAsset asset)
    {
        string? failure = null;
        try { await EnsureCachedAsync(job.Key, asset, job.Cancellation.Token); }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested) { }
        catch (Exception exception) when (IsUpdateException(exception)) { failure = ErrorCodeFor(exception); }
        finally
        {
            var completed = failure is null && !job.Cancellation.IsCancellationRequested ? cache.Status(job.Key, asset.Size) : new();
            lock (gate)
            {
                jobs.Remove(job.Id);
                if (!job.Own && failure is not null && assetErrors.Count < 24) assetErrors[job.Key] = failure;
                if (job.Own && ownDownload.JobId == job.Id)
                    ownDownload = job.Cancellation.IsCancellationRequested ? new() : failure is not null
                        ? ownDownload with { State = "idle", JobId = null, LastError = failure }
                        : completed;
                job.Cancellation.Dispose();
            }
        }
    }

    internal async Task<UpdateCacheStore.ReadLease?> OpenFileAsync(string version, string name, CancellationToken cancellationToken)
    {
        if (!Enabled || settings.CacheDirectory is null || !UpdateAssets.IsCanonicalVersion(version) || !UpdateAssets.ForVersion(version).Contains(name))
            return null;
        var selection = GetCheck().Selection;
        var release = selection?.Latest?.Version == version ? selection.Latest : selection?.AgentTarget?.Version == version ? selection.AgentTarget : null;
        if (release is null || !release.Assets.TryGetValue(name, out var asset)) return null;
        if (!fileDownloads.Wait(0)) throw new UpdateFileReadBusyException();
        UpdateCacheStore.ReadLease? file = null;
        try
        {
            file = await OpenVerifiedAsync(cache.Key(version, asset), asset.Size, cancellationToken);
            if (file is null) return null;
            return new UpdateCacheStore.ReadLease(file.Stream, () =>
            {
                try { file.Dispose(); }
                finally { fileDownloads.Release(); }
            }, file.Generation);
        }
        finally { if (file is null) fileDownloads.Release(); }
    }

    private readonly SemaphoreSlim archiveVerificationGate = new(2, 2);

    private async Task<UpdateCacheStore.ReadLease?> OpenVerifiedAsync(UpdateCacheKey key, long size, CancellationToken cancellationToken)
    {
        await archiveVerificationGate.WaitAsync(cancellationToken);
        try { return await VerifyOpenFileAsync(key, size, cancellationToken); }
        finally { archiveVerificationGate.Release(); }
    }

    private async Task<UpdateCacheStore.ReadLease?> VerifyOpenFileAsync(UpdateCacheKey key, long size, CancellationToken cancellationToken)
    {
        var file = cache.TryOpen(key);
        if (file is null) return null;
        var verified = false;
        try
        {
            if (file.Stream.Length != size) return null;
            var digest = await SHA256.HashDataAsync(file.Stream, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(key.Sha256))) return null;
            file.Stream.Position = 0;
            verified = true;
            return file;
        }
        catch (IOException) { return null; }
        finally
        {
            if (!verified)
            {
                file.Dispose();
                if (!cancellationToken.IsCancellationRequested) cache.Forget(key, file.Generation);
            }
        }
    }

    internal static bool IsUpdateException(Exception exception) => exception is UpdateFailure or IOException or UnauthorizedAccessException or
        OperationCanceledException or HttpRequestException or JsonException or SocketException or System.Security.SecurityException;

    internal static string ErrorCodeFor(Exception exception) => exception switch
    {
        UpdateFailure failure => failure.Code,
        JsonException => "invalid_release",
        HttpRequestException or SocketException or OperationCanceledException => "network_unavailable",
        _ => "cache_unavailable"
    };

    private sealed record AdminJob(Guid Id, string Owner, UpdateCacheKey Key, bool Own, CancellationTokenSource Cancellation);
    private sealed record CheckResult(ReleaseSelection? Selection, string State, string? Error, DateTimeOffset? CheckedAt, bool SharedCheckFailed = false);
}

internal sealed record ServerUpdateStatus(bool Enabled, string CurrentVersion, bool IsDevelopmentBuild, string RuntimeId,
    string DeploymentMode, string InstallKind, bool AssetAvailableForPlatform, string Channel, string AgentTargetPolicy,
    string? LatestVersion, bool UpdateAvailable, string? ReleaseUrl, DateTimeOffset? PublishedAtUtc, DateTimeOffset? LastCheckedAtUtc,
    string CheckState, string? CheckErrorCode, DateTimeOffset? RateLimitResetAtUtc, UpdateDownloadStatus OwnDownload, string? TargetAssetName)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DownloadDiagnostic { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CacheDirectory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LocalFilePath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<UpdateDownloadStatus>? Assets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<UpdateCommand>? Commands { get; init; }
}
