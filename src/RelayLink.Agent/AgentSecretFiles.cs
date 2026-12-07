using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace RelayLink.Agent;

internal static class AgentSecretFiles
{
    private const UnixFileMode FileMode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode DirectoryMode700 = FileMode600 | UnixFileMode.UserExecute;
    private const UnixFileMode UnixOtherAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    public static FileStream CreateFile(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
                4096, FileOptions.None, WindowsFileSecurity(path));
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = FileMode600
        });
    }

    public static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(path);
            if (NeedsProtection(file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), path))
                file.SetAccessControl(WindowsFileSecurity(path));
        }
        else
        {
            if (!HasSafeUnixFileMode(path)) File.SetUnixFileMode(path, FileMode600);
        }
    }

    [UnsupportedOSPlatform("windows")]
    internal static bool HasSafeUnixFileMode(string path)
    {
        var mode = File.GetUnixFileMode(path);
        return (mode & UnixFileMode.UserRead) != 0 && (mode & UnixOtherAccess) == 0;
    }

    public static void CreateProfileStateDirectory(string path)
    {
        var profile = new DirectoryInfo(path);
        var state = profile.Parent!;
        ValidateDirectoryChain(profile);
        CreateDirectory(state.FullName);
        CreateDirectory(profile.FullName);
    }

    internal static void ValidateIdentityPath(string path)
    {
        var file = new FileInfo(path);
        ValidateDirectoryChain(file.Directory!);
        ValidateEntry(file, directory: false);
    }

    private static void ValidateDirectoryChain(DirectoryInfo directory)
    {
        if (directory.Parent is { } parent) ValidateDirectoryChain(parent);
        if (OperatingSystem.IsMacOS() && directory.FullName is "/var" or "/tmp" or "/etc" &&
            directory.ResolveLinkTarget(false)?.FullName == "/private" + directory.FullName)
            return;
        ValidateEntry(directory, directory: true);
    }

    private static void ValidateEntry(FileSystemInfo entry, bool directory)
    {
        if (entry.LinkTarget is not null)
            throw new AgentConfigurationException($"Agent state path contains a link: {entry.FullName}");
        FileAttributes attributes;
        try { attributes = File.GetAttributes(entry.FullName); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
            throw new AgentConfigurationException($"Unexpected entry in Agent state path: {entry.FullName}");
    }

    private static void CreateDirectory(string path)
    {
        ValidateEntry(new DirectoryInfo(path), directory: true);
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            var accounts = WindowsAccounts(path, out var administratorOwner);
            if (administratorOwner is not null) security.SetOwner(administratorOwner);
            foreach (var sid in accounts)
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            var directory = new DirectoryInfo(path);
            if (!directory.Exists) directory.Create(security);
            else if (NeedsProtection(directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner), path))
                directory.SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(path, DirectoryMode700);
            File.SetUnixFileMode(path, DirectoryMode700);
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity WindowsFileSecurity(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        var accounts = WindowsAccounts(path, out var administratorOwner);
        if (administratorOwner is not null) security.SetOwner(administratorOwner);
        foreach (var sid in accounts)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static bool NeedsProtection(FileSystemSecurity security, string path)
    {
        var accounts = WindowsAccounts(path, out var administratorOwner);
        if (administratorOwner is not null)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (Equals(security.GetOwner(typeof(SecurityIdentifier)), identity.User) && !accounts.Contains(identity.User!))
                return true;
        }
        return NeedsProtection(security, accounts, path);
    }

    [SupportedOSPlatform("windows")]
    internal static bool NeedsProtection(FileSystemSecurity security, IReadOnlySet<SecurityIdentifier> accounts, string path)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !accounts.Contains(owner))
            throw new UnauthorizedAccessException($"Agent secret path has an untrusted owner: {path}");

        if (!security.AreAccessRulesProtected) return true;
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().ToArray();
        if (rules.Any(rule => rule.AccessControlType != AccessControlType.Allow ||
                            !accounts.Contains((SecurityIdentifier)rule.IdentityReference))) return true;
        var required = security is DirectorySecurity ? FileSystemRights.Modify : FileSystemRights.Read;
        return accounts.Any(sid => !rules.Where(rule => rule.IdentityReference.Equals(sid) &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0)
            .Aggregate((FileSystemRights)0, (rights, rule) => rights | rule.FileSystemRights).HasFlag(required));
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<SecurityIdentifier> WindowsAccounts(string path, out SecurityIdentifier? administratorOwner)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User ?? throw new InvalidOperationException("Unable to identify the Agent account.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var accounts = new HashSet<SecurityIdentifier> { current, system, administrators };
        administratorOwner = null;
        var localService = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        // The Windows service installer grants LocalService on the managed Agent directory.
        // Retain that access when an administrator runs the migrator.
        var parent = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var rules = parent.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.OfType<FileSystemAccessRule>().Any(rule =>
                localService.Equals(rule.IdentityReference) && rule.AccessControlType == AccessControlType.Allow))
        {
            accounts.Add(localService);
            if (!current.Equals(system) && !current.Equals(localService) &&
                new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                // Use the group as owner so either the service or an administrator can verify the ACL at startup.
                if (!current.Equals(administrators)) accounts.Remove(current);
                administratorOwner = administrators;
            }
        }
        return accounts;
    }
}
