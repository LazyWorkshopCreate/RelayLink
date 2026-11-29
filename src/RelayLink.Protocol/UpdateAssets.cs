using System.Text.RegularExpressions;

namespace RelayLink.Protocol;

public static partial class UpdateAssets
{
    public const string DefaultRepository = "LazyWorkshopCreate/RelayLink";
    public const long AgentSizeLimit = 256L * 1024 * 1024;
    public const string InsecureConfirmation = "CONNECT_WITHOUT_TLS";

    public static IReadOnlyList<string> ForVersion(string version) => [
        $"RelayLink-Server-linux-x64-{version}.tar.gz", $"RelayLink-Server-win-x64-{version}.zip",
        $"RelayLink-Agent-linux-x64-{version}.tar.gz", $"RelayLink-Agent-osx-x64-{version}.tar.gz",
        $"RelayLink-Agent-osx-arm64-{version}.tar.gz",
        $"RelayLink-Agent-win-x64-self-contained-{version}.zip", $"RelayLink-Agent-win-x64-self-contained-{version}.exe",
        $"RelayLink-Agent-win-x64-framework-dependent-{version}.zip", $"RelayLink-Agent-win-x64-framework-dependent-{version}.exe"
    ];

    public static string? ForPlatform(string version, bool agent, string runtimeId, string deploymentMode, string installKind) =>
        (agent, runtimeId, deploymentMode, installKind) switch
        {
            (false, "linux-x64", "docker" or "self-contained", "docker" or "linux-systemd" or "standalone") => $"RelayLink-Server-linux-x64-{version}.tar.gz",
            (false, "win-x64", "self-contained", "windows-service" or "standalone") => $"RelayLink-Server-win-x64-{version}.zip",
            (true, "linux-x64", "self-contained", "linux-systemd" or "standalone") or
            (true, "osx-x64" or "osx-arm64", "self-contained", "macos-launchd" or "standalone") =>
                $"RelayLink-Agent-{runtimeId}-{version}.tar.gz",
            (true, "win-x64", "self-contained" or "framework-dependent", "windows-installer") =>
                $"RelayLink-Agent-win-x64-{deploymentMode}-{version}.exe",
            (true, "win-x64", "self-contained" or "framework-dependent", "windows-archive" or "standalone") =>
                $"RelayLink-Agent-win-x64-{deploymentMode}-{version}.zip",
            _ => null
        };

    public static bool IsCanonicalVersion(string? value) => value is not null &&
        RelayLinkSemVer.Parse(value)?.Version == value;
    public static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    public static bool IsRepository(string? value) => value is not null && RepositoryPattern().IsMatch(value);

    [GeneratedRegex(@"\A(?!\.{1,2}/)[A-Za-z0-9_.-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();
}
