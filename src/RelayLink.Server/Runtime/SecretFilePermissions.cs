using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using RelayLink.Server.Configuration;

namespace RelayLink.Server.Runtime;

internal static class SecretFilePermissions
{
    private static readonly UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly UnixFileMode LooseBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
        | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    public static async Task WriteTextAsync(string path, string contents, bool overwrite, CancellationToken cancellationToken)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = CreatePrivate(temporary))
            {
                var bytes = new UTF8Encoding(false).GetBytes(contents);
                await stream.WriteAsync(bytes, cancellationToken);
            }

            File.Move(temporary, path, overwrite);
            RestrictFile(path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    // Creates a missing database as a private file before SQLite opens it.
    // A directory RelayLink itself creates is private from the start, so later WAL/SHM
    // files inherit that ACL. An existing shared, temporary, or other-writable directory
    // is refused and is not chmod'd. Symbolic links are resolved first.
    public static void PrepareDatabase(string path)
    {
        var file = ResolveDatabaseFile(path);
        var parent = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(parent)) EnsureDatabaseDirectory(parent, path);
        if (!File.Exists(file))
        {
            try
            {
                using var created = CreatePrivate(file);
            }
            catch (IOException) when (File.Exists(file) && !IsLink(file))
            {
            }
        }

        ProtectFile(file, path);
    }

    public static void RestrictDatabase(string path)
    {
        ProtectIfExists(path);
        ProtectIfExists(path + "-wal");
        ProtectIfExists(path + "-shm");
    }

    public static IEnumerable<string> SensitivePaths(string serverConfigurationPath, LoadedConfiguration loaded)
    {
        yield return serverConfigurationPath;
        if (!string.IsNullOrWhiteSpace(loaded.Server.Tunnel.PrivateKeyPemPath))
            yield return loaded.Server.Tunnel.PrivateKeyPemPath;
        yield return loaded.Server.ClientsDirectory;
        if (Directory.Exists(loaded.Server.ClientsDirectory))
        {
            foreach (var client in Directory.EnumerateFiles(loaded.Server.ClientsDirectory, "*.json"))
                yield return client;
        }

        if (loaded.Server.Audit?.FilePath is { Length: > 0 } audit)
        {
            yield return audit;
            yield return audit + "-wal";
            yield return audit + "-shm";
            yield return Path.GetDirectoryName(audit)!;
        }

        if (loaded.Server.History?.FilePath is { Length: > 0 } history)
        {
            var database = TrafficHistoryService.DatabasePath(history);
            yield return database;
            yield return database + "-wal";
            yield return database + "-shm";
            yield return Path.GetDirectoryName(database)!;
        }

        if (loaded.Server.Automation is { Enabled: true } automation)
        {
            if (!string.IsNullOrWhiteSpace(automation.ResolvedPrivateKeyPath))
                yield return automation.ResolvedPrivateKeyPath;
            var automationDb = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(serverConfigurationPath))!, "automation", "state.db");
            yield return automationDb;
            yield return automationDb + "-wal";
            yield return automationDb + "-shm";
            yield return Path.GetDirectoryName(automationDb)!;
        }
    }

    public static IReadOnlyList<string> FindLoose(IEnumerable<string> paths, bool checkOnly = false)
    {
        var loose = new List<string>();
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            if (IsLoose(path, checkOnly)) loose.Add(path);
        }

        return loose;
    }

    public static string LooseWarning(string path) =>
        $"SECURITY: {path} is readable by users other than the service account. Client secrets, access secrets, and audit data must be mode 0600, and their directories mode 0700.";

    private static void ProtectIfExists(string path)
    {
        if (!File.Exists(path) && !IsLink(path)) return;
        try { ProtectFile(ResolveDatabaseFile(path), path); }
        catch (FileNotFoundException) when (!File.Exists(path) && !IsLink(path))
        {
            // SQLite can remove WAL/SHM between the existence check and ACL update.
        }
    }

    private static void ProtectFile(string file, string requested)
    {
        if (IsLink(file))
            throw Refusal(requested, file, "the path is a symbolic link");
        if (Directory.Exists(file))
            throw Refusal(requested, file, "the path is a directory");
        RestrictFile(file);
    }

    internal static string ResolveDatabaseFile(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (directory is null)
            throw Refusal(path, full, "the path is the filesystem root");
        var name = Path.GetFileName(full);
        if (name.Length == 0)
            throw Refusal(path, full, "the path has no file name");

        var parent = ResolveDirectory(directory, path);
        var file = Path.Combine(parent, name);
        if (IsLink(file))
            throw Refusal(path, file, "the database path is a symbolic link");
        if (IsFilesystemRoot(parent))
            throw Refusal(path, file, "the database resolves under the filesystem root");
        if (Directory.Exists(file))
            throw Refusal(path, file, "the database path is a directory");
        return file;
    }

    private static string ResolveDirectory(string full, string requested)
    {
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0) continue;
            var next = Path.Combine(current, segment);
            if (IsLink(next)) next = FollowDirectoryLink(next, requested);
            if (File.Exists(next) && !Directory.Exists(next))
                throw Refusal(requested, next, "a parent path is a file");
            current = next;
        }
        return current;
    }

    private static string FollowDirectoryLink(string link, string requested)
    {
        var directory = new DirectoryInfo(link);
        var resolved = directory.ResolveLinkTarget(returnFinalTarget: true)
            ?? throw Refusal(requested, link, "a parent symbolic link cannot be resolved");
        if (!resolved.Exists || (resolved.Attributes & FileAttributes.Directory) == 0)
            throw Refusal(requested, link, "a parent symbolic link does not resolve to a directory");
        return resolved.FullName;
    }

    private static bool IsLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null) return true;
        return new DirectoryInfo(path).LinkTarget is not null;
    }

    private static bool IsFilesystemRoot(string path)
    {
        var normalized = NormalizeDirectory(path);
        var root = Path.GetPathRoot(normalized);
        return !string.IsNullOrEmpty(root)
            && string.Equals(normalized, NormalizeDirectory(root), PathComparison);
    }

    private static void EnsureDatabaseDirectory(string parent, string requested)
    {
        if (Directory.Exists(parent))
        {
            if (IsUnsafeDatabaseDirectory(parent))
                throw new InvalidOperationException($"SECURITY: Refusing to open database '{requested}' because '{parent}' is a shared or temporary directory. Move the audit or history file into a directory used only by RelayLink. Directory permissions were not changed.");
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            CreatePrivateWindowsDirectory(parent);
            return;
        }

        Directory.CreateDirectory(parent);
        File.SetUnixFileMode(parent, PrivateDirectory);
    }

    private static bool IsUnsafeDatabaseDirectory(string path)
    {
        var full = NormalizeDirectory(path);
        if (IsFilesystemRoot(full) || IsKnownSharedDirectory(full)) return true;
        if (!Directory.Exists(full)) return false;
        if (!OperatingSystem.IsWindows())
            return (File.GetUnixFileMode(full) & (UnixFileMode.OtherWrite | UnixFileMode.GroupWrite)) != 0;
        return WindowsHasLooseDirectoryAccess(full);
    }

    private static bool IsKnownSharedDirectory(string normalized)
    {
        var temporary = NormalizeDirectory(Path.GetTempPath());
        if (string.Equals(normalized, temporary, PathComparison)) return true;
        // macOS can report TMPDIR under /var, while the database path resolves under /private/var.
        if (Directory.Exists(temporary) &&
            string.Equals(normalized, ResolveDirectory(temporary, temporary), PathComparison)) return true;
        if (OperatingSystem.IsWindows()) return false;
        foreach (var candidate in new[] { "/tmp", "/var/tmp", "/usr/tmp", "/dev/shm", "/private/tmp", "/private/var/tmp" })
        {
            if (string.Equals(normalized, candidate, PathComparison)) return true;
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowsHasLooseDirectoryAccess(string path)
    {
        AuthorizationRuleCollection rules;
        try
        {
            rules = new DirectoryInfo(path).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }

        var current = WindowsIdentity.GetCurrent().User;
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || IsServiceOrAdministrator(sid, current)) continue;
            var appliesToThisFolder = (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0;
            var appliesToNewFiles = (rule.InheritanceFlags & InheritanceFlags.ObjectInherit) != 0;
            if (appliesToNewFiles && (rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData)) != 0)
                return true;
            const FileSystemRights dangerousDirectoryRights =
                FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.Write
                | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions;
            if (appliesToThisFolder && (rule.FileSystemRights & dangerousDirectoryRights) != 0)
                return true;
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivateWindowsDirectory(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in PrivateWindowsAccounts())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }

    private static InvalidOperationException Refusal(string requested, string resolved, string reason) =>
        new($"SECURITY: Refusing to open database '{requested}' ({resolved}): {reason}. Directory permissions were not changed.");

    private static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, PrivateFile);
            return;
        }

        RestrictWindows(path);
    }

    private static bool IsLoose(string path, bool checkOnly = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return false;
            return (File.GetUnixFileMode(path) & LooseBits) != 0;
        }

        if (!File.Exists(path) && !Directory.Exists(path)) return false;
        return WindowsAllowsBroadRead(path, checkOnly);
    }

    private static FileStream CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows()) return CreatePrivateWindows(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = PrivateFile
        });
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreatePrivateWindows(string path)
    {
        var security = PrivateWindowsFileSecurity();
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictWindows(string path)
    {
        var file = new FileInfo(path);
        if (!HasProtectedWindowsAccess(file.GetAccessControl(AccessControlSections.Access)))
            file.SetAccessControl(PrivateWindowsFileSecurity());
    }

    [SupportedOSPlatform("windows")]
    internal static bool HasProtectedWindowsAccess(FileSystemSecurity security)
    {
        if (!security.AreAccessRulesProtected) return false;
        var trusted = PrivateWindowsAccounts();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToArray();
        return rules.All(rule => rule.AccessControlType == AccessControlType.Allow &&
                   rule.IdentityReference is SecurityIdentifier sid && trusted.Contains(sid)) &&
               trusted.All(sid => rules.Where(rule => rule.IdentityReference.Equals(sid))
                   .Aggregate((FileSystemRights)0, (rights, rule) => rights | rule.FileSystemRights)
                   .HasFlag(FileSystemRights.Modify));
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity PrivateWindowsFileSecurity()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in PrivateWindowsAccounts())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<SecurityIdentifier> PrivateWindowsAccounts()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Current Windows identity has no SID.");
        return new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) }.Distinct().ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowsAllowsBroadRead(string path, bool checkOnly)
    {
        AuthorizationRuleCollection rules;
        SecurityIdentifier? service = null;
        using var identity = WindowsIdentity.GetCurrent();
        try
        {
            FileSystemSecurity security = Directory.Exists(path) && !File.Exists(path)
                ? new DirectoryInfo(path).GetAccessControl()
                : new FileInfo(path).GetAccessControl();
            rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            if (checkOnly && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                if (security.AreAccessRulesProtected)
                    service = RelayLink.Protocol.UpdateFilePermissions.FindWindowsServiceAccount(security, allowTrustedInstaller: security is DirectorySecurity);
                else
                {
                    // SQLite can create inherited WAL/SHM files in the protected service-owned directory.
                    for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                    {
                        var ancestor = new DirectoryInfo(parent).GetAccessControl();
                        if (!ancestor.AreAccessRulesProtected) continue;
                        service = RelayLink.Protocol.UpdateFilePermissions.FindWindowsServiceAccount(ancestor, allowTrustedInstaller: true);
                        break;
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        catch (IOException) { return true; }
        var current = identity.User;
        var directory = Directory.Exists(path) && !File.Exists(path);
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            // Read also includes attribute and DACL metadata. Only content access
            // (ReadData, the same bit as ListDirectory) means the secret is readable.
            if ((rule.FileSystemRights & FileSystemRights.ReadData) == 0) continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || sid == service || IsServiceOrAdministrator(sid, current)) continue;
            var inheritOnly = (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0;
            var appliesToChildren = rule.InheritanceFlags != InheritanceFlags.None;
            if (inheritOnly && !(directory && appliesToChildren)) continue;
            return true;
        }

        return false;
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    [SupportedOSPlatform("windows")]
    private static bool IsServiceOrAdministrator(SecurityIdentifier sid, SecurityIdentifier? current) =>
        (current is not null && sid == current)
        || RelayLink.Protocol.UpdateFilePermissions.IsWindowsPrivilegedAccount(sid);
}
