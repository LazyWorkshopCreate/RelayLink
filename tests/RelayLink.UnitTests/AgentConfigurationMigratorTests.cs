using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using RelayLink.Testing;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using RelayLink.Agent;

namespace RelayLink.UnitTests;

public sealed class AgentConfigurationMigratorTests
{
    [Fact]
    public void Installed_legacy_config_with_windows_powershell_utf8_bom_migrates()
    {
        var directory = Directory.CreateTempSubdirectory("relaylink-migration-bom-");
        try
        {
            var configurationPath = Path.Combine(directory.FullName, "agent.json");
            var legacyBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                .GetPreamble().Concat(Encoding.UTF8.GetBytes(LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))))).ToArray();
            File.WriteAllBytes(configurationPath, legacyBytes);

            AgentConfigurationMigrator.MigrateInstalled(configurationPath);

            Assert.Equal(legacyBytes, File.ReadAllBytes(configurationPath + ".legacy"));
            Assert.Equal("primary", Assert.Single(AgentProcessConfigurationLoader.Load(configurationPath).Servers).ProfileId);
            AgentConfigurationMigrator.MigrateInstalled(configurationPath);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Installed_legacy_config_preserves_identity_ports_and_credentials_on_retry()
    {
        var directory = Directory.CreateTempSubdirectory("relaylink-migration-");
        try
        {
            var configurationPath = Path.Combine(directory.FullName, "agent.json");
            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var legacy = LegacyJson(secret);
            File.WriteAllText(configurationPath, legacy);
            var identity = CreateIdentity();
            File.WriteAllBytes(Path.Combine(directory.FullName, "same.e2e.pfx"), identity);
            File.WriteAllText(Path.Combine(directory.FullName, "same.ports.json"), """{"mapping":20123}""");

            AgentConfigurationMigrator.MigrateInstalled(configurationPath);

            var migrated = AgentProcessConfigurationLoader.Load(configurationPath);
            var profile = Assert.Single(migrated.Servers);
            Assert.Equal("primary", profile.ProfileId);
            Assert.Equal("same", profile.ClientId);
            Assert.Equal(secret, profile.Secret);
            Assert.Equal(7444, profile.DataPort);
            Assert.Equal(20123, JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "state", "primary", "ports.json"))).RootElement.GetProperty("mapping").GetInt32());
            Assert.Equal(identity, File.ReadAllBytes(Path.Combine(directory.FullName, "state", "primary", "identity.pfx")));
            Assert.Equal(legacy, File.ReadAllText(configurationPath + ".legacy"));

            var newBytes = File.ReadAllBytes(configurationPath);
            AgentConfigurationMigrator.MigrateInstalled(configurationPath);
            Assert.Equal(newBytes, File.ReadAllBytes(configurationPath));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Migrated_configuration_resecures_an_existing_legacy_backup()
    {
        var directory = Directory.CreateTempSubdirectory("relaylink-backup-acl-");
        try
        {
            var configurationPath = Path.Combine(directory.FullName, "agent.json");
            var legacy = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            File.WriteAllText(configurationPath, legacy);
            AgentConfigurationMigrator.MigrateInstalled(configurationPath);
            var backup = new FileInfo(configurationPath + ".legacy");
            if (OperatingSystem.IsWindows())
            {
                var inherited = new System.Security.AccessControl.FileSecurity();
                inherited.SetAccessRuleProtection(false, false);
                System.IO.FileSystemAclExtensions.SetAccessControl(backup, inherited);
            }
            else File.SetUnixFileMode(backup.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

            AgentConfigurationMigrator.MigrateInstalled(configurationPath);

            if (OperatingSystem.IsWindows())
                Assert.True(System.IO.FileSystemAclExtensions.GetAccessControl(backup).AreAccessRulesProtected);
            else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup.FullName));
            Assert.Equal(legacy, File.ReadAllText(backup.FullName));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Normal_agent_startup_protects_the_backup_without_running_the_migrator_again()
    {
        using var directory = new TestDirectory("relaylink-startup-backup-");
        var configurationPath = Path.Combine(directory.Path, "agent.json");
        var legacy = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        await File.WriteAllTextAsync(configurationPath, legacy);
        AgentConfigurationMigrator.MigrateInstalled(configurationPath);
        var backup = new FileInfo(configurationPath + ".legacy");
        if (OperatingSystem.IsWindows())
        {
            var security = backup.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read, AccessControlType.Allow));
            backup.SetAccessControl(security);
        }
        else File.SetUnixFileMode(backup.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        var configuration = AgentProcessConfigurationLoader.Load(configurationPath);
        var runtime = new AgentProcessRuntime(configuration with { Servers = [configuration.Servers.Single() with { Enabled = false }] },
            new AgentConfigurationPath(configurationPath), NullLoggerFactory.Instance);
        await runtime.StartAsync(CancellationToken.None);
        try
        {
            Assert.Equal(legacy, await File.ReadAllTextAsync(backup.FullName));
            if (OperatingSystem.IsWindows())
            {
                var rules = backup.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
                foreach (FileSystemAccessRule rule in rules)
                    Assert.False(((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.BuiltinUsersSid));
            }
            else Assert.True(AgentSecretFiles.HasSafeUnixFileMode(backup.FullName));
        }
        finally { await runtime.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void Migration_rejects_a_Windows_backup_hard_link_before_hardening()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory("relaylink-linked-backup-");
        var config = Path.Combine(directory.Path, "agent.json");
        var legacy = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        File.WriteAllText(config, legacy);
        var other = Path.Combine(directory.Path, "other.json");
        File.WriteAllText(other, legacy);
        var previous = new FileInfo(other).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.True(CreateHardLink(config + ".legacy", other, IntPtr.Zero));
        Assert.Contains("hard-linked", Assert.Throws<AgentConfigurationException>(() => AgentConfigurationMigrator.MigrateInstalled(config)).Message);
        Assert.Equal(previous, new FileInfo(other).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.False(Directory.Exists(Path.Combine(directory.Path, "state")));
    }

    [Fact]
    public void Migration_rejects_a_linked_ancestor_even_if_backup_does_not_exist()
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory("relaylink-linked-backup-parent-");
        var original = Directory.CreateDirectory(Path.Combine(directory.Path, "actual"));
        var link = Directory.CreateSymbolicLink(Path.Combine(directory.Path, "alias"), original.FullName);
        var path = Path.Combine(original.FullName, "agent.json");
        File.WriteAllText(path, LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.Contains("symbolic link", Assert.Throws<AgentConfigurationException>(() =>
            AgentConfigurationMigrator.MigrateInstalled(Path.Combine(link.FullName, "agent.json"))).Message);
        Assert.False(File.Exists(path + ".legacy"));
        Assert.False(Directory.Exists(Path.Combine(original.FullName, "state")));
    }

    [Fact]
    public void Protected_Windows_acl_rejects_an_untrusted_owner_and_repairs_missing_or_denied_rights()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User!;
        var service = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var allowed = new HashSet<SecurityIdentifier> { owner, service };
        var security = new FileSecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.True(AgentSecretFiles.NeedsProtection(security, allowed, "fixture"));

        security.AddAccessRule(new FileSystemAccessRule(service, FileSystemRights.Modify, AccessControlType.Allow));
        Assert.False(AgentSecretFiles.NeedsProtection(security, allowed, "fixture"));
        security.AddAccessRule(new FileSystemAccessRule(service, FileSystemRights.Read, AccessControlType.Deny));
        Assert.True(AgentSecretFiles.NeedsProtection(security, allowed, "fixture"));

        security.SetOwner(users);
        var failure = Record.Exception(() =>
        {
            if (OperatingSystem.IsWindows()) AgentSecretFiles.NeedsProtection(security, allowed, "fixture");
        });
        Assert.Contains("untrusted owner", Assert.IsType<UnauthorizedAccessException>(failure).Message);
    }

    [Fact]
    public void Mismatched_legacy_backup_is_already_private_when_migration_aborts()
    {
        using var directory = new TestDirectory("relaylink-migration-mismatch-permissions-");
        var path = Path.Combine(directory.Path, "agent.json");
        var backup = new FileInfo(path + ".legacy");
        var currentJson = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var backupJson = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        File.WriteAllText(path, currentJson);
        File.WriteAllText(backup.FullName, backupJson);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(backup.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        var exception = Assert.Throws<AgentConfigurationException>(() => AgentConfigurationMigrator.MigrateInstalled(path));
        Assert.Contains("differs from current input", exception.Message);
        if (OperatingSystem.IsWindows()) Assert.True(backup.GetAccessControl().AreAccessRulesProtected);
        else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup.FullName));
        Assert.Equal(currentJson, File.ReadAllText(path));
        Assert.Equal(backupJson, File.ReadAllText(backup.FullName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Profile_state_creation_and_identity_open_reject_managed_directory_links(bool linkAtStateRoot)
    {
        using var directory = new TestDirectory("relaylink-state-link-");
        var state = Path.Combine(directory.Path, "state");
        var profile = Path.Combine(state, "primary");
        var linkedPath = linkAtStateRoot ? state : profile;
        var external = Directory.CreateDirectory(Path.Combine(directory.Path, "unmanaged")).FullName;
        if (!linkAtStateRoot) Directory.CreateDirectory(state);
        if (OperatingSystem.IsWindows()) MakeWindowsJunction(linkedPath, external);
        else Directory.CreateSymbolicLink(linkedPath, external);
        try
        {
            Assert.Throws<AgentConfigurationException>(() => AgentSecretFiles.CreateProfileStateDirectory(profile));
            Assert.Throws<AgentConfigurationException>(() => AgentIdentity.LoadOrCreate(Path.Combine(profile, "identity.pfx"), "fixture"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(external));
        }
        finally { Directory.Delete(linkedPath); }
    }

    private static void MakeWindowsJunction(string path, string target)
    {
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["RELAYLINK_FIXTURE_LINK"] = path;
        start.Environment["RELAYLINK_FIXTURE_TARGET"] = target;
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path $env:RELAYLINK_FIXTURE_LINK -Target $env:RELAYLINK_FIXTURE_TARGET | Out-Null" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void Fingerprint_directories_use_protected_profile_state_creation()
    {
        using var directory = new TestDirectory("relaylink-fingerprint-permissions-");
        var state = Path.Combine(directory.Path, "state");
        var profile = Path.Combine(state, "profile");
        AgentSecretFiles.CreateProfileStateDirectory(profile);
        foreach (var path in new[] { state, profile })
        {
            if (OperatingSystem.IsWindows())
                Assert.True(new DirectoryInfo(path).GetAccessControl().AreAccessRulesProtected);
            else Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string original, IntPtr reserved);

    [Fact]
    public void Safe_read_only_Unix_config_mode_is_left_alone()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("relaylink-read-only-");
        try
        {
            var file = Path.Combine(directory.FullName, "agent.json");
            File.WriteAllText(file, "{}");
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            AgentSecretFiles.RestrictFile(file);
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(file));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Conflicting_prepared_state_keeps_legacy_config_untouched()
    {
        var directory = Directory.CreateTempSubdirectory("relaylink-migration-");
        try
        {
            var configurationPath = Path.Combine(directory.FullName, "agent.json");
            var legacy = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            File.WriteAllText(configurationPath, legacy);
            File.WriteAllText(Path.Combine(directory.FullName, "same.ports.json"), """{"mapping":20123}""");
            var state = Directory.CreateDirectory(Path.Combine(directory.FullName, "state", "primary"));
            File.WriteAllText(Path.Combine(state.FullName, "ports.json"), """{"mapping":20124}""");

            Assert.Throws<AgentConfigurationException>(() => AgentConfigurationMigrator.MigrateInstalled(configurationPath));
            Assert.Equal(legacy, File.ReadAllText(configurationPath));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Single_file_conversion_does_not_touch_installed_state()
    {
        var directory = Directory.CreateTempSubdirectory("relaylink-migration-");
        try
        {
            var input = Path.Combine(directory.FullName, "download.json");
            var output = Path.Combine(directory.FullName, "converted.json");
            var legacy = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            File.WriteAllText(input, legacy);

            AgentConfigurationMigrator.ConvertFile(input, output);

            Assert.Equal(legacy, File.ReadAllText(input));
            Assert.Equal("primary", Assert.Single(AgentProcessConfigurationLoader.Load(output).Servers).ProfileId);
            Assert.False(Directory.Exists(Path.Combine(directory.FullName, "state")));
            Assert.Throws<AgentConfigurationException>(() => AgentConfigurationMigrator.ConvertFile(input, output));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Interrupted_migration_can_retry_without_losing_legacy_identity(int stageNumber)
    {
        var failureStage = (MigrationStage)stageNumber;
        var directory = Directory.CreateTempSubdirectory("relaylink-migration-fault-");
        try
        {
            var configurationPath = Path.Combine(directory.FullName, "agent.json");
            var legacy = LegacyJson(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            var identity = CreateIdentity();
            File.WriteAllText(configurationPath, legacy);
            File.WriteAllBytes(Path.Combine(directory.FullName, "same.e2e.pfx"), identity);
            File.WriteAllText(Path.Combine(directory.FullName, "same.ports.json"), """{"mapping":20123}""");

            Assert.Throws<IOException>(() => AgentConfigurationMigrator.MigrateInstalled(configurationPath, stage =>
            {
                if (stage == failureStage) throw new IOException("Injected interruption.");
            }));
            Assert.Equal(identity, File.ReadAllBytes(Path.Combine(directory.FullName, "same.e2e.pfx")));
            if (failureStage != MigrationStage.ConfigurationCommitted)
                Assert.Equal(legacy, File.ReadAllText(configurationPath));
            else
                Assert.Single(AgentProcessConfigurationLoader.Load(configurationPath).Servers);

            AgentConfigurationMigrator.MigrateInstalled(configurationPath);
            var migrated = AgentProcessConfigurationLoader.Load(configurationPath);
            Assert.Equal("primary", Assert.Single(migrated.Servers).ProfileId);
            Assert.Equal(identity, File.ReadAllBytes(Path.Combine(directory.FullName, "state", "primary", "identity.pfx")));
            Assert.Equal(20123, JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "state", "primary", "ports.json")))
                .RootElement.GetProperty("mapping").GetInt32());
            Assert.Equal(legacy, File.ReadAllText(configurationPath + ".legacy"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Migrator_preserves_limits_and_reads_trusted_ca_file_when_base64_is_whitespace()
    {
        var directory = Directory.CreateTempSubdirectory("relaylink-migration-limits-");
        try
        {
            var configurationPath = Path.Combine(directory.FullName, "agent.json");
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=Root", key, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var caCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
            var caPath = Path.Combine(directory.FullName, "ca.pem");
            File.WriteAllText(caPath, caCert.ExportCertificatePem());

            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var legacy = JsonSerializer.Serialize(new
            {
                serverHost = "127.0.0.1",
                serverPort = 7443,
                clientId = "same",
                maxConnections = 2500,
                maxPendingConnections = 80,
                useTls = true,
                trustedCaPemPath = "ca.pem",
                trustedCaPemBase64 = "   ",
                secret,
                reconnect = new { initialDelaySeconds = 1, maxDelaySeconds = 30, permanentErrorDelaySeconds = 60 }
            });
            File.WriteAllText(configurationPath, legacy);

            AgentConfigurationMigrator.MigrateInstalled(configurationPath);
            var migrated = AgentProcessConfigurationLoader.Load(configurationPath);
            Assert.Equal(2500, migrated.MaxConnections);
            Assert.Equal(2500, Assert.Single(migrated.Servers).MaxConnections);
            Assert.Equal(80, Assert.Single(migrated.Servers).MaxPendingConnections);
            Assert.False(string.IsNullOrWhiteSpace(Assert.Single(migrated.Servers).TrustedCaPemBase64));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static string LegacyJson(string secret) => JsonSerializer.Serialize(new
    {
        serverHost = "127.0.0.1", serverPort = 7443, clientId = "same", useTls = false, secret,
        reconnect = new { initialDelaySeconds = 1, maxDelaySeconds = 30, permanentErrorDelaySeconds = 60 }
    });

    private static byte[] CreateIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=RelayLink-same", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.Export(X509ContentType.Pkcs12);
    }
}
