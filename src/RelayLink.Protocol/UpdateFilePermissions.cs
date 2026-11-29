using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RelayLink.Protocol;

public static class UpdateFilePermissions
{
    public static StringComparison PathComparison => GetPathComparison(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
    public static StringComparer PathComparer => PathComparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    internal static StringComparison GetPathComparison(bool caseInsensitive) =>
        caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static string ValidateDirectory(string path, bool allowAdminCheckForServiceOwnedDirectory = false)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArgumentException("Update directory must be an absolute path.");

        var directory = ResolveMacSystemAlias(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        var install = ResolveMacSystemAlias(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var temp = ResolveMacSystemAlias(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())));
        if (Contains(install, directory) || Contains(directory, install))
            throw new UpdateDirectoryInsideInstallException();
        if (directory.Equals(Path.GetPathRoot(directory), PathComparison) || IsShared(directory, temp))
            throw new ArgumentException("Update directory must be a dedicated data directory outside the installation.");

        ValidateAncestors(directory, allowAdminCheckForServiceOwnedDirectory);
        return directory;
    }

    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    internal static bool IsPrivateUnixDirectory(UnixFileMode mode, uint owner, uint effectiveUser) =>
        owner == effectiveUser && mode == PrivateMode;

    private static bool IsShared(string path, string temporary) => path.Equals(temporary, PathComparison) ||
        new[] { "/tmp", "/var/tmp", "/usr/tmp", "/dev/shm", "/private/tmp", "/private/var/tmp" }.Contains(path, PathComparer) ||
        OperatingSystem.IsWindows() && path.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), PathComparison);

    private static void ValidateAncestors(string path, bool allowAdminCheck = false)
    {
        EnsureNoLinks(path);
        var temp = ResolveMacSystemAlias(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())));
        var nearest = true;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            ValidateWindowsAncestors(path, temp, identity.User,
                allowAdminCheck && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
            return;
        }

        var uid = GetEffectiveUserId();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current)) throw new IOException("Update storage must traverse directories.");
            if (!Directory.Exists(current)) continue;
            if (nearest && IsShared(current, temp))
                throw new IOException("Update storage requires a dedicated parent.");
            var target = current.Equals(path, PathComparison);
            var mode = File.GetUnixFileMode(current);
            var owner = ReadUnixOwner(current);
            if (target ? !IsPrivateUnixDirectory(mode, owner, uid) :
                owner != uid && owner != 0 || (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 &&
                (nearest || !mode.HasFlag(UnixFileMode.StickyBit)))
                throw new IOException("Update storage or its parent has unsafe ownership or permissions.");
            nearest = false;
        }
        if (nearest) throw new IOException("No existing parent for update storage.");
    }

    [SupportedOSPlatform("windows")]
    internal static void ValidateWindowsAncestors(string path, string temporary, SecurityIdentifier? currentUser, bool administrator,
        Func<DirectoryInfo, DirectorySecurity>? readSecurity = null)
    {
        var nearest = true;
        var hasProtectedDescendant = false;
        SecurityIdentifier? boundServiceAccount = null;
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current)) throw new IOException("Update storage must traverse directories.");
            if (!Directory.Exists(current)) continue;
            if (nearest && IsShared(current, temporary)) throw new IOException("Update storage requires a dedicated parent.");
            var directory = new DirectoryInfo(current);
            var acl = readSecurity?.Invoke(directory) ?? directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var target = current.Equals(path, PathComparison);
            var root = current.Equals(Path.GetPathRoot(current), PathComparison);
            // OS containers can have their own protected ACLs for shared traversal. They
            // cannot identify the service, but still must pass owner and replacement checks.
            var bindHere = administrator && !(hasProtectedDescendant && !target && (root || IsWindowsSharedContainer(current)));
            ValidateWindowsSecurity(acl, currentUser, nearest, target, protectedInstall: false, bindHere,
                root, hasProtectedDescendant, ref boundServiceAccount);
            hasProtectedDescendant |= acl.AreAccessRulesProtected;
            nearest = false;
        }
        if (nearest) throw new IOException("No existing parent for update storage.");
    }

    private static bool IsWindowsSharedContainer(string path) =>
        path.Equals(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), PathComparison) ||
        path.Equals(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), PathComparison);

    public static string ResolveMacSystemAlias(string directory) => OperatingSystem.IsMacOS()
        ? ResolveMacSystemAlias(directory, alias => new DirectoryInfo(alias).LinkTarget)
        : directory;

    internal static string ResolveMacSystemAlias(string directory, Func<string, string?> linkTarget)
    {
        // Resolve only the system aliases and preserve checks for all descendants.
        foreach (var alias in new[] { "/var", "/tmp", "/etc" })
        {
            if ((directory.Equals(alias, StringComparison.OrdinalIgnoreCase) ||
                directory.StartsWith(alias + "/", StringComparison.OrdinalIgnoreCase)) && linkTarget(alias) == "private" + alias)
                return "/private" + alias + directory[alias.Length..];
        }
        return directory;
    }

    public static bool Contains(string parent, string child) =>
        Contains(ResolveMacSystemAlias(parent), ResolveMacSystemAlias(child), PathComparison);

    internal static bool Contains(string parent, string child, StringComparison comparison) =>
        child.Equals(parent, comparison) ||
        child.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, comparison);

    public static void EnsureNoLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            var info = new FileInfo(current);
            if (OperatingSystem.IsMacOS() && ResolveMacSystemAlias(current) is var resolved && !string.Equals(current, resolved, StringComparison.Ordinal) &&
                new[] { "/var", "/tmp", "/etc" }.Contains(current, PathComparer))
                continue;
            if ((info.Attributes != (FileAttributes)(-1) && info.Attributes.HasFlag(FileAttributes.ReparsePoint)) ||
                info.LinkTarget is not null)
                throw new IOException("Update storage must not traverse symbolic links or junctions.");
        }
    }

    public static void PrepareDirectory(string path)
    {
        path = ResolveMacSystemAlias(path);
        ValidateAncestors(path);
        if (Directory.Exists(path)) return;
        var parent = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(parent)) PrepareDirectory(parent);
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            using var identity = WindowsIdentity.GetCurrent();
            var accounts = new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) };
            foreach (var account in accounts.Distinct())
                security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).Create(security);
        }
        else
        {
            Directory.CreateDirectory(path, PrivateMode);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool ValidateWindowsInstallDirectory(string path, bool nearest, bool protectedInstall, bool hasProtectedDescendant)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        ValidateWindowsSecurity(acl, identity.User, nearest, privateTarget: false, protectedInstall, administrator: false,
            root: path.Equals(Path.GetPathRoot(path), PathComparison), hasProtectedDescendant);
        return acl.AreAccessRulesProtected;
    }

    [SupportedOSPlatform("windows")]
    internal static void ValidateWindowsSecurity(DirectorySecurity acl, SecurityIdentifier? currentUser, bool nearest,
        bool privateTarget, bool protectedInstall, bool administrator, bool root = false, bool hasProtectedDescendant = false)
    {
        SecurityIdentifier? boundServiceAccount = null;
        ValidateWindowsSecurity(acl, currentUser, nearest, privateTarget, protectedInstall, administrator, root,
            hasProtectedDescendant, ref boundServiceAccount);
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateWindowsSecurity(DirectorySecurity acl, SecurityIdentifier? currentUser, bool nearest,
        bool privateTarget, bool protectedInstall, bool administrator, bool root, bool hasProtectedDescendant,
        ref SecurityIdentifier? boundServiceAccount)
    {
        if (new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null)
            throw new IOException("Directory is missing a discretionary access control list.");
        var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (administrator && FindWindowsServiceAccount(acl, allowTrustedInstaller: !privateTarget) is { } service)
        {
            if (boundServiceAccount is not null && boundServiceAccount != service)
                throw new IOException("Update storage uses conflicting service accounts.");
            boundServiceAccount = service;
        }
        var bound = boundServiceAccount;
        if (!Trusted(owner))
            throw new IOException("Directory has an untrusted owner.");
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || Trusted(rule.IdentityReference as SecurityIdentifier)) continue;
            const FileSystemRights genericAll = (FileSystemRights)0x10000000;
            const FileSystemRights genericWrite = (FileSystemRights)0x40000000;
            const FileSystemRights genericRead = unchecked((FileSystemRights)0x80000000);
            // Farther ancestors may allow creating siblings (e.g. ProgramData). Replacing
            // an existing protected child or changing its inherited rights is prohibited.
            const FileSystemRights replacement = FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | genericAll;
            var dangerous = replacement | (root ? 0 : FileSystemRights.Delete);
            if (!hasProtectedDescendant && !root) dangerous |= FileSystemRights.Write | genericWrite;
            var applies = (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0;
            if (!applies && rule.IdentityReference is SecurityIdentifier creator && creator.IsWellKnown(WellKnownSidType.CreatorOwnerSid))
                continue;
            var canInheritIntoInstall = protectedInstall && (nearest || !hasProtectedDescendant) &&
                rule.InheritanceFlags != InheritanceFlags.None;
            var canModify = applies && (rule.FileSystemRights & dangerous) != 0 ||
                canInheritIntoInstall && (rule.FileSystemRights & (dangerous | FileSystemRights.Delete | FileSystemRights.Write | genericWrite)) != 0;
            var canAccessPrivateFiles = privateTarget &&
                (applies || rule.InheritanceFlags != InheritanceFlags.None) &&
                (rule.FileSystemRights & (FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ExecuteFile |
                    FileSystemRights.Delete | replacement | genericRead | genericWrite)) != 0;
            if (canModify || canAccessPrivateFiles)
                throw new IOException("Directory grants unsafe access to another account.");
        }

        bool Trusted(SecurityIdentifier? sid) => sid is not null &&
            (IsWindowsPrivilegedAccount(sid) ||
             (!privateTarget && IsTrustedInstaller(sid)) ||
             (!protectedInstall && (sid == currentUser || sid == bound)));
    }

    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier? FindWindowsServiceAccount(FileSystemSecurity acl, bool allowTrustedInstaller = false)
    {
        if (!acl.AreAccessRulesProtected) return null;
        var accounts = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .Select(rule => (SecurityIdentifier)rule.IdentityReference)
            .Append(acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier ?? throw new IOException("Directory owner is missing."))
            .Where(sid => !IsWindowsPrivilegedAccount(sid) && !(allowTrustedInstaller && IsTrustedInstaller(sid)))
            .Distinct().ToArray();
        if (accounts.Length > 1 || accounts.Length == 1 && !IsIndividualServiceAccount(accounts[0]))
            throw new IOException("A protected storage directory must grant only one restricted service account.");
        return accounts.SingleOrDefault();
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrustedInstaller(SecurityIdentifier sid) =>
        sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    [SupportedOSPlatform("windows")]
    public static bool IsWindowsPrivilegedAccount(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        sid.IsWellKnown(WellKnownSidType.AccountAdministratorSid) ||
        sid.AccountDomainSid is { } domain && sid.Value == domain.Value + "-500";

    [SupportedOSPlatform("windows")]
    private static bool IsIndividualServiceAccount(SecurityIdentifier? sid)
    {
        if (sid is null) return false;
        if (sid.IsWellKnown(WellKnownSidType.LocalServiceSid) || sid.IsWellKnown(WellKnownSidType.NetworkServiceSid) ||
            sid.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) && sid.Value.Count(character => character == '-') == 8)
            return true;
        if (sid.AccountDomainSid is null) return false;
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        var account = new StringBuilder(256);
        var domain = new StringBuilder(256);
        var accountSize = (uint)account.Capacity;
        var domainSize = (uint)domain.Capacity;
        const uint sidTypeUser = 1;
        return LookupAccountSid(null, bytes, account, ref accountSize, domain, ref domainSize, out var use) && use == sidTypeUser;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", EntryPoint = "LookupAccountSidW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupAccountSid(string? systemName, byte[] sid, StringBuilder account, ref uint accountSize,
        StringBuilder domain, ref uint domainSize, out uint use);

    internal static bool IsProtectedInstall(string path) => IsSafeInstall(path, false);
    internal static bool IsSafeStandaloneInstall(string path) => IsSafeInstall(path, true);

    private static bool IsSafeInstall(string path, bool standalone)
    {
        try
        {
            path = ResolveMacSystemAlias(path);
            EnsureNoLinks(path);
            var uid = OperatingSystem.IsWindows() || !standalone ? 0 : GetEffectiveUserId();
            var hasProtectedDescendant = false;
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            {
                if (OperatingSystem.IsWindows())
                    hasProtectedDescendant |= ValidateWindowsInstallDirectory(current, current.Equals(path, PathComparison),
                        protectedInstall: !standalone, hasProtectedDescendant);
                else
                {
                    var owner = ReadUnixOwner(current);
                    var mode = File.GetUnixFileMode(current);
                    if (owner != 0 && owner != uid ||
                        (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 &&
                        !(standalone && current != path && mode.HasFlag(UnixFileMode.StickyBit))) return false;
                }
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Security.SecurityException) { return false; }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    internal static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int DarwinGetAttrList([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref DarwinAttrList attrList,
        out DarwinOwnerBuffer attrBuf, nuint attrBufSize, nuint options);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, int flags, uint mask,
        [Out] byte[] statxbuf);

    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinAttrList
    {
        public ushort BitmapCount;
        public ushort Reserved;
        public uint CommonAttr;
        public uint VolAttr;
        public uint DirAttr;
        public uint FileAttr;
        public uint ForkAttr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinOwnerBuffer
    {
        public uint Length;
        public uint OwnerId;
    }

    internal static uint ReadUnixOwner(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            const ushort attrBitMapCount = 5;
            const uint attrCmnOwnerId = 0x00008000u;
            const nuint fsoptNofollow = 0x00000001u;
            try
            {
                var attrList = new DarwinAttrList { BitmapCount = attrBitMapCount, CommonAttr = attrCmnOwnerId };
                if (DarwinGetAttrList(path, ref attrList, out var ownerBuffer, (nuint)Marshal.SizeOf<DarwinOwnerBuffer>(), fsoptNofollow) == 0 &&
                    ownerBuffer.Length >= 8)
                    return ownerBuffer.OwnerId;
                throw new IOException("Unable to read directory owner.");
            }
            catch (EntryPointNotFoundException) { }
        }
        else if (OperatingSystem.IsLinux())
        {
            const int atFdcwd = -100;
            const int atSymlinkNofollow = 0x100;
            const uint statxUid = 0x00000008u;
            const int enosys = 38;
            var buffer = new byte[256];
            try
            {
                if (LinuxStatx(atFdcwd, path, atSymlinkNofollow, statxUid, buffer) == 0)
                {
                    if ((BitConverter.ToUInt32(buffer, 0) & statxUid) != 0)
                        return BitConverter.ToUInt32(buffer, 20);
                    throw new IOException("Unable to read directory owner.");
                }
                if (Marshal.GetLastPInvokeError() != enosys)
                    throw new IOException("Unable to read directory owner.");
            }
            catch (EntryPointNotFoundException) { }
        }

        try
        {
            var args = new ProcessStartInfo("/usr/bin/stat")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            args.ArgumentList.Add(OperatingSystem.IsMacOS() ? "-f" : "-c");
            args.ArgumentList.Add("%u");
            args.ArgumentList.Add(path);
            using var process = Process.Start(args);
            if (process is not null)
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (process.WaitForExit(5000) && process.ExitCode == 0 && output.Wait(500) &&
                    uint.TryParse(output.Result.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var owner))
                {
                    _ = error.Wait(100);
                    return owner;
                }
                if (!process.HasExited)
                    try { process.Kill(); } catch { }
            }
        }
        catch (System.ComponentModel.Win32Exception exception) { throw new IOException("Unable to read directory owner.", exception); }
        throw new IOException("Unable to read directory owner.");
    }

    public static void ValidatePrivateStorageDirectory(string path)
    {
        EnsureNoLinks(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var acl = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            ValidateWindowsSecurity(acl, identity.User, nearest: true, privateTarget: true, protectedInstall: false, administrator: false);
        }
        else if (!IsPrivateUnixDirectory(File.GetUnixFileMode(path), ReadUnixOwner(path), GetEffectiveUserId()))
            throw new IOException("Update storage must be owned by the running account and have mode 0700.");
    }

    public static void CleanParts(string path)
    {
        if (!Directory.Exists(path)) return;
        ValidatePrivateStorageDirectory(path);
        var versions = Directory.EnumerateDirectories(path).Where(directory =>
            UpdateAssets.IsCanonicalVersion(Path.GetFileName(directory)) &&
            !File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint));
        foreach (var directory in versions)
        {
            ValidatePrivateStorageDirectory(directory);
            var variants = Directory.EnumerateDirectories(directory).Where(IsHashVariant);
            foreach (var storage in variants.Prepend(directory))
            {
                ValidatePrivateStorageDirectory(storage);
                foreach (var file in Directory.EnumerateFiles(storage, "*.part"))
                {
                    try { EnsureNoLinks(file); File.Delete(file); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    public static bool IsHashVariant(string path) =>
        Path.GetFileName(path) is { Length: 65 } name && name[0] == '.' && UpdateAssets.IsSha256(name[1..]);
}

public sealed class UpdateDirectoryInsideInstallException() : ArgumentException("Update storage must be outside the installation.");
