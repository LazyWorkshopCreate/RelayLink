using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace RelayLink.Protocol;

public sealed record RelayLinkPlatformInfo(string RuntimeId, string DeploymentMode, string InstallKind, string? ServiceName,
    bool AssetAvailableForPlatform)
{
    public string? ServiceUser { get; init; }
    public AgentPlatformDescriptor Descriptor => new(RuntimeId, DeploymentMode, InstallKind, AssetAvailableForPlatform);

    public static RelayLinkPlatformInfo Detect(bool agent)
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : "unknown";
        var rid = os + "-" + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        var mode = agent && OperatingSystem.IsWindows() && !File.Exists(Path.Combine(AppContext.BaseDirectory, "coreclr.dll"))
            ? "framework-dependent" : "self-contained";
        var kind = "standalone";
        string? serviceName = null;
        string? serviceUser = null;
        var path = Environment.ProcessPath;
        if (path is not null)
        {
            try
            {
                if (!agent && OperatingSystem.IsLinux() && IsDocker())
                    kind = mode = "docker";
                else if (OperatingSystem.IsWindows() && FindWindowsService(path) is { } windowsService)
                {
                    serviceName = windowsService;
                    kind = !agent ? "windows-service" : WindowsAgentInstallKind(windowsService,
                        string.Equals(windowsService, "RelayLinkAgent", StringComparison.OrdinalIgnoreCase) && IsWindowsInstaller());
                }
                else if (OperatingSystem.IsLinux() && FindSystemdService(path) is { } unit)
                {
                    (serviceName, serviceUser) = unit;
                    kind = "linux-systemd";
                }
                else if (agent && OperatingSystem.IsMacOS() && IsLaunchDaemon(path))
                {
                    serviceName = "com.relaylink.agent";
                    kind = "macos-launchd";
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                System.Security.SecurityException or InvalidOperationException or XmlException or System.ComponentModel.Win32Exception)
            {
                // Execution continues in standalone mode unless service identity was proven.
            }
        }
        return new RelayLinkPlatformInfo(rid, mode, kind, serviceName, UpdateAssets.ForPlatform("0.0.0", agent, rid, mode, kind) is not null)
        { ServiceUser = serviceUser };
    }

    private static bool IsDocker() => Environment.GetEnvironmentVariable("RELAYLINK_DEPLOYMENT_MODE") == "docker" ||
        File.Exists("/.dockerenv") || HasDockerCgroup(() => File.ReadLines("/proc/1/cgroup"));

    internal static bool HasDockerCgroup(Func<IEnumerable<string>> read)
    {
        try
        {
            return read().Any(line => line.Contains("/docker/", StringComparison.Ordinal) || line.Contains("/docker-", StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string WindowsAgentInstallKind(string service, bool innoInstalled) =>
        string.Equals(service, "RelayLinkAgent", StringComparison.OrdinalIgnoreCase) && innoInstalled ? "windows-installer" : "windows-archive";

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? FindWindowsService(string executable)
    {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (services is null) return null;
        var manager = OpenSCManager(null, null, 1);
        if (manager == IntPtr.Zero) return null;
        try
        {
            foreach (var name in services.GetSubKeyNames())
            {
                using var service = services.OpenSubKey(name);
                if (service?.GetValue("ImagePath") is not string command ||
                    !StartsWithExecutable(command, executable, StringComparison.OrdinalIgnoreCase)) continue;
                var handle = OpenService(manager, name, 4);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    if (QueryServiceStatusEx(handle, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _) &&
                        status.ProcessId == Environment.ProcessId) return name;
                }
                finally { CloseServiceHandle(handle); }
            }
            return null;
        }
        finally { CloseServiceHandle(manager); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsWindowsInstaller()
    {
        if (Directory.EnumerateFiles(AppContext.BaseDirectory, "unins*.exe").Any()) return true;
        using var uninstall = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{F34F4AB2-43B3-4E22-9A04-58CC1F15E78B}_is1");
        return uninstall?.GetValue("InstallLocation") is string location &&
            string.Equals(Path.TrimEndingDirectorySeparator(location), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                StringComparison.OrdinalIgnoreCase);
    }

    internal static bool StartsWithExecutable(string command, string executable, StringComparison comparison)
    {
        command = command.TrimStart();
        return Matches(executable) || Matches("\"" + executable + "\"");

        bool Matches(string prefix) => command.StartsWith(prefix, comparison) &&
            (command.Length == prefix.Length || char.IsWhiteSpace(command[prefix.Length]));
    }

    private static (string Unit, string? User)? FindSystemdService(string executable)
    {
        var unit = File.ReadLines("/proc/self/cgroup").Select(line => line.Split('/').Last())
            .FirstOrDefault(part => part.EndsWith(".service", StringComparison.Ordinal) && part.Length < 256 &&
                part.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '@'));
        if (unit is null || !Directory.Exists("/run/systemd/system")) return null;
        var start = new ProcessStartInfo("/usr/bin/systemctl")
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            ArgumentList = { "show", "--property=MainPID,ExecStart,User", "--", unit }
        };
        using var process = Process.Start(start);
        if (process is null) return null;
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(1500))
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            return null;
        }
        return process.ExitCode == 0 && output.Wait(500) ? ParseSystemdIdentity(unit, output.Result, executable, Environment.ProcessId, Environment.UserName) : null;
    }

    internal static (string Unit, string? User)? ParseSystemdIdentity(string unit, string output, string executable, int pid, string processUser)
    {
        var lines = output.Split('\n');
        if (!lines.Contains($"MainPID={pid}") ||
            !lines.Any(line => line.StartsWith("ExecStart=", StringComparison.Ordinal) && line.Contains("path=" + executable + " ;", StringComparison.Ordinal)))
            return null;
        var user = lines.FirstOrDefault(line => line.StartsWith("User=", StringComparison.Ordinal))?[5..];
        return (unit, IsServiceUser(user) ? user : IsServiceUser(processUser) ? processUser : null);
    }

    internal static bool IsServiceUser(string? user) => user is { Length: > 0 and <= 64 } &&
        (char.IsAsciiLetter(user[0]) || user[0] == '_') &&
        user.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    internal static bool IsLaunchdIdentity(string? job) => job == "com.relaylink.agent";

    private static bool IsLaunchDaemon(string executable)
    {
        var job = Environment.GetEnvironmentVariable("XPC_SERVICE_NAME");
        if (!IsLaunchdIdentity(job)) return false;
        const string directory = "/Library/RelayLink/Agent";
        if (executable != directory + "/RelayLink.Agent") return false;
        using var xml = XmlReader.Create("/Library/LaunchDaemons/com.relaylink.agent.plist",
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 });
        var entries = XDocument.Load(xml).Root?.Element("dict")?.Elements().ToArray() ?? [];
        var arguments = Array.FindIndex(entries, item => item.Name == "key" && item.Value == "ProgramArguments");
        return arguments >= 0 && arguments + 1 < entries.Length &&
            entries[arguments + 1].Elements("string").FirstOrDefault()?.Value is directory + "/start-relaylink-agent.sh" or directory + "/RelayLink.Agent";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int Type, State, Controls, Win32Exit, ServiceExit, Checkpoint, WaitHint, ProcessId, Flags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, int access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenService(IntPtr manager, string serviceName, int access);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
