using RelayLink.Protocol;

namespace RelayLink.Agent;

public sealed record AgentUpdateConfiguration
{
    public bool Enabled { get; init; } = true;
    public string? DownloadDirectory { get; init; }
    public string TrustedRepository { get; init; } = UpdateAssets.DefaultRepository;
    public int MaxRetainedReleases { get; init; } = 2;

    internal string? ResolveDirectory(string configurationPath, bool checkOnly = false) => ResolveStorage(configurationPath, checkOnly).Directory;

    internal (string? Directory, string? Error) ResolveStorage(string configurationPath, bool checkOnly = false)
    {
        if (!Enabled && DownloadDirectory is null) return (null, null);
        try
        {
            var config = UpdateFilePermissions.ResolveMacSystemAlias(Path.GetFullPath(configurationPath));
            var directory = Path.GetDirectoryName(config)!;
            var result = UpdateFilePermissions.ValidateDirectory(DownloadDirectory ?? Path.Combine(directory, "updates"),
                allowAdminCheckForServiceOwnedDirectory: checkOnly);
            var state = Path.Combine(directory, "state");
            if (UpdateFilePermissions.Contains(result, config) || UpdateFilePermissions.Contains(state, result) ||
                UpdateFilePermissions.Contains(result, state))
                throw new ArgumentException("Update directory must be separate from configuration and profile state.");
            return (result, null);
        }
        catch (UpdateDirectoryInsideInstallException) when (DownloadDirectory is null) { return (null, "update_directory_inside_install"); }
        catch (Exception exception) when (DownloadDirectory is null && exception is (IOException or ArgumentException or UnauthorizedAccessException))
        {
            return (null, "update_directory_unavailable");
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            throw new AgentConfigurationException("Invalid Agent update download directory.");
        }
    }
}
