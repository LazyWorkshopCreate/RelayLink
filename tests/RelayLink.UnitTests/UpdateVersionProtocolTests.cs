using System.Diagnostics;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using RelayLink.Protocol;
using RelayLink.Server.Configuration;
using RelayLink.Server.Runtime;
using RelayLink.Testing;
using RelayLink.Transport;
using Xunit;

namespace RelayLink.UnitTests;

public sealed class UpdateVersionProtocolTests
{
    [Theory]
    [InlineData("0.0.0-alpha", "0.0.0-dev")]
    [InlineData("0.1.0-rc.9", "0.1.0-rc.10")]
    [InlineData("0.1.0-beta.18446744073709551616", "0.1.0-beta.18446744073709551617")]
    [InlineData("0.1.0-rc.10", "0.1.0")]
    [InlineData("0.1.0", "1.0.0")]
    [InlineData("1.0.0-9", "1.0.0-alpha")]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    public void SemVerOrdering(string lower, string higher) =>
        Assert.True(RelayLinkSemVer.Parse(lower)!.CompareTo(RelayLinkSemVer.Parse(higher)) < 0);

    [Theory]
    [InlineData("1.0.0.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-rc.01")]
    [InlineData("1.0.0-rc..1")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0\n")]
    public void RejectsNonSemVer(string value) => Assert.Null(RelayLinkSemVer.Parse(value));

    [Fact]
    public void VersionNormalizationPreservesStableAndStripsMetadata()
    {
        Assert.Equal("1.0.0", RelayLinkVersion.Normalize("v1.0.0+abcdef"));
        Assert.Equal("0.0.0-dev", RelayLinkVersion.Normalize("0.0.0-dev+abcdef"));
        Assert.Equal("0.0.0-dev", RelayLinkVersion.Normalize(null));
        Assert.Equal("1.0.0.0", RelayLinkVersion.Normalize("1.0.0.0"));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void UpdateFieldsAreOnlyVisibleToV5(byte version)
    {
        var register = new RegisterMessage("client", "fixture", "1.0.0")
        {
            UpdateCapability = true, Platform = new("linux-x64", "self-contained", "standalone", true)
        };
        var accepted = new RegisterAcceptedMessage(Guid.NewGuid(), "fixture", new("client", "Client", 1, 1, []), 15, 45)
        {
            UpdateCapability = true, ServerVersion = "1.0.0", UpdateServiceState = "enabled"
        };
        var received = JsonProtocolSerializer.Deserialize<RegisterMessage>(JsonProtocolSerializer.Serialize(register, version));
        var reply = JsonProtocolSerializer.Deserialize<RegisterAcceptedMessage>(JsonProtocolSerializer.Serialize(accepted, version));
        Assert.Equal(version == 5, received.UpdateCapability);
        Assert.Equal(version == 5, reply.UpdateCapability);
        Assert.Equal(version == 5 ? "linux-x64" : null, received.Platform?.RuntimeId);
        Assert.Equal(version == 5 ? "1.0.0" : null, reply.ServerVersion);
        Assert.Equal(version == 5 ? "enabled" : null, reply.UpdateServiceState);

        var old = JsonProtocolSerializer.Deserialize<RegisterMessage>("""{"clientId":"client","secret":"fixture","agentVersion":"1.0.0.0"}"""u8);
        Assert.False(old.UpdateCapability);
        Assert.Null(old.Platform);
        Assert.Null(JsonProtocolSerializer.Deserialize<RegisterAcceptedMessage>(JsonProtocolSerializer.Serialize(accepted with
        { ServerVersion = null, UpdateServiceState = null, UpdateCapability = false })).UpdateServiceState);
    }

    [Fact]
    public void BindFramesRetainInitialPayloadLimit()
    {
        Assert.Throws<ProtocolException>(() => FrameConstraints.ValidateLength(FrameType.BindUpdateDownload, ProtocolConstants.MaxInitialPayloadLength + 1));
        Assert.Throws<ProtocolException>(() => FrameConstraints.ValidateLength(FrameType.UpdateDownloadAccepted, ProtocolConstants.MaxInitialPayloadLength + 1));
        FrameConstraints.ValidateForWrite(new Frame(FrameType.UpdateStatusPush, new byte[ProtocolConstants.MaxInitialPayloadLength + 1]));
    }

    [Fact]
    public void ReleaseMatrixDoesNotFallbackToAnotherArchitecture()
    {
        Assert.Equal(9, UpdateAssets.ForVersion("1.0.0").Distinct().Count());
        Assert.Null(UpdateAssets.ForPlatform("1.0.0", false, "linux-arm64", "self-contained", "standalone"));
        Assert.Null(UpdateAssets.ForPlatform("1.0.0", true, "win-arm64", "self-contained", "windows-installer"));
        Assert.EndsWith(".zip", UpdateAssets.ForPlatform("1.0.0", true, "win-x64", "framework-dependent", "standalone"));
        Assert.EndsWith(".exe", UpdateAssets.ForPlatform("1.0.0", true, "win-x64", "framework-dependent", "windows-installer"));
    }

    [Fact]
    public void ConfigurationValidationDoesNotCreateDirectory()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        var settings = new UpdateConfiguration().Resolve(scratch.Path);
        Assert.True(settings.Enabled);
        Assert.Equal("LazyWorkshopCreate/RelayLink", settings.Repository);
        Assert.Equal("auto", settings.Channel);
        Assert.Equal("matchServer", settings.AgentTargetPolicy);
        Assert.Null(settings.StorageError);
        Assert.NotNull(settings.CacheDirectory);
        Assert.False(Directory.Exists(settings.CacheDirectory));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UpdateFilePermissions.GetEffectiveUserId(), UpdateFilePermissions.ReadUnixOwner(scratch.Path));
            Assert.Equal(0u, UpdateFilePermissions.ReadUnixOwner("/"));
        }
        Assert.Throws<ConfigurationException>(() => (settings with { Repository = "owner/.." }).Resolve(scratch.Path));
        Assert.Throws<ConfigurationException>(() => (settings with { CacheDirectory = Path.GetPathRoot(scratch.Path) }).Resolve(scratch.Path));
        Assert.Throws<ConfigurationException>(() => (settings with { CacheDirectory = AppContext.BaseDirectory }).Resolve(scratch.Path));
    }

    [Fact]
    public void UpdateDirectoryAclKeepsAdministratorReadAccess()
    {
        using var scratch = new TestDirectory(secureAncestry: true);
        var path = Path.Combine(scratch.Path, "updates");
        UpdateFilePermissions.PrepareDirectory(path);
        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(path).GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            var expected = new[] { identity.User!.Value, "S-1-5-18", "S-1-5-32-544" }.Distinct().Order().ToArray();
            Assert.True(acl.AreAccessRulesProtected);
            var rules = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            var actual = new List<string>();
            foreach (var rule in rules)
            {
                actual.Add(rule.IdentityReference.Value);
                Assert.True(rule.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
            }
            Assert.Equal(expected, actual.Order().ToArray());
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(path));
        }
    }

    [Theory]
    [InlineData(false, "linux-x64", "linux-systemd")]
    [InlineData(false, "win-x64", "windows-service")]
    [InlineData(true, "linux-x64", "linux-systemd")]
    [InlineData(true, "osx-arm64", "macos-launchd")]
    [InlineData(true, "win-x64", "windows-installer")]
    [InlineData(true, "win-x64", "windows-archive")]
    [InlineData(true, "linux-x64", "standalone")]
    [InlineData(false, "win-x64", "standalone")]
    public void CommandsStageAndCheckBeforeUse(bool agent, string rid, string kind)
    {
        const string version = "1.0.0";
        var platform = new RelayLinkPlatformInfo(rid, "self-contained", kind, kind == "standalone" ? null : "custom-service", true);
        var asset = Path.Combine(Path.GetTempPath(), "name with 'quotes'", UpdateAssets.ForPlatform(version, agent, rid, "self-contained", kind)!);
        var backup = new UpdateBackupTargets(Path.Combine(Path.GetTempPath(), "config's.json"),
            ClientsDirectory: agent ? null : Path.Combine(Path.GetTempPath(), "clients"),
            AuditDatabasePath: agent ? null : Path.Combine(Path.GetTempPath(), "audit.db"),
            HistoryDatabasePath: agent ? null : Path.Combine(Path.GetTempPath(), "history.db"),
            AutomationDatabasePath: agent ? null : Path.Combine(Path.GetTempPath(), "automation.db"),
            AgentStateDirectory: agent ? Path.Combine(Path.GetTempPath(), "state") : null);
        var commands = UpdateCommands.CreateCore(platform with { ServiceUser = "custom-user" }, agent, backup, version, asset,
            new string('a', 64), UpdateAssets.DefaultRepository, Path.Combine(Path.GetTempPath(), "install"),
            Environment.ProcessPath, () => true, () => true);
        Assert.NotEmpty(commands);
        foreach (var command in commands)
        {
            Assert.StartsWith("# 明文连接", command.Command);
            Assert.Contains("https://github.com/LazyWorkshopCreate/RelayLink/releases/tag/v1.0.0", command.Command);
            Assert.Contains("SHA256SUMS", command.Command);
            if (rid == "win-x64")
            {
                Assert.Matches("(?s)Copy-Item.*Get-FileHash.*(?:Expand-Archive|Start-Process)", command.Command);
                Assert.Contains("''quotes''", command.Command);
                Assert.Contains(kind == "standalone" ? "$env:LOCALAPPDATA" : "$env:ProgramData", command.Command);
                if (kind != "windows-installer")
                {
                    Assert.Matches("(?s)Get-Acl.*Assert-BackupReadable.*\\$next =.*(?:Stop-Service|手工停止)", command.Command);
                    Assert.Contains("$existed += (Test-Path", command.Command);
                    Assert.Contains(".relaylink-failed-$suffix", command.Command);
                    Assert.DoesNotContain("Join-Path $backup \"failed-", command.Command);
                }
                if (kind == "windows-installer") Assert.Contains("Remove-Item -LiteralPath $stage", command.Command);
                else Assert.Matches("(?s)Expand-Archive.*Package entry missing.*backup-bin.*Move-Item", command.Command);
            }
            else
            {
                Assert.Matches("(?s)cp.*(?:sha256sum|shasum).*tar -xzf.*backup-bin.*mv", command.Command);
                Assert.Contains("'\\''quotes'\\''", command.Command);
                Assert.Contains("/var/tmp", command.Command);
                Assert.Contains("rollback()", command.Command);
                Assert.Contains("$original.relaylink-failed-", command.Command);
                Assert.Contains("source_device=", command.Command);
                Assert.Contains("parent_device=", command.Command);
                Assert.DoesNotContain("backup-data/failed-", command.Command);
                Assert.Contains("rollback_failed=1", command.Command);
                if (kind == "linux-systemd")
                {
                    Assert.Contains("sudo -u 'custom-user'", command.Command);
                    Assert.Matches("(?s)stat -c '%u'.*stat -c '%a'.*NEXT=.*systemctl stop", command.Command);
                }
                if (kind == "macos-launchd")
                {
                    Assert.Contains("bootout system/com.relaylink.agent 2>/dev/null || true", command.Command);
                    Assert.Contains("if sudo launchctl print system/com.relaylink.agent >/dev/null 2>&1; then", command.Command);
                    Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(command.Command, "stop_launchd \\|\\| exit 1").Count);
                    Assert.Matches("(?m)^\\s*sudo launchctl bootstrap [^\\n&]+\\n\\s*sudo launchctl kickstart [^\\n&]+\\n\\s*trap - EXIT", command.Command);
                }
                if (kind == "standalone") Assert.DoesNotContain("sudo ", command.Command);
            }
            if (!agent)
            {
                Assert.Contains("audit.db-wal", command.Command);
                Assert.Contains("history.db-shm", command.Command);
                Assert.Contains("automation.db", command.Command);
                Assert.Contains("clients", command.Command);
            }
            if (kind == "standalone") Assert.DoesNotMatch("Stop-Service|systemctl|launchctl", command.Command);
        }
        Assert.Empty(UpdateCommands.Create(platform, agent, new("bad\nconfig"), version, asset, new string('a', 64)));
    }

    [Fact]
    public void DockerCommandPreservesHostDataRootAndVersion()
    {
        var platform = new RelayLinkPlatformInfo("linux-x64", "docker", "docker", null, true);
        var command = Assert.Single(UpdateCommands.Create(platform, false, new("/etc/relaylink/server.json"), "1.0.0"));
        Assert.Contains("RELAYLINK_VERSION='1.0.0'", command.Command);
        Assert.Contains("DATA_ROOT=\"${RELAYLINK_DOCKER_ROOT:-./.local/docker-server}\"", command.Command);
        Assert.Contains("-Upgrade -DataRoot \"$DATA_ROOT\"", command.Command);
        foreach (var option in new[] { "-ComposeFiles", "-ProjectName", "-EnvFile" }) Assert.Contains(option, command.Command);
        Assert.Contains(">&2", command.Command);
    }

    [Fact]
    public async Task PowerShellParserPreservesEverySingleQuoteAsOneLiteralArgument()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string path = @"C:\Program Files\O’Brien ‘test’ ‚a‛ 'b'\config.json";
        const string parser = """
            $parseErrors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseInput($env:RELAYLINK_PARSER_SOURCE, [ref]$null, [ref]$parseErrors)
            $pipeline = $ast.EndBlock.Statements[0]
            $command = $pipeline.PipelineElements[0]
            if ($parseErrors.Count -ne 0 -or $ast.EndBlock.Statements.Count -ne 1 -or
                $ast.ParamBlock -or $ast.BeginBlock -or $ast.ProcessBlock -or $ast.DynamicParamBlock -or $ast.CleanBlock -or
                $pipeline -isnot [System.Management.Automation.Language.PipelineAst] -or $pipeline.PipelineElements.Count -ne 1 -or
                $command -isnot [System.Management.Automation.Language.CommandAst] -or $command.Redirections.Count -or
                $command.CommandElements.Count -ne 2 -or
                @($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.PipelineAst] -or
                    $node -is [System.Management.Automation.Language.SubExpressionAst] }, $true)).Count -ne 1 -or
                $command.CommandElements[1] -isnot [System.Management.Automation.Language.StringConstantExpressionAst] -or
                $command.CommandElements[1].Value -cne $env:RELAYLINK_PARSER_EXPECTED) { exit 1 }
            """;
        await RunPowerShellAsync(parser, new Dictionary<string, string>
        {
            ["RELAYLINK_PARSER_SOURCE"] = "relaylink_parser_probe " + UpdateCommands.Ps(path),
            ["RELAYLINK_PARSER_EXPECTED"] = path
        });
    }

    [Fact]
    public async Task ComposeUpgradeReusesEnvironmentAndEveryCustomArgumentWithoutInitializing()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new TestDirectory(secureAncestry: true);
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "scripts", "start-server-compose.ps1")))
            root = root.Parent ?? throw new DirectoryNotFoundException("RelayLink repository was not found.");
        const string runner = """
            $ErrorActionPreference = 'Stop'
            $env:RELAYLINK_DOCKER_ROOT = Join-Path $env:RELAYLINK_SMOKE_ROOT 'existing'
            $env:RELAYLINK_VERSION = '1.0.0'
            $env:RELAYLINK_UID = '11111'
            $env:RELAYLINK_GID = '22222'
            $root = $env:RELAYLINK_DOCKER_ROOT
            $global:composeCalls = [Collections.Generic.List[object]]::new()
            function docker { $global:composeCalls.Add(@($args)); $global:LASTEXITCODE = 0 }
            $global:aclEdits = 0
            function icacls.exe { $global:aclEdits++; $global:LASTEXITCODE = 0 }
            try { & $env:RELAYLINK_COMPOSE_CHECK -Upgrade; throw 'Did not refuse initialisation' }
            catch {
                if ($_.Exception.Message -notlike "*$root*" -or (Test-Path -LiteralPath $root) -or $global:composeCalls.Count) { throw }
            }
            New-Item -ItemType Directory -Path (Join-Path $root 'config') | Out-Null
            Set-Content -LiteralPath (Join-Path $root 'config/server.json') -Value '{}'
            $base = Join-Path $env:RELAYLINK_SMOKE_ROOT 'base.yaml'
            $override = Join-Path $env:RELAYLINK_SMOKE_ROOT 'bridge.yaml'
            $envFile = Join-Path $env:RELAYLINK_SMOKE_ROOT 'test.env'
            foreach ($path in @($base, $override, $envFile)) { Set-Content -LiteralPath $path -Value '' }
            & $env:RELAYLINK_COMPOSE_CHECK -Upgrade -ComposeFiles @($base, $override) -ProjectName 'fixture' -EnvFile $envFile
            $prefix = @('compose', '-f', $base, '-f', $override, '--project-name', 'fixture', '--env-file', $envFile)
            if ($global:composeCalls.Count -ne 5) { throw 'Expected version, build, run, up and ps' }
            for ($i = 1; $i -lt $global:composeCalls.Count; $i++) {
                if (($global:composeCalls[$i][0..8] -join '|') -cne ($prefix -join '|')) { throw 'Lost Compose parameters' }
            }
            if ($env:RELAYLINK_DOCKER_ROOT -cne $root -or $env:RELAYLINK_UID -ne '11111' -or $env:RELAYLINK_GID -ne '22222') {
                throw 'Original Compose environment was lost'
            }
            function docker {
                if ($args -join ' ' -eq 'compose version') { Remove-Item -LiteralPath (Join-Path $root 'config/server.json') }
                else { throw 'Upgrade continued after the configuration disappeared' }
                $global:LASTEXITCODE = 0
            }
            $global:aclEdits = 0
            $global:mkdirCalls = 0
            function New-Item { $global:mkdirCalls++; throw 'Upgrade created a data directory' }
            function Read-Host { throw 'Upgrade entered interactive initialization' }
            try { & $env:RELAYLINK_COMPOSE_CHECK -Upgrade; throw 'Did not reject a disappearing configuration' }
            catch {
                if ($_.Exception.Message -notlike "*Cannot upgrade without server.json*$root*" -or
                    (Test-Path -LiteralPath (Join-Path $root 'config/server.json')) -or $global:aclEdits -ne 0 -or $global:mkdirCalls -ne 0) { throw }
            }
            """;
        await RunPowerShellAsync(runner, new Dictionary<string, string>
        {
            ["RELAYLINK_COMPOSE_CHECK"] = Path.Combine(root.FullName, "scripts", "start-server-compose.ps1"),
            ["RELAYLINK_SMOKE_ROOT"] = fixture.Path
        });
    }

    private static async Task RunPowerShellAsync(string source, IReadOnlyDictionary<string, string> environment)
    {
        var invocation = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(source)) }
        };
        foreach (var pair in environment) invocation.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(invocation)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        await process.WaitForExitAsync(deadline.Token);
        Assert.True(process.ExitCode == 0, await stderr);
    }

    [Fact]
    public void PlatformIdentityRequiresTheActualServiceProcessAndCanonicalInstaller()
    {
        Assert.False(RelayLinkPlatformInfo.HasDockerCgroup(() => throw new UnauthorizedAccessException()));
        Assert.True(RelayLinkPlatformInfo.HasDockerCgroup(() => ["0::/docker/fixture"]));
        Assert.Equal("windows-archive", RelayLinkPlatformInfo.WindowsAgentInstallKind("CustomRelay", true));
        Assert.Equal("windows-installer", RelayLinkPlatformInfo.WindowsAgentInstallKind("relaylinkagent", true));
        Assert.False(RelayLinkPlatformInfo.IsLaunchdIdentity(null));
        Assert.False(RelayLinkPlatformInfo.IsLaunchdIdentity("_relaylink-agent"));
        Assert.True(RelayLinkPlatformInfo.IsLaunchdIdentity("com.relaylink.agent"));
        const string executable = "/opt/relaylink/Server";
        const string output = "MainPID=321\nExecStart={ path=/opt/relaylink/Server ; }\nUser=service-user\n";
        Assert.Equal(("custom.service", "service-user"),
            RelayLinkPlatformInfo.ParseSystemdIdentity("custom.service", output, executable, 321, "fallback"));
        Assert.Equal(("custom.service", "root"),
            RelayLinkPlatformInfo.ParseSystemdIdentity("custom.service", output.Replace("User=service-user", "User="), executable, 321, "root"));
        Assert.Null(RelayLinkPlatformInfo.ParseSystemdIdentity("custom.service", output, executable, 322, "fallback"));
        Assert.Null(RelayLinkPlatformInfo.ParseSystemdIdentity("custom.service", output, executable + "-other", 321, "fallback"));
    }

    [Fact]
    public void UnixOwnershipAndMacAliasesOnlyAcceptTheExpectedOwnerAndSystemLinks()
    {
        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Assert.True(UpdateFilePermissions.IsPrivateUnixDirectory(privateMode, 10001, 10001));
        Assert.False(UpdateFilePermissions.IsPrivateUnixDirectory(privateMode, 0, 10001));
        Assert.False(UpdateFilePermissions.IsPrivateUnixDirectory(privateMode & ~UnixFileMode.UserWrite, 10001, 10001));
        Assert.False(UpdateFilePermissions.IsPrivateUnixDirectory(privateMode | UnixFileMode.GroupRead | UnixFileMode.OtherExecute, 10001, 10001));
        Assert.Equal("/private/var/lib/relaylink/updates",
            UpdateFilePermissions.ResolveMacSystemAlias("/var/lib/relaylink/updates", alias => "private" + alias));
        Assert.Equal("/var/lib/relaylink/updates",
            UpdateFilePermissions.ResolveMacSystemAlias("/var/lib/relaylink/updates", _ => "elsewhere"));
        Assert.Equal("/var-other/relaylink", UpdateFilePermissions.ResolveMacSystemAlias("/var-other/relaylink", _ => throw new InvalidOperationException()));

        if (OperatingSystem.IsWindows()) return;
        using var fixture = new TestDirectory(secureAncestry: true);
        var path = Path.Combine(fixture.Path, "public");
        Directory.CreateDirectory(path);
        const UnixFileMode publicMode = privateMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(path, publicMode);
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateDirectory(path));
        Assert.Throws<IOException>(() => UpdateFilePermissions.PrepareDirectory(path));
        Assert.Equal(publicMode, File.GetUnixFileMode(path));
        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        File.SetUnixFileMode(path, readOnly);
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateDirectory(path));
        Assert.Throws<IOException>(() => UpdateFilePermissions.PrepareDirectory(path));
        Assert.Equal(readOnly, File.GetUnixFileMode(path));
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal("/private/var/lib/relaylink", UpdateFilePermissions.ResolveMacSystemAlias("/var/lib/relaylink"));
            UpdateFilePermissions.EnsureNoLinks("/var");
            Assert.Throws<ArgumentException>(() => UpdateFilePermissions.ValidateDirectory("/var/tmp"));
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void WindowsServiceAccountBindsAcrossTheProtectedDataChain()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new TestDirectory(secureAncestry: true);
        using var identity = WindowsIdentity.GetCurrent();
        var operatorSid = identity.User!;
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var service = operatorSid.IsWellKnown(WellKnownSidType.LocalServiceSid)
            ? new SecurityIdentifier("S-1-5-80-1-2-3-4-5")
            : new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var otherService = operatorSid.IsWellKnown(WellKnownSidType.NetworkServiceSid)
            ? new SecurityIdentifier("S-1-5-80-6-7-8-9-10")
            : new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var programData = Directory.CreateDirectory(Path.Combine(fixture.Path, "ProgramData"));
        var children = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var ancestorWrite = new FileSystemAccessRule(users, FileSystemRights.Write,
            InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow);
        var inheritedAcl = programData.GetAccessControl();
        inheritedAcl.AddAccessRule(ancestorWrite);
        programData.SetAccessControl(inheritedAcl);
        var relayLink = Directory.CreateDirectory(Path.Combine(programData.FullName, "RelayLink"));
        var agent = Directory.CreateDirectory(Path.Combine(relayLink.FullName, "Agent"));
        var updates = Path.Combine(agent.FullName, "updates");
        Assert.Contains(relayLink.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => rule.IsInherited && users.Equals(rule.IdentityReference) && (rule.FileSystemRights & FileSystemRights.Write) != 0);
        Protect(agent, service);

        var serviceOwned = true;
        // Keep the fixture accessible without elevation. The real descriptors are read from disk and
        // their owner fields are substituted with the Windows service and administrator test identities.
        DirectorySecurity Read(DirectoryInfo directory)
        {
            if (!directory.FullName.StartsWith(fixture.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                var safe = new DirectorySecurity();
                safe.SetOwner(administrators);
                safe.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
                if (directory.Parent is null)
                {
                    // Like a Windows volume root: protected, shared traversal, no power to replace the application directory.
                    safe.SetAccessRuleProtection(true, false);
                    safe.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
                }
                return safe;
            }
            var disk = directory.GetAccessControl();
            var view = new DirectorySecurity();
            view.SetAccessRuleProtection(disk.AreAccessRulesProtected, false);
            view.SetOwner(directory.FullName == updates && serviceOwned ? service : administrators);
            foreach (FileSystemAccessRule rule in disk.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (!operatorSid.Equals(rule.IdentityReference))
                    view.AddAccessRule(new FileSystemAccessRule(rule.IdentityReference, rule.FileSystemRights,
                        rule.InheritanceFlags, rule.PropagationFlags, rule.AccessControlType));
            return view;
        }

        void Validate(SecurityIdentifier principal, bool checkOnly) => UpdateFilePermissions.ValidateWindowsAncestors(updates,
            Path.GetTempPath(), principal, checkOnly, Read);
        Validate(service, false);
        Validate(administrators, true);
        var created = Directory.CreateDirectory(updates);
        Protect(created, service);
        Validate(service, false);
        Validate(administrators, true);
        serviceOwned = false;
        Validate(service, false);
        Validate(administrators, true);
        Assert.Throws<IOException>(() => Validate(administrators, false));

        Protect(agent, service, otherService);
        Assert.Throws<IOException>(() => Validate(administrators, true));
        Protect(agent, service, new SecurityIdentifier("S-1-5-80-6-7-8-9-10"));
        Assert.Throws<IOException>(() => Validate(administrators, true));
        Protect(agent, service);
        var parentAcl = relayLink.GetAccessControl();
        parentAcl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
        relayLink.SetAccessControl(parentAcl);
        Assert.Throws<IOException>(() => Validate(administrators, true));
        Assert.Throws<IOException>(() => Validate(service, false));

        void Protect(DirectoryInfo directory, params SecurityIdentifier[] allowed)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in allowed.Concat([operatorSid, administrators]).Distinct())
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, children, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ManagedInstallRejectsInheritedWritesExceptTheCreatorOwnerPlaceholder()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(secureAncestry: true);
        using var identity = WindowsIdentity.GetCurrent();
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var creator = new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);
        var ordinary = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var acl = new DirectorySecurity();
        acl.SetOwner(administrators);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
        FileSystemAccessRule InheritWrite(SecurityIdentifier sid) => new(sid, FileSystemRights.Write,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow);
        acl.AddAccessRule(InheritWrite(creator));
        UpdateFilePermissions.ValidateWindowsSecurity(acl, identity.User, true, false, true, false);
        acl.AddAccessRule(InheritWrite(ordinary));
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateWindowsSecurity(acl, identity.User, true, false, true, false));
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateWindowsSecurity(acl, identity.User, false, false, true, false));

        const string version = "1.0.0";
        var install = Directory.CreateDirectory(Path.Combine(directory.Path, "install")).FullName;
        var asset = Path.Combine(directory.Path, UpdateAssets.ForPlatform(version, false, "win-x64", "self-contained", "windows-service")!);
        var platform = new RelayLinkPlatformInfo("win-x64", "self-contained", "windows-service", "fixture", true);
        var command = Assert.Single(UpdateCommands.CreateCore(platform, false, new(Path.Combine(directory.Path, "server.json")), version,
            asset, new string('a', 64), null, install, "dotnet", () => true, () => false));
        Assert.Contains("New-PrivateUpdateDirectory $next", command.Command);
        Assert.Contains("'S-1-3-0'", command.Command);
        await RunPowerShellAsync("""
            $ErrorActionPreference = 'Stop'
            function Get-Acl([string]$LiteralPath) {
                $acl = [Security.AccessControl.DirectorySecurity]::new()
                $acl.SetSecurityDescriptorSddlForm($env:RELAYLINK_TEST_ACL)
                $acl
            }
            function Stop-Service { throw 'Unexpected service stop' }
            try { & ([scriptblock]::Create($env:RELAYLINK_TEST_UPGRADE)); throw 'Unexpected staging' }
            catch { if ($_.Exception.Message -notlike '安装路径存在非受信任主体的修改权限*') { throw } }
            exit 0
            """, new Dictionary<string, string>
        {
            ["RELAYLINK_TEST_ACL"] = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access),
            ["RELAYLINK_TEST_UPGRADE"] = command.Command
        });
    }

    [Fact]
    public void CaseInsensitivePathPolicyRejectsCaseOnlyAlternatives()
    {
        var prefix = Path.Combine(Path.GetTempPath(), "RelayLink", "Install");
        var child = Path.Combine(Path.GetTempPath(), "relaylink", "install", "updates");
        Assert.True(UpdateFilePermissions.Contains(prefix, child, UpdateFilePermissions.GetPathComparison(caseInsensitive: true)));
        Assert.False(UpdateFilePermissions.Contains(prefix, child, UpdateFilePermissions.GetPathComparison(caseInsensitive: false)));
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), UpdateFilePermissions.Contains(prefix, child));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void WindowsServiceOwnedDirectoryPolicyRequiresProtectedAclAndAnElevatedCheck()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!;
        var service = current.IsWellKnown(WellKnownSidType.LocalServiceSid)
            ? new SecurityIdentifier("S-1-5-80-1-2-3-4-5")
            : new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var administrator = new SecurityIdentifier("S-1-5-21-111-222-333-500");
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var dir = new DirectorySecurity();
        dir.SetOwner(service);
        dir.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { service, system, admins, administrator })
            dir.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        Assert.True(UpdateFilePermissions.IsWindowsPrivilegedAccount(administrator));
        UpdateFilePermissions.ValidateWindowsSecurity(dir, current, nearest: true, privateTarget: true, protectedInstall: false, administrator: true);
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateWindowsSecurity(dir, current, true, true, false, administrator: false));

        dir.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadData, AccessControlType.Allow));
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateWindowsSecurity(dir, current, true, true, false, administrator: true));
        dir.RemoveAccessRuleAll(new FileSystemAccessRule(users, FileSystemRights.ReadData, AccessControlType.Allow));
        dir.SetAccessRuleProtection(false, false);
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateWindowsSecurity(dir, current, true, true, false, administrator: true));
        dir.SetAccessRuleProtection(true, false);
        dir.SetOwner(users);
        Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateWindowsSecurity(dir, current, true, true, false, administrator: true));
        dir.SetOwner(administrator);
        dir.RemoveAccessRuleAll(new FileSystemAccessRule(service, FileSystemRights.FullControl, AccessControlType.Allow));
        UpdateFilePermissions.ValidateWindowsSecurity(dir, current, nearest: true, privateTarget: true, protectedInstall: false, administrator: false);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task WindowsServerSecretsGrantServiceSystemAndAdministratorsWithoutLooseWarnings()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(secureAncestry: true);
        var configuration = Path.Combine(directory.Path, "server.json");
        await SecretFilePermissions.WriteTextAsync(configuration, "fixture", overwrite: false, CancellationToken.None);
        var data = Path.Combine(directory.Path, "private-data");
        var database = Path.Combine(data, "state.db");
        SecretFilePermissions.PrepareDatabase(database);
        using var identity = WindowsIdentity.GetCurrent();
        var expected = new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) }.Distinct().ToHashSet();
        FileSystemSecurity[] descriptors = [new FileInfo(configuration).GetAccessControl(), new DirectoryInfo(data).GetAccessControl(),
            new FileInfo(database).GetAccessControl()];
        foreach (var acl in descriptors)
        {
            Assert.True(acl.AreAccessRulesProtected);
            Assert.True(expected.SetEquals(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Allow).Select(rule => (SecurityIdentifier)rule.IdentityReference)));
        }
        Assert.Empty(SecretFilePermissions.FindLoose([configuration, data, database]));
    }

    [Fact]
    public void BackupCommandsBlockOverlappingLogsCachesAndLinkedPaths()
    {
        using var directory = new TestDirectory(secureAncestry: true);
        const string version = "1.0.0";
        var platform = new RelayLinkPlatformInfo("linux-x64", "self-contained", "linux-systemd", "relaylink.service", true)
        { ServiceUser = "root" };
        var install = Path.Combine(directory.Path, "program");
        var config = Path.Combine(directory.Path, "config", "server.json");
        var clients = Path.Combine(directory.Path, "clients");
        var asset = Path.Combine(directory.Path, UpdateAssets.ForPlatform(version, false, "linux-x64", "self-contained", "linux-systemd")!);
        UpdateCommand Create(UpdateBackupTargets targets, RelayLinkPlatformInfo shape) =>
            Assert.Single(UpdateCommands.CreateCore(shape, false, targets, version, asset, new string('a', 64), null, install,
                "/opt/relaylink/RelayLink.Server", () => true, () => true));
        Assert.Equal("人工升级指引", Create(new(config, ClientsDirectory: directory.Path), platform).Title);
        Assert.Equal("人工升级指引", Create(new(config, ClientsDirectory: clients, LogDirectory: Path.Combine(clients, "logs")), platform).Title);
        Assert.Equal("人工升级指引", Create(new(config, ClientsDirectory: clients, CacheDirectory: directory.Path), platform).Title);
        Assert.Equal("人工升级指引", Create(new(config, ClientsDirectory: clients), platform with { ServiceUser = null }).Title);
        var root = Create(new(config, ClientsDirectory: clients), platform);
        Assert.NotEqual("人工升级指引", root.Title);
        Assert.DoesNotContain("sudo -u", root.Command);
        Assert.Contains("sudo \"$INSTALL\"/", root.Command);
        if (!OperatingSystem.IsWindows())
        {
            var linked = Path.Combine(directory.Path, "linked");
            Directory.CreateSymbolicLink(linked, clients);
            Assert.Equal("人工升级指引", Create(new(config, ClientsDirectory: linked), platform).Title);
        }
    }

    [Fact]
    public async Task WindowsArchiveRollbackRestoresBackupsAndIsolatesNewFilesBesideTheirSources()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory(secureAncestry: true);
        var install = Directory.CreateDirectory(Path.Combine(directory.Path, "install")).FullName;
        var unpack = Directory.CreateDirectory(Path.Combine(directory.Path, "fixture-payload")).FullName;
        var config = Path.Combine(directory.Path, "server.json");
        var clients = Path.Combine(directory.Path, "clients");
        var db = Path.Combine(directory.Path, "new.db");
        var privateData = Directory.CreateDirectory(Path.Combine(directory.Path, "existing-data"));
        var privateKey = new FileInfo(Path.Combine(privateData.FullName, "restricted.key"));
        await File.WriteAllTextAsync(privateKey.FullName, "original protected fixture");
        using var identity = WindowsIdentity.GetCurrent();
        var secretAcl = new FileSecurity();
        secretAcl.SetAccessRuleProtection(true, false);
        secretAcl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        privateKey.SetAccessControl(secretAcl);
        var broad = privateData.GetAccessControl();
        broad.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit,
            PropagationFlags.None, AccessControlType.Allow));
        privateData.SetAccessControl(broad);
        const AccessControlSections descriptor = AccessControlSections.Access | AccessControlSections.Owner;
        var originalAcl = privateKey.GetAccessControl(descriptor).GetSecurityDescriptorSddlForm(descriptor);
        await File.WriteAllTextAsync(Path.Combine(install, "original.txt"), "program");
        await File.WriteAllTextAsync(Path.Combine(unpack, "RelayLink.Server.dll"), "replacement");
        await File.WriteAllTextAsync(config, "original configuration");
        const string version = "1.0.0";
        var platform = new RelayLinkPlatformInfo("win-x64", "self-contained", "standalone", null, true);
        var asset = Path.Combine(directory.Path, UpdateAssets.ForPlatform(version, false, "win-x64", "self-contained", "standalone")!);
        System.IO.Compression.ZipFile.CreateFromDirectory(unpack, asset);
        using var archive = File.OpenRead(asset);
        var sha = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(archive));
        var command = Assert.Single(UpdateCommands.CreateCore(platform, false, new(config, clients, db, AgentStateDirectory: privateData.FullName), version, asset, sha,
            null, install, "dotnet", () => false, () => UpdateFilePermissions.IsSafeStandaloneInstall(install)));
        Assert.NotEqual("人工升级指引", command.Title);
        const string runner = """
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $env:LOCALAPPDATA = $env:RELAYLINK_ROLLBACK_ROOT
            $script = [scriptblock]::Create($env:RELAYLINK_ROLLBACK_COMMAND)
            function Read-Host { 'STOPPED' }
            function dotnet {
                Set-Content -LiteralPath (Join-Path $env:LOCALAPPDATA 'server.json') -Value 'partially migrated'
                New-Item -ItemType Directory -Path (Join-Path $env:LOCALAPPDATA 'clients') | Out-Null
                Set-Content -LiteralPath (Join-Path $env:LOCALAPPDATA 'new.db') -Value 'new data'
                Set-Content -LiteralPath (Join-Path $env:LOCALAPPDATA 'existing-data/restricted.key') -Value 'partially changed'
                $global:LASTEXITCODE = 1
            }
            try { & $script; throw 'Expected the fixture config check to fail' }
            catch {
                if ($_.Exception.Message -ne 'Config check failed') {
                    [Console]::Error.WriteLine($_.Exception.ToString() + [Environment]::NewLine + $_.ScriptStackTrace)
                    exit 1
                }
            }
            exit 0
            """;
        await RunPowerShellAsync(runner, new Dictionary<string, string>
        {
            ["RELAYLINK_ROLLBACK_ROOT"] = directory.Path,
            ["RELAYLINK_ROLLBACK_COMMAND"] = command.Command
        });
        Assert.Equal("original configuration", await File.ReadAllTextAsync(config));
        Assert.Equal("original protected fixture", await File.ReadAllTextAsync(privateKey.FullName));
        var restoredAcl = privateKey.GetAccessControl(descriptor);
        Assert.True(restoredAcl.AreAccessRulesProtected);
        Assert.Equal(originalAcl, restoredAcl.GetSecurityDescriptorSddlForm(descriptor));
        Assert.True(File.Exists(Path.Combine(install, "original.txt")));
        Assert.False(File.Exists(Path.Combine(install, "RelayLink.Server.dll")));
        Assert.False(Directory.Exists(clients));
        Assert.False(File.Exists(db));
        Assert.Single(Directory.EnumerateDirectories(directory.Path, "clients.relaylink-failed-*"));
        Assert.Single(Directory.EnumerateFiles(directory.Path, "new.db.relaylink-failed-*"));
    }

    [Fact]
    public async Task UnixArchiveRollbackRestoresBackupsAndIsolatesNewFilesBesideTheirSources()
    {
        if (OperatingSystem.IsWindows()) return;
        using var directory = new TestDirectory();
        var path = UpdateFilePermissions.ResolveMacSystemAlias(directory.Path);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var install = Directory.CreateDirectory(Path.Combine(path, "install")).FullName;
        var unpack = Directory.CreateDirectory(Path.Combine(path, "fixture-payload")).FullName;
        var sources = Directory.CreateDirectory(Path.Combine(path, "data")).FullName;
        var config = Path.Combine(sources, "agent.json");
        var state = Path.Combine(sources, "state");
        var db = Path.Combine(sources, "new.db");
        await File.WriteAllTextAsync(Path.Combine(install, "original.txt"), "program", token);
        await File.WriteAllTextAsync(config, "original configuration", token);
        await File.WriteAllTextAsync(Path.Combine(unpack, "RelayLink.Agent"), """
            #!/bin/sh
            printf 'partially migrated' > "$RELAYLINK_UNIX_ROLLBACK_DATA/agent.json"
            mkdir "$RELAYLINK_UNIX_ROLLBACK_DATA/state"
            printf 'new data' > "$RELAYLINK_UNIX_ROLLBACK_DATA/new.db"
            exit 1
            """, token);
        await File.WriteAllTextAsync(Path.Combine(unpack, "RelayLink.Agent.ConfigMigrator"), "#!/bin/sh\nexit 0\n", token);
        if (OperatingSystem.IsMacOS())
            await File.WriteAllTextAsync(Path.Combine(unpack, "start-relaylink-agent.sh"), "#!/bin/sh\nexit 0\n", token);
        const string version = "1.0.0";
        var rid = OperatingSystem.IsMacOS() ? "osx-x64" : "linux-x64";
        var platform = new RelayLinkPlatformInfo(rid, "self-contained", "standalone", null, true);
        var asset = Path.Combine(path, UpdateAssets.ForPlatform(version, true, rid, "self-contained", "standalone")!);
        using (var tar = Process.Start(new ProcessStartInfo("tar")
        {
            UseShellExecute = false, ArgumentList = { "-czf", asset, "-C", unpack, "." }
        })!)
        {
            await tar.WaitForExitAsync(token);
            Assert.Equal(0, tar.ExitCode);
        }
        await using var archive = File.OpenRead(asset);
        var sha = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(archive, token));
        var command = Assert.Single(UpdateCommands.CreateCore(platform, true, new(config, AuditDatabasePath: db, AgentStateDirectory: state),
            version, asset, sha, null, install, "/opt/relaylink/RelayLink.Agent", () => false,
            () => UpdateFilePermissions.IsSafeStandaloneInstall(install)));
        Assert.NotEqual("人工升级指引", command.Title);
        var start = new ProcessStartInfo("sh")
        {
            UseShellExecute = false, ArgumentList = { "-c", command.Command }, RedirectStandardInput = true, RedirectStandardError = true
        };
        start.Environment["RELAYLINK_UNIX_ROLLBACK_DATA"] = sources;
        start.Environment["TMPDIR"] = path;
        using var runner = Process.Start(start)!;
        var error = runner.StandardError.ReadToEndAsync(token);
        await runner.StandardInput.WriteLineAsync("STOPPED");
        await runner.WaitForExitAsync(token);
        Assert.Equal(1, runner.ExitCode);
        Assert.Contains("请核对服务", await error);
        Assert.Equal("original configuration", await File.ReadAllTextAsync(config, token));
        Assert.True(File.Exists(Path.Combine(install, "original.txt")));
        Assert.False(Directory.Exists(state));
        Assert.False(File.Exists(db));
        Assert.Single(Directory.EnumerateDirectories(sources, "state.relaylink-failed-*"));
        Assert.Single(Directory.EnumerateFiles(sources, "new.db.relaylink-failed-*"));

        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")) return;
        var mountCommand = Assert.Single(UpdateCommands.CreateCore(platform, true, new(config, ClientsDirectory: "/dev/shm"),
            version, asset, sha, null, install, "/opt/relaylink/RelayLink.Agent", () => false,
            () => UpdateFilePermissions.IsSafeStandaloneInstall(install)));
        var mountProbe = new ProcessStartInfo("sh")
        {
            UseShellExecute = false, ArgumentList = { "-c", mountCommand.Command }, RedirectStandardInput = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        mountProbe.Environment["TMPDIR"] = path;
        using var mounted = Process.Start(mountProbe)!;
        var mountError = mounted.StandardError.ReadToEndAsync(token);
        var mountOutput = mounted.StandardOutput.ReadToEndAsync(token);
        await mounted.WaitForExitAsync(token);
        Assert.Equal(1, mounted.ExitCode);
        Assert.Contains("备份源是独立挂载点", await mountError);
        Assert.DoesNotContain("手工停止", await mountOutput);
        Assert.True(File.Exists(Path.Combine(install, "original.txt")));
    }

    [Fact]
    public void LocalConfigInTheInstallDirectoryCanDisableOrDegradeUpdates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "agent.json");
        Assert.Null(new RelayLink.Agent.AgentUpdateConfiguration { Enabled = false }.ResolveDirectory(path));
        Assert.Null(new RelayLink.Agent.AgentUpdateConfiguration().ResolveDirectory(path));
        Assert.Null(new UpdateConfiguration { Enabled = false }.Resolve(AppContext.BaseDirectory).CacheDirectory);
        Assert.Equal("update_directory_inside_install", new UpdateConfiguration().Resolve(AppContext.BaseDirectory).StorageError);
        Assert.Throws<ConfigurationException>(() => new UpdateConfiguration { CacheDirectory = AppContext.BaseDirectory }.Resolve(Path.GetTempPath()));
    }

    [Fact]
    public void StorageValidationRefusesExistingSharedDirectoryAndLeavesPermissionsIntact()
    {
        using var fixture = new TestDirectory(secureAncestry: true);
        var shared = Path.Combine(fixture.Path, "shared");
        UpdateFilePermissions.PrepareDirectory(shared);
        if (OperatingSystem.IsWindows())
        {
            var directory = new DirectoryInfo(shared);
            var acl = directory.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify | FileSystemRights.DeleteSubdirectoriesAndFiles, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(acl);
            var original = directory.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            Assert.Throws<IOException>(() => UpdateFilePermissions.PrepareDirectory(shared));
            Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateDirectory(Path.Combine(shared, "nested", "updates")));
            Assert.Equal(original, directory.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
        else
        {
            var original = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite;
            File.SetUnixFileMode(shared, original);
            Assert.Throws<IOException>(() => UpdateFilePermissions.PrepareDirectory(shared));
            Assert.Throws<IOException>(() => UpdateFilePermissions.ValidateDirectory(Path.Combine(shared, "nested", "updates")));
            Assert.Equal(original, File.GetUnixFileMode(shared));
        }
        Assert.False(Directory.Exists(Path.Combine(shared, "nested")));
    }
}
