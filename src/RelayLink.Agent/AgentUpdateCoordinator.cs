using RelayLink.Protocol;
using RelayLink.Transport;

namespace RelayLink.Agent;

public sealed partial class AgentUpdateCoordinator(AgentProcessConfiguration configuration, AgentConfigurationPath path,
    ILogger<AgentUpdateCoordinator> logger, TimeSpan? downloadReadIdleTimeout = null) : IHostedService
{
    private readonly object gate = new();
    private readonly SemaphoreSlim fileDownloads = new(2, 2);
    private readonly Dictionary<string, AgentUpdateConnection> connections = new(StringComparer.Ordinal);
    private readonly AgentUpdateConfiguration settings = configuration.Update ?? new();
    private readonly RelayLinkPlatformInfo platform = RelayLinkPlatformInfo.Detect(agent: true);
    private readonly CancellationTokenSource lifetime = new();
    private AgentDownloadStatus download = new();
    private DownloadJob? job;
    private StoredAsset? ready;
    internal Func<string>? currentVersionProvider;
    internal string? installationDirectory;
    private string CurrentVersion => currentVersionProvider?.Invoke() ?? RelayLinkVersion.CurrentSemVer;
    private readonly (string? Directory, string? Error) storage = (configuration.Update ?? new()).ResolveStorage(path.Value);
    private string? runtimeStorageError;
    private readonly SemaphoreSlim storagePreparation = new(1, 1);
    private string? directoryPath => storage.Directory;
    private string? EffectiveStorageError => Volatile.Read(ref runtimeStorageError) ?? storage.Error;
    private string DirectoryPath => directoryPath ?? throw new AgentUpdateException(storage.Error ?? "update_directory_unavailable");
    public bool Enabled => settings.Enabled;
    internal AgentPlatformDescriptor Platform => platform.Descriptor;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled && directoryPath is null)
            logger.LogWarning("Update storage unavailable ({Code}). Set update.downloadDirectory to a dedicated directory outside the Agent installation.", storage.Error);
        if (Enabled && directoryPath is not null) PrepareStorage();
        return Task.CompletedTask;
    }

    private bool PrepareStorage()
    {
        try
        {
            UpdateFilePermissions.PrepareDirectory(DirectoryPath);
            UpdateFilePermissions.CleanParts(DirectoryPath);
            Volatile.Write(ref runtimeStorageError, null);
            return true;
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            Volatile.Write(ref runtimeStorageError, "update_directory_unavailable");
            logger.LogWarning("Agent update storage unavailable. Check the configured directory and its permissions.");
            return false;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        lifetime.Cancel();
        Task? active;
        lock (gate) active = job?.Task;
        if (active is not null) await active.WaitAsync(cancellationToken);
    }

    internal void Connect(AgentUpdateConnection connection)
    {
        lock (gate)
        {
            connections[connection.Configuration.ProfileId] = connection;
            FindExisting();
        }
    }

    internal void Disconnect(AgentUpdateConnection connection)
    {
        lock (gate)
        {
            if (ReferenceEquals(connections.GetValueOrDefault(connection.Configuration.ProfileId), connection))
                connections.Remove(connection.Configuration.ProfileId);
            FindExisting();
        }
    }

    internal void Receive(AgentUpdateConnection connection, Frame frame)
    {
        lock (gate)
        {
            if (!ReferenceEquals(connections.GetValueOrDefault(connection.Configuration.ProfileId), connection)) return;
            switch (frame.Type)
            {
                case FrameType.UpdateStatusPush:
                    connection.Status = Validate(JsonProtocolSerializer.Deserialize<UpdateStatusMessage>(frame.Payload.Span), connection);
                    FindExisting();
                    break;
                case FrameType.UpdateCheckResponse:
                    var response = JsonProtocolSerializer.Deserialize<UpdateCheckResponseMessage>(frame.Payload.Span);
                    if (response.RequestId == connection.CheckId)
                    {
                        connection.Status = Validate(response.Status, connection);
                        FindExisting();
                    }
                    break;
                case FrameType.UpdateDownloadGranted:
                    var grant = JsonProtocolSerializer.Deserialize<UpdateDownloadGrantedMessage>(frame.Payload.Span);
                    if (job is { } granted && granted.Connection == connection && grant.RequestId == granted.Id)
                        granted.Grant.TrySetResult(grant);
                    break;
                case FrameType.UpdateDownloadRejected:
                    var rejection = JsonProtocolSerializer.Deserialize<UpdateDownloadRejectedMessage>(frame.Payload.Span);
                    if (job is { } rejected && rejected.Connection == connection && rejection.RequestId == rejected.Id)
                        rejected.Grant.TrySetException(new AgentUpdateException(SafeCode(rejection.ErrorCode, "download_rejected")));
                    break;
            }
        }
    }

    private UpdateStatusMessage Validate(UpdateStatusMessage status, AgentUpdateConnection connection)
    {
        if (status is null || !UpdateAssets.IsRepository(status.Repository) ||
            status.ServerVersion != connection.ServerVersion || !UpdateAssets.IsCanonicalVersion(status.ServerVersion) ||
            status.AgentTargetPolicy is not ("matchServer" or "latest"))
            return new("", connection.ServerVersion ?? "", "matchServer", "invalid_update_source");
        if (!connection.Configuration.UseTls && !string.Equals(status.Repository, settings.TrustedRepository, StringComparison.OrdinalIgnoreCase))
            return new(settings.TrustedRepository, status.ServerVersion, status.AgentTargetPolicy, "untrusted_update_repository");
        var repository = connection.Configuration.UseTls ? status.Repository : settings.TrustedRepository;
        var version = status.RecommendedVersion;
        var asset = status.AssetName;
        var matched = UpdateAssets.IsCanonicalVersion(version) && version != RelayLinkVersion.DevelopmentVersion && platform.AssetAvailableForPlatform &&
            asset is not null && asset == UpdateAssets.ForPlatform(version!, true, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind) &&
            UpdateAssets.IsSha256(status.Sha256) && status.FileSize is > 0 and <= UpdateAssets.AgentSizeLimit &&
            (status.AgentTargetPolicy != "matchServer" || version == status.ServerVersion);
        return status with
        {
            Repository = repository,
            AgentCheckState = SafeCode(status.AgentCheckState, "invalid_update_source"),
            RecommendedVersion = matched ? version : null,
            LatestGitHubVersion = RelayLinkSemVer.Parse(status.LatestGitHubVersion)?.Version,
            ReleaseUrl = matched ? $"https://github.com/{repository}/releases/tag/v{version}" : null,
            AssetName = matched ? asset : null,
            Sha256 = matched ? status.Sha256!.ToLowerInvariant() : null,
            FileSize = matched ? status.FileSize : null,
            RequiresServerUpgradeFirst = status.RequiresServerUpgradeFirst ||
                status.AgentTargetPolicy == "latest" && version is not null &&
                (status.ServerVersion == RelayLinkVersion.DevelopmentVersion ||
                    RelayLinkSemVer.Parse(version)?.CompareTo(RelayLinkSemVer.Parse(status.ServerVersion)) > 0)
        };
    }

    private static string SafeCode(string? code, string fallback) => code is { Length: > 0 and <= 64 } &&
        code.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') ? code : fallback;

    internal AgentUpdateView Snapshot(bool includeLocalDetails = true)
    {
        AgentUpdateView snapshot;
        StoredAsset? target;
        lock (gate)
        {
            var selection = SelectSource();
            var source = selection.Selected;
            target = EligibleTarget(selection);
            var view = IsNewer(download.Version) ? download : new AgentDownloadStatus();
            if (view.State == "ready" && ready != target ||
                view.State == "idle" && (target is null || view.Version != target.Version || view.ProfileId != target.ProfileId))
                view = new();
            var version = CurrentVersion;
            snapshot = new(Enabled, version, version == RelayLinkVersion.DevelopmentVersion, platform, source?.Status?.AssetName,
                Enabled && target is not null, selection.Lagging.Length != 0, selection.Lagging,
                source is not null && !source.Configuration.UseTls && !connections.Values.Any(connection => connection.Configuration.UseTls),
                source?.View(), connections.Values.OrderBy(connection => connection.Configuration.ProfileId, StringComparer.Ordinal)
                    .Select(connection => connection.View()).ToArray(),
                includeLocalDetails ? view : view with { LocalFilePath = null }, [],
                Enabled ? EffectiveStorageError : null, download.LastError);
        }
        if (!includeLocalDetails || snapshot.Download is not { State: "ready", LocalFilePath: { } file } || target is null) return snapshot;
        return snapshot with { Commands = UpdateCommands.Create(platform, true,
            new UpdateBackupTargets(Path.GetFullPath(path.Value), AgentStateDirectory: Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path.Value))!, "state"),
                CacheDirectory: DirectoryPath, LogDirectory: Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path.Value))!, "logs")), target.Version, file, target.Sha256, target.UseTls ? null : settings.TrustedRepository, installationDirectory) };
    }

    internal async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        var recovered = false;
        if (Enabled && directoryPath is not null && Volatile.Read(ref runtimeStorageError) is not null)
        {
            await storagePreparation.WaitAsync(cancellationToken);
            try
            {
                if (Volatile.Read(ref runtimeStorageError) is not null)
                {
                    recovered = PrepareStorage();
                    if (recovered) lock (gate) FindExisting();
                }
            }
            finally { storagePreparation.Release(); }
        }
        (AgentUpdateConnection Connection, Guid Id)[] active;
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            active = connections.Values.Where(connection => connection.Supported && connection.NextCheck <= now)
                .Select(connection =>
                {
                    var id = Guid.NewGuid();
                    connection.CheckId = id;
                    connection.NextCheck = now.AddSeconds(5);
                    return (connection, id);
                }).ToArray();
        }
        await Task.WhenAll(active.Select(async item =>
        {
            try { await SendAsync(item.Connection, FrameType.UpdateCheckRequest, new UpdateCheckRequestMessage(item.Id), cancellationToken); }
            catch (Exception exception) when (exception is IOException or OperationCanceledException) { }
        }));
        return recovered || active.Length != 0;
    }

    private SourceSelection SelectSource()
    {
        var ordered = connections.Values.Where(connection => connection.Supported)
            .OrderByDescending(connection => connection.Configuration.UseTls)
            .ThenByDescending(connection => connection.Status is { RequiresServerUpgradeFirst: false })
            .ThenByDescending(connection => RelayLinkSemVer.Parse(connection.Status?.RecommendedVersion))
            .ThenBy(connection => connection.Configuration.ProfileId, StringComparer.Ordinal).ToArray();
        var selected = ordered.FirstOrDefault();
        var candidate = RelayLinkSemVer.Parse(selected?.Status?.RecommendedVersion);
        if (selected is null || candidate is null || !IsNewer(candidate.Version)) return new(selected, [], false);

        var lagging = connections.Values.Where(other => other != selected && other.Configuration.UseTls &&
            (other.ServiceState == "server_unsupported" ||
            RelayLinkSemVer.Parse(other.ServerVersion) is not { } otherVersion || otherVersion.CompareTo(candidate) < 0)).ToArray();
        var ids = lagging.Select(other => other.Configuration.ProfileId).Order(StringComparer.Ordinal).ToArray();
        if (lagging.Length == 0) return new(selected, ids, false);
        if (lagging.Any(other => other.ServiceState == "server_unsupported" || RelayLinkSemVer.Parse(other.ServerVersion) is null)) return new(selected, ids, true);
        var ceiling = lagging.Select(other => RelayLinkSemVer.Parse(other.ServerVersion)).Min();
        var safe = ordered.FirstOrDefault(source => source.Configuration.UseTls && source.Status is { RequiresServerUpgradeFirst: false } status &&
            RelayLinkSemVer.Parse(status.RecommendedVersion) is { } version && version.CompareTo(ceiling) <= 0 && IsNewer(version.Version));
        return new(safe ?? selected, ids, safe is null);
    }

    private StoredAsset? EligibleTarget(SourceSelection selection)
    {
        if (directoryPath is null || EffectiveStorageError is not null || selection.Blocked || selection.Selected is not { } source ||
            source.Status is not { RequiresServerUpgradeFirst: false, RecommendedVersion: { } version, AssetName: { } asset, Sha256: { } sha, FileSize: { } size } ||
            !IsNewer(version)) return null;
        return new(source.Configuration.ProfileId, source.Configuration.UseTls, source.Status.Repository, version, asset, sha, size);
    }

    private bool IsNewer(string? version) => RelayLinkSemVer.Parse(CurrentVersion) is { } current &&
        RelayLinkSemVer.Parse(version)?.CompareTo(current) > 0;

    private static ValueTask SendAsync<T>(AgentUpdateConnection connection, FrameType type, T message, CancellationToken cancellationToken) =>
        connection.Writer.WriteControlAsync(new Frame(type, JsonProtocolSerializer.Serialize(message)), cancellationToken, connection.Lifetime);

    private sealed record SourceSelection(AgentUpdateConnection? Selected, string[] Lagging, bool Blocked);
    private sealed record StoredAsset(string ProfileId, bool UseTls, string Repository, string Version, string AssetName, string Sha256, long Size);

}

internal sealed record AgentUpdateConnection(AgentConfiguration Configuration, Guid SessionId, FrameWriter Writer, CancellationToken Lifetime,
    string? ServerVersion, string ServiceState)
{
    public bool Supported => ServiceState == "enabled";
    public UpdateStatusMessage? Status { get; set; }
    public Guid? CheckId { get; set; }
    public DateTimeOffset NextCheck { get; set; }

    public AgentUpdateSourceView View() => new(Configuration.ProfileId, Configuration.UseTls, ServerVersion,
        Status?.AgentTargetPolicy, Status?.AgentCheckState ?? (Supported ? "idle" : ServiceState),
        Status?.RecommendedVersion, Status?.LatestGitHubVersion, Status?.ServerUpdatePending ?? false,
        Status?.RequiresServerUpgradeFirst ?? false, Status?.ReleaseUrl, Status?.Sha256, Status?.FileSize);
}

internal sealed record AgentUpdateSourceView(string ProfileId, bool UseTls, string? ServerVersion, string? AgentTargetPolicy,
    string AgentCheckState, string? RecommendedVersion, string? LatestGitHubVersion, bool ServerUpdatePending,
    bool RequiresServerUpgradeFirst, string? ReleaseUrl, string? Sha256, long? FileSize);

internal sealed record AgentDownloadStatus(string State = "idle", Guid? JobId = null, string? ProfileId = null, string? Version = null,
    string? AssetName = null, string? Sha256 = null, long BytesDownloaded = 0, long? TotalBytes = null, string? LocalFilePath = null, string? LastError = null);

internal sealed record AgentUpdateView(bool Enabled, string CurrentVersion, bool IsDevelopmentBuild, RelayLinkPlatformInfo Platform,
    string? TargetAssetName, bool UpdateAvailable, bool CrossServerCompatibilityWarning, string[] LaggingProfileIds, bool InsecureSourceOnly,
    AgentUpdateSourceView? SelectedSource, AgentUpdateSourceView[] Sources, AgentDownloadStatus Download, IReadOnlyList<UpdateCommand> Commands, string? StorageError = null, string? DownloadDiagnostic = null);

internal sealed class AgentUpdateException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
