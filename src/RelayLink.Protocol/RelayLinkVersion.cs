using System.Reflection;

namespace RelayLink.Protocol;

public static class RelayLinkVersion
{
    public const string DevelopmentVersion = "0.0.0-dev";

    public static string? InformationalVersion { get; } =
        (Assembly.GetEntryAssembly() ?? typeof(RelayLinkVersion).Assembly)
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    public static string CurrentSemVer { get; } = Normalize(InformationalVersion);
    public static bool IsDevelopmentBuild => CurrentSemVer == DevelopmentVersion;

    public static string Normalize(string? version) => string.IsNullOrWhiteSpace(version)
        ? DevelopmentVersion : RelayLinkSemVer.Parse(version)?.Version ?? version;
}
