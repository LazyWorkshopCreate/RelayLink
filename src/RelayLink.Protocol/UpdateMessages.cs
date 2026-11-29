namespace RelayLink.Protocol;

public sealed record AgentPlatformDescriptor(string RuntimeId, string DeploymentMode, string InstallKind, bool AssetAvailableForPlatform);

public sealed record UpdateStatusMessage(
    string Repository, string ServerVersion, string AgentTargetPolicy, string AgentCheckState,
    string? RecommendedVersion = null, string? LatestGitHubVersion = null, bool ServerUpdatePending = false,
    bool RequiresServerUpgradeFirst = false, string? AssetName = null, long? FileSize = null,
    string? Sha256 = null, string? ReleaseUrl = null, DateTimeOffset? PublishedAtUtc = null);

public sealed record UpdateCheckRequestMessage(Guid RequestId);
public sealed record UpdateCheckResponseMessage(Guid RequestId, UpdateStatusMessage Status);
public sealed record UpdateDownloadRequestMessage(Guid RequestId, string TargetVersion, string AssetName, string? ExpectedSha256);
public sealed record UpdateDownloadPreparingMessage(Guid RequestId);
public sealed record UpdateDownloadCancelMessage(Guid RequestId);
public sealed record UpdateDownloadGrantedMessage(Guid RequestId, string DownloadToken, string Version, string AssetName, long FileSize,
    string Sha256, DateTimeOffset ExpiresAtUtc);
public sealed record UpdateDownloadRejectedMessage(Guid RequestId, string ErrorCode, string Message, bool Retryable);
public sealed record BindUpdateDownloadMessage(Guid SessionId, Guid RequestId, string DownloadToken);
public sealed record UpdateDownloadAcceptedMessage(Guid RequestId, long FileSize);
