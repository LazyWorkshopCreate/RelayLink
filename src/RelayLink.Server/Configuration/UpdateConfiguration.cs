using RelayLink.Protocol;

namespace RelayLink.Server.Configuration;

public sealed record UpdateConfiguration
{
    public bool Enabled { get; init; } = true;
    public string Repository { get; init; } = UpdateAssets.DefaultRepository;
    public string Channel { get; init; } = "auto";
    public string AgentTargetPolicy { get; init; } = "matchServer";
    public int CheckIntervalMinutes { get; init; } = 360;
    public string? CacheDirectory { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? StorageError { get; init; }
    public int MaxCacheSizeMiB { get; init; } = 1024;
    public int MaxRetainedReleases { get; init; } = 2;
    public int MaxConcurrentAgentDownloads { get; init; } = 4;
    public int MaxDownloadBytesPerSecond { get; init; } = 10 * 1024 * 1024;
    public int MaxAssetSizeMiB { get; init; } = 256;

    public UpdateConfiguration Resolve(string dataDirectory, bool checkOnly = false)
    {
        if (!UpdateAssets.IsRepository(Repository) ||
            Channel is not ("auto" or "stable" or "prerelease") || AgentTargetPolicy is not ("matchServer" or "latest") ||
            CheckIntervalMinutes is < 15 or > 10080 || MaxCacheSizeMiB is < 128 or > 10240 ||
            MaxRetainedReleases is < 1 or > 10 || MaxConcurrentAgentDownloads is < 1 or > 32 ||
            (MaxDownloadBytesPerSecond != 0 && MaxDownloadBytesPerSecond is < 131072 or > 268435456) ||
            MaxAssetSizeMiB is < 16 or > 1024)
            throw new ConfigurationException("Invalid server update configuration.");

        if (!Enabled && CacheDirectory is null) return this;
        try
        {
            return this with
            {
                CacheDirectory = UpdateFilePermissions.ValidateDirectory(CacheDirectory ?? Path.Combine(dataDirectory, "updates"),
                    allowAdminCheckForServiceOwnedDirectory: checkOnly)
            };
        }
        catch (UpdateDirectoryInsideInstallException) when (CacheDirectory is null)
        {
            return this with { StorageError = "update_directory_inside_install" };
        }
        catch (Exception exception) when (CacheDirectory is null && exception is (ArgumentException or IOException or UnauthorizedAccessException))
        {
            return this with { StorageError = "update_directory_unavailable" };
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigurationException("Invalid server update cache directory.", exception);
        }
    }

}
