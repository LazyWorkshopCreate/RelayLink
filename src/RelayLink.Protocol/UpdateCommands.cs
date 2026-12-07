namespace RelayLink.Protocol;

public sealed record UpdateCommand(string Title, string Shell, string Command, string? Notes = null);

public sealed record UpdateBackupTargets(string ConfigurationPath, string? ClientsDirectory = null,
    string? AuditDatabasePath = null, string? HistoryDatabasePath = null, string? AutomationDatabasePath = null,
    string? AgentStateDirectory = null, string? CacheDirectory = null, string? LogDirectory = null)
{
    internal IEnumerable<string> Paths()
    {
        yield return ConfigurationPath;
        if (ClientsDirectory is not null) yield return ClientsDirectory;
        if (AgentStateDirectory is not null) yield return AgentStateDirectory;
        foreach (var database in new[] { AuditDatabasePath, HistoryDatabasePath, AutomationDatabasePath }.OfType<string>())
        {
            yield return database;
            yield return database + "-wal";
            yield return database + "-shm";
        }
    }
}

public static class UpdateCommands
{
    public static IReadOnlyList<UpdateCommand> Create(RelayLinkPlatformInfo platform, bool agent, UpdateBackupTargets backup,
        string version, string? assetPath = null, string? sha256 = null, string? trustedRepository = null, string? installationDirectory = null)
    {
        var install = Path.TrimEndingDirectorySeparator(installationDirectory ?? AppContext.BaseDirectory);
        return CreateCore(platform, agent, backup, version, assetPath, sha256, trustedRepository, install,
            Environment.ProcessPath, () => UpdateFilePermissions.IsProtectedInstall(install),
            () => UpdateFilePermissions.IsSafeStandaloneInstall(install));
    }

    internal static IReadOnlyList<UpdateCommand> CreateCore(RelayLinkPlatformInfo platform, bool agent, UpdateBackupTargets backup,
        string version, string? assetPath, string? sha256, string? trustedRepository, string install, string? executable,
        Func<bool> isProtectedInstall, Func<bool> isSafeStandaloneInstall)
    {
        if (!UpdateAssets.IsCanonicalVersion(version)) return [];
        if (platform.InstallKind == "docker")
            return [new("在宿主机重建 Docker Compose 服务", "sh", $$"""
                # 先备份原配置与 SQLite（包括存在的 -wal 和 -shm）。保留 RELAYLINK_UID / RELAYLINK_GID。
                # 如有自定义配置，请附带原来的 -ComposeFiles、-ProjectName、-EnvFile。
                (
                    DATA_ROOT="${RELAYLINK_DOCKER_ROOT:-./.local/docker-server}"
                    if [ ! -f "$DATA_ROOT/config/server.json" ]; then
                        printf '%s\n' "未找到现有配置 $DATA_ROOT/config/server.json，请设置原部署的 RELAYLINK_DOCKER_ROOT。" >&2
                        exit 1
                    fi
                    git fetch --tags && git checkout {{Sh("v" + version)}} &&
                    RELAYLINK_VERSION={{Sh(version)}} pwsh ./scripts/start-server-compose.ps1 -Upgrade -DataRoot "$DATA_ROOT"
                )
                """)];

        var name = UpdateAssets.ForPlatform(version, agent, platform.RuntimeId, platform.DeploymentMode, platform.InstallKind);
        if (assetPath is null || !UpdateAssets.IsSha256(sha256) || name is null || name != Path.GetFileName(assetPath) || executable is null)
            return [];
        install = UpdateFilePermissions.ResolveMacSystemAlias(install);
        var paths = backup.Paths().Select(UpdateFilePermissions.ResolveMacSystemAlias)
            .Distinct(UpdateFilePermissions.PathComparer).ToArray();
        if (paths.Concat([executable, install, assetPath, platform.ServiceName ?? "", backup.CacheDirectory ?? "", backup.LogDirectory ?? ""])
            .Any(path => path.Any(char.IsControl))) return [];
        if (platform.InstallKind != "standalone" && string.IsNullOrEmpty(platform.ServiceName)) return [];

        var warning = "";
        if (trustedRepository is not null)
        {
            if (!UpdateAssets.IsRepository(trustedRepository)) return [];
            warning = $"# 明文连接取得的文件必须先与 https://github.com/{trustedRepository}/releases/tag/v{version} 的 SHA256SUMS 独立复核。\n";
        }
        var windows = platform.RuntimeId.StartsWith("win-", StringComparison.Ordinal);
        var cacheDirectory = backup.CacheDirectory is { } cache ? UpdateFilePermissions.ResolveMacSystemAlias(cache) : null;
        var logDirectory = backup.LogDirectory is { } log ? UpdateFilePermissions.ResolveMacSystemAlias(log) : null;
        if (paths.Any(path => Overlaps(install, path) || cacheDirectory is not null && Overlaps(cacheDirectory, path) ||
            logDirectory is not null && Overlaps(logDirectory, path)) ||
            cacheDirectory is not null && Overlaps(install, cacheDirectory) ||
            logDirectory is not null && Overlaps(install, logDirectory))
            return Manual("安装目录、备份路径、缓存或日志存在重叠。请按部署说明将数据迁移到独立路径后升级。");
        try
        {
            foreach (var source in paths) UpdateFilePermissions.EnsureNoLinks(source);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return Manual("备份路径包含符号链接、联接点或无法验证的目录。请确认真实路径并手工备份后升级。");
        }
        if (!(platform.InstallKind == "standalone" ? isSafeStandaloneInstall() : isProtectedInstall()))
            return Manual("安装目录或祖先权限未通过校验。请按部署说明手工迁移到受保护目录后升级。");
        if (platform.InstallKind == "linux-systemd" && !RelayLinkPlatformInfo.IsServiceUser(platform.ServiceUser))
            return Manual("无法核实 systemd 服务账号。请确认服务身份后按部署说明手工升级。");

        bool Overlaps(string first, string second) =>
            UpdateFilePermissions.Contains(first, second) || UpdateFilePermissions.Contains(second, first);

        var component = agent ? "RelayLink.Agent" : "RelayLink.Server";
        var dotnet = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? executable : null;
        var entry = component + (dotnet is not null ? ".dll" : windows ? ".exe" : "");
        return windows
            ? Windows(platform, agent, paths, install, dotnet, entry, assetPath, name, sha256!, warning)
            : Unix(platform, agent, paths, install, dotnet, entry, assetPath, name, sha256!, warning);

        IReadOnlyList<UpdateCommand> Manual(string notes) =>
            [new("人工升级指引", windows ? "powershell" : "sh", warning + "# " + notes, notes)];
    }

    private static IReadOnlyList<UpdateCommand> Windows(RelayLinkPlatformInfo platform, bool agent, string[] paths,
        string install, string? dotnet, string entry, string asset, string name, string hash, string warning)
    {
        var standalone = platform.InstallKind == "standalone";
        var stageRoot = standalone ? "$env:LOCALAPPDATA" : "$env:ProgramData";
        var sidList = standalone ? "'S-1-5-32-544', 'S-1-5-18', [Security.Principal.WindowsIdentity]::GetCurrent().User.Value" :
            "'S-1-5-32-544', 'S-1-5-18'";
        var staging = $$"""
            $ErrorActionPreference = 'Stop'
            $stage = Join-Path {{stageRoot}} ('RelayLink-Upgrade-' + [guid]::NewGuid().ToString('N'))
            $acl = [System.Security.AccessControl.DirectorySecurity]::new()
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($sid in @({{sidList}})) {
                $account = [System.Security.Principal.SecurityIdentifier]::new($sid)
                $rule = [System.Security.AccessControl.FileSystemAccessRule]::new($account, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
                $acl.AddAccessRule($rule)
            }
            function New-PrivateUpdateDirectory([string]$path) {
                if ($PSVersionTable.PSEdition -eq 'Desktop') { [IO.Directory]::CreateDirectory($path, $acl) | Out-Null }
                else { [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($path), $acl) }
            }
            New-PrivateUpdateDirectory $stage
            $stagedAsset = Join-Path $stage {{Ps(name)}}
            Copy-Item -LiteralPath {{Ps(asset)}} -Destination $stagedAsset
            if ((Get-FileHash -LiteralPath $stagedAsset -Algorithm SHA256).Hash -ne {{Ps(hash.ToUpperInvariant())}}) { throw 'SHA-256 mismatch' }
            """;
        var backupCheck = $$"""
            $ErrorActionPreference = 'Stop'
            function Assert-BackupReadable([string]$source) {
                for ($parent = [IO.Path]::GetDirectoryName($source); $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
                    if (-not (Test-Path -LiteralPath $parent -ErrorAction Stop)) { continue }
                    $ancestor = Get-Item -LiteralPath $parent -Force -ErrorAction Stop
                    if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "备份路径含重解析点：$parent" }
                }
                if (-not (Test-Path -LiteralPath $source -ErrorAction Stop)) { return }
                $item = Get-Item -LiteralPath $source -Force -ErrorAction Stop
                $pending = [Collections.Generic.Stack[object]]::new()
                $pending.Push($item)
                while ($pending.Count) {
                    $entry = $pending.Pop()
                    if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "备份路径含重解析点：$($entry.FullName)" }
                    if ($entry -is [IO.DirectoryInfo]) {
                        foreach ($child in Get-ChildItem -LiteralPath $entry.FullName -Force -ErrorAction Stop) { $pending.Push($child) }
                    } else {
                        $stream = [IO.File]::Open($entry.FullName, 'Open', 'Read', 'ReadWrite,Delete')
                        $stream.Dispose()
                    }
                }
            }
            $sources = @({{string.Join(", ", paths.Select(Ps))}})
            foreach ($source in $sources) {
                try { Assert-BackupReadable $source }
                catch { throw "无法读取备份源 $source。服务尚未停止，请先授权当前维护账号读取，或按部署文档完成兼容备份。$($_.Exception.Message)" }
            }
            """;
        if (platform.InstallKind == "windows-installer")
        {
            var backup = $$"""
                $backup = Join-Path {{stageRoot}} ('RelayLink-Backup-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff') + '-' + [guid]::NewGuid().ToString('N'))
                New-PrivateUpdateDirectory $backup
                function Copy-UpgradeBackup([string]$source, [string]$destination) {
                    try {
                        if (-not (Test-Path -LiteralPath $source -ErrorAction Stop)) { return }
                        $item = Get-Item -LiteralPath $source -Force -ErrorAction Stop
                        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "备份路径含重解析点：$source" }
                        if ($item -is [IO.DirectoryInfo]) {
                            New-PrivateUpdateDirectory $destination
                            foreach ($child in Get-ChildItem -LiteralPath $source -Force) {
                                Copy-UpgradeBackup $child.FullName (Join-Path $destination $child.Name)
                            }
                        } else {
                            Copy-Item -LiteralPath $source -Destination $destination -ErrorAction Stop
                        }
                    } catch {
                        if ([IO.Path]::GetFileName($source) -ieq 'identity.pfx' -and
                            ($_.Exception -is [UnauthorizedAccessException] -or $_.CategoryInfo.Category -eq 'PermissionDenied')) {
                            Write-Warning "未能读取由服务账号持有的 $source，安装器会保留原状态。"
                            return
                        }
                        throw
                    }
                }
                $sources = @({{string.Join(", ", paths.Select(Ps))}})
                for ($i = 0; $i -lt $sources.Count; $i++) {
                    $source = $sources[$i]
                    for ($parent = [IO.Path]::GetDirectoryName($source); $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
                        if ((Test-Path -LiteralPath $parent) -and ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                            throw "备份路径含重解析点：$parent"
                        }
                    }
                    $slot = Join-Path $backup ([string]$i)
                    New-PrivateUpdateDirectory $slot
                    Copy-UpgradeBackup $source (Join-Path $slot ([IO.Path]::GetFileName($source)))
                }
                Write-Host "配置和可读状态已备份到 $backup"
                """;
            var notes = "安装日志位于 ProgramData\\RelayLink\\Agent\\installer-logs。若安装失败，请保留暂存文件并检查日志。";
            string Run(string options) => warning + staging + "\n" + backup + "\n$p = Start-Process -FilePath $stagedAsset -ArgumentList " +
                options + " -Wait -PassThru\nif ($p.ExitCode -ne 0) { throw \"Installer exit code $($p.ExitCode)\" }\n" +
                "Remove-Item -LiteralPath $stage -Recurse -Force";
            return [new("交互安装", "powershell", Run("@('/MODE=update')"), notes),
                new("静默安装", "powershell", Run("@('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/MODE=update')"), notes)];
        }

        var stop = platform.ServiceName is { } service ? $"Stop-Service -Name {Ps(service)}" :
            "if ((Read-Host '手工停止当前进程后，输入 STOPPED') -cne 'STOPPED') { throw 'Stop the process first' }";
        var start = platform.ServiceName is { } unit ? $"Start-Service -Name {Ps(unit)}" : "Write-Host '请用原启动命令启动进程。'";
        var standaloneSid = standalone ? "[Security.Principal.WindowsIdentity]::GetCurrent().User.Value" : "$null";
        var migrate = agent ? """
                & (Join-Path $install 'RelayLink.Agent.ConfigMigrator.exe') --config $sources[0]
                if ($LASTEXITCODE -ne 0) { throw 'Config migrator failed' }
            """ + "\n" : "";
        var program = $"(Join-Path $install {Ps(entry)})";
        var run = dotnet is null ? $"& {program}" : $"& {Ps(dotnet)} {program}";
        return [new("校验暂存包并更新", "powershell", warning + $$"""
            $ErrorActionPreference = 'Stop'
            $install = {{Ps(install)}}
            $currentSid = {{standaloneSid}}
            function Test-TrustedInstallSid($sid) {
                $sid.Value -in @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', $currentSid) -or
                    $sid.IsWellKnown([Security.Principal.WellKnownSidType]::AccountAdministratorSid) -or
                    ($null -ne $sid.AccountDomainSid -and $sid.Value -eq ($sid.AccountDomainSid.Value + '-500'))
            }
            $protectedDescendant = $false
            for ($directory = Get-Item -LiteralPath $install -Force; $null -ne $directory; $directory = $directory.Parent) {
                if ($directory -isnot [IO.DirectoryInfo] -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "安装路径含重解析点或非目录：$directory"
                }
                $installAcl = Get-Acl -LiteralPath $directory.FullName
                $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($installAcl.GetSecurityDescriptorBinaryForm(), 0)
                if ($null -eq $descriptor.DiscretionaryAcl) { throw "安装路径没有受保护的访问控制列表：$directory" }
                if (-not (Test-TrustedInstallSid ($installAcl.GetOwner([Security.Principal.SecurityIdentifier])))) {
                    throw "安装路径所有者不受信任：$directory"
                }
                $rights = [Security.AccessControl.FileSystemRights]
                $replacement = $rights::DeleteSubdirectoriesAndFiles -bor $rights::ChangePermissions -bor $rights::TakeOwnership -bor 0x10000000
                $childWrites = $replacement -bor $rights::Delete -bor $rights::Write -bor 0x40000000
                $writeMask = $replacement
                if ($directory.Parent) {
                    $writeMask = $writeMask -bor $rights::Delete
                    if (-not $protectedDescendant) { $writeMask = $childWrites }
                }
                foreach ($rule in $installAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
                    if ($rule.AccessControlType -ne 'Allow' -or (Test-TrustedInstallSid $rule.IdentityReference)) { continue }
                    $inheritOnly = $rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly
                    if ($inheritOnly -and $rule.IdentityReference.Value -eq 'S-1-3-0') { continue }
                    $inherits = $rule.InheritanceFlags -ne [Security.AccessControl.InheritanceFlags]::None
                    $managed = $null -eq $currentSid
                    if ((-not $inheritOnly -and ($rule.FileSystemRights -band $writeMask)) -or
                        ($managed -and -not $protectedDescendant -and $inherits -and ($rule.FileSystemRights -band $childWrites))) {
                        throw "安装路径存在非受信任主体的修改权限：$directory"
                    }
                }
                $protectedDescendant = $protectedDescendant -or $installAcl.AreAccessRulesProtected
            }
            {{backupCheck}}
            {{staging}}
            $unpack = Join-Path $stage 'unpack'
            Expand-Archive -LiteralPath $stagedAsset -DestinationPath $unpack
            if (-not (Test-Path -LiteralPath (Join-Path $unpack {{Ps(entry)}}) -PathType Leaf)) { throw 'Package entry missing' }
            $backup = Join-Path $stage 'backup-data'
            New-Item -ItemType Directory -Path $backup | Out-Null
            $suffix = [guid]::NewGuid().ToString('N')
            $next = "$install.relaylink-next-$suffix"
            $previous = "$install.relaylink-old-$suffix"
            New-PrivateUpdateDirectory $next
            foreach ($entry in Get-ChildItem -LiteralPath $unpack -Force) {
                Copy-Item -LiteralPath $entry.FullName -Destination $next -Recurse -Force
            }
            if (-not (Test-Path -LiteralPath (Join-Path $next {{Ps(entry)}}) -PathType Leaf)) { throw 'Staged package entry missing' }
            $access = [Security.AccessControl.AccessControlSections]::Access
            function Set-UpdatePathSecurity([string]$path, $security) {
                $item = Get-Item -LiteralPath $path -Force
                if ($PSVersionTable.PSEdition -eq 'Desktop') { $item.SetAccessControl($security) }
                else { [IO.FileSystemAclExtensions]::SetAccessControl($item, $security) }
            }
            $nextAcl = Get-Acl -LiteralPath $next
            $originalInstallAcl = Get-Acl -LiteralPath $install
            $nextAcl.SetSecurityDescriptorSddlForm($originalInstallAcl.GetSecurityDescriptorSddlForm($access), $access)
            $nextAcl.SetAccessRuleProtection($originalInstallAcl.AreAccessRulesProtected, $true)
            Set-UpdatePathSecurity $next $nextAcl
            function Get-BackupSecurity([string]$source) {
                $root = Get-Item -LiteralPath $source -Force
                $entries = @($root)
                if ($root -is [IO.DirectoryInfo]) { $entries += @(Get-ChildItem -LiteralPath $source -Force -Recurse) }
                foreach ($item in $entries) {
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "备份路径含重解析点：$($item.FullName)" }
                    $security = Get-Acl -LiteralPath $item.FullName
                    [pscustomobject]@{
                        Relative = $item.FullName.Substring($root.FullName.Length).TrimStart([IO.Path]::DirectorySeparatorChar)
                        Access = $security.GetSecurityDescriptorSddlForm($access)
                        Protected = $security.AreAccessRulesProtected
                        Owner = $security.GetOwner([Security.Principal.SecurityIdentifier]).Value
                    }
                }
            }
            function Restore-BackupSecurity([string]$source, $snapshot, $errors) {
                foreach ($entry in $snapshot) {
                    $item = if ($entry.Relative) { Join-Path $source $entry.Relative } else { $source }
                    try {
                        $security = Get-Acl -LiteralPath $item
                        $security.SetSecurityDescriptorSddlForm($entry.Access, $access)
                        $security.SetAccessRuleProtection($entry.Protected, $true)
                        Set-UpdatePathSecurity $item $security
                    } catch { $errors.Add("访问控制 $item：$($_.Exception.Message)") }
                    try {
                        $security = Get-Acl -LiteralPath $item
                        if ($security.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $entry.Owner) {
                            $security.SetOwner([Security.Principal.SecurityIdentifier]::new($entry.Owner))
                            Set-UpdatePathSecurity $item $security
                        }
                    } catch { $errors.Add("所有者 $item：$($_.Exception.Message)") }
                }
            }
            {{stop}}
            try {
                Copy-Item -LiteralPath $install -Destination (Join-Path $stage 'backup-bin') -Recurse
                $existed = @()
                $backupSecurity = @{}
                for ($i = 0; $i -lt $sources.Count; $i++) {
                    Assert-BackupReadable $sources[$i]
                    $existed += (Test-Path -LiteralPath $sources[$i])
                    if ($existed[$i]) {
                        $backupSecurity[$i] = @(Get-BackupSecurity $sources[$i])
                        Copy-Item -LiteralPath $sources[$i] -Destination (Join-Path $backup "$i") -Recurse
                    }
                }
                Move-Item -LiteralPath $install -Destination $previous
                Move-Item -LiteralPath $next -Destination $install
            {{migrate}}    {{run}} --config $sources[0] --check-config
                if ($LASTEXITCODE -ne 0) { throw 'Config check failed' }
                {{start}}
            } catch {
                $upgradeError = $_
                $rollbackErrors = [Collections.Generic.List[string]]::new()
                if (Test-Path -LiteralPath $previous) {
                    try { {{(standalone ? "$null = $true" : stop)}} } catch { $rollbackErrors.Add($_.Exception.Message) }
                    try {
                        if (Test-Path -LiteralPath $install) { Move-Item -LiteralPath $install -Destination $next }
                        Move-Item -LiteralPath $previous -Destination $install
                    } catch { $rollbackErrors.Add("程序目录：$($_.Exception.Message)") }
                    for ($i = 0; $i -lt $sources.Count; $i++) {
                        try {
                            $saved = Join-Path $backup "$i"
                            if (Test-Path -LiteralPath $sources[$i]) {
                                Move-Item -LiteralPath $sources[$i] -Destination "$($sources[$i]).relaylink-failed-$suffix"
                            }
                            if ($existed[$i]) {
                                Copy-Item -LiteralPath $saved -Destination $sources[$i] -Recurse
                                Restore-BackupSecurity $sources[$i] $backupSecurity[$i] $rollbackErrors
                            }
                        } catch { $rollbackErrors.Add("$($sources[$i])：$($_.Exception.Message)") }
                    }
                }
                try { {{start}} } catch { $rollbackErrors.Add("启动服务：$($_.Exception.Message)") }
                if ($rollbackErrors.Count) { Write-Warning ($rollbackErrors -join [Environment]::NewLine) }
                Write-Warning "升级失败，请核对程序与服务状态并保留备份 $stage。"
                throw $upgradeError
            }
            # 若自动恢复失败，从 $stage\backup-bin 和 $backup 按 $sources 顺序恢复程序、配置及 SQLite，再启动服务。
            # 验证新版本后，清理 $previous、$next（若存在）和 $stage。
            """, standalone ? "请使用当前运行账号在维护窗口运行。" : "请以管理员身份在维护窗口运行。")];
    }

    private static IReadOnlyList<UpdateCommand> Unix(RelayLinkPlatformInfo platform, bool agent, string[] paths,
        string install, string? dotnet, string entry, string asset, string name, string hash, string warning)
    {
        var mac = platform.RuntimeId.StartsWith("osx-", StringComparison.Ordinal);
        var sum = mac ? "shasum -a 256" : "sha256sum";
        var elevate = platform.ServiceName is null ? "" : "sudo ";
        var temp = elevate.Length == 0 ? "\"${TMPDIR:-/var/tmp}/relaylink-upgrade-XXXXXX\"" : "/var/tmp/relaylink-upgrade-XXXXXX";
        var user = platform.ServiceUser;
        var (stop, start, kickstart, account) = platform.InstallKind switch
        {
            "macos-launchd" => ("stop_launchd || exit 1",
                "sudo launchctl bootstrap system /Library/LaunchDaemons/com.relaylink.agent.plist",
                "sudo launchctl kickstart -k system/com.relaylink.agent", "sudo -u _relaylink-agent "),
            "linux-systemd" => ($"sudo systemctl stop {Sh(platform.ServiceName!)}", $"sudo systemctl start {Sh(platform.ServiceName!)}",
                "", user == "root" ? "sudo " : $"sudo -u {Sh(user!)} "),
            _ => ("printf '%s\\n' '手工停止当前进程后，输入 STOPPED' && read -r answer && [ \"$answer\" = STOPPED ] || exit 1",
                "printf '%s\\n' '请用原启动命令启动进程。'", "", "")
        };
        var checkManagedOwnership = elevate.Length != 0 ? $$"""
                    owner=$({{(mac ? "stat -f '%u'" : "stat -c '%u'")}} "$path")
                    [ "$owner" = 0 ] || { printf '%s\n' "安装路径不由 root 所有：$path" >&2; exit 1; }
                    mode=$({{(mac ? "stat -f '%Lp'" : "stat -c '%a'")}} "$path")
                    case "$mode" in
                        *[2367][0-7]|*[0-7][2367]) printf '%s\n' "安装路径允许组或其他账号写入：$path" >&2; exit 1 ;;
                    esac
            """ : "";
        var launchdStop = platform.InstallKind == "macos-launchd" ? """
                stop_launchd() {
                    sudo launchctl bootout system/com.relaylink.agent 2>/dev/null || true
                    if sudo launchctl print system/com.relaylink.agent >/dev/null 2>&1; then
                        printf '%s\n' "launchd 服务 system/com.relaylink.agent 仍在运行，已中止升级或回滚。请保留暂存目录 ${STAGE}。" >&2
                        return 1
                    fi
                }
                """ : "";
        var device = mac ? "stat -f '%d'" : "stat -c '%d'";
        var mountpoint = mac ? "" : " || { command -v mountpoint >/dev/null 2>&1 && mountpoint -q -- \"$original\"; }";
        var launch = kickstart.Length == 0 ? start : start + "\n    " + kickstart;
        var rollbackLaunch = start + " || rollback_failed=1" +
            (kickstart.Length == 0 ? "" : "\n        " + kickstart + " || rollback_failed=1");
        var ownership = elevate.Length == 0 ? "" : $"{elevate}chown -R root:{(mac ? "wheel" : "root")} \"$NEXT\"\n";
        var executables = agent ? " \"$NEXT/RelayLink.Agent.ConfigMigrator\"" + (mac ? " \"$NEXT/start-relaylink-agent.sh\"" : "") : "";
        var migrate = agent ? $"{account}\"$INSTALL/RelayLink.Agent.ConfigMigrator\" --config \"$1\"\n" : "";
        var run = (dotnet is null ? "" : Sh(dotnet) + " ") + $"\"$INSTALL\"/{Sh(entry)}";
        return [new("校验暂存包并更新", "sh", warning + $$"""
            (
                set -eu
                umask 077
                INSTALL={{Sh(install)}}
                path="$INSTALL"
                while [ "$path" != / ]; do
                    [ -d "$path" ] && [ ! -L "$path" ] || { printf '%s\n' "安装路径不是安全目录：$path" >&2; exit 1; }
                {{checkManagedOwnership}}
                    path=$(dirname "$path")
                done
                STAGE="$({{elevate}}mktemp -d {{temp}})"
                {{elevate}}chmod 0700 "$STAGE"
                {{elevate}}cp {{Sh(asset)}} "$STAGE"/{{Sh(name)}}
                printf '%s  %s\n' {{Sh(hash.ToLowerInvariant())}} "$STAGE"/{{Sh(name)}} | {{elevate}}{{sum}} -c -
                {{elevate}}mkdir "$STAGE/unpack" "$STAGE/backup-data"
                {{elevate}}tar -tzf "$STAGE"/{{Sh(name)}} > /dev/null
                {{elevate}}tar -xzf "$STAGE"/{{Sh(name)}} -C "$STAGE/unpack"
                {{elevate}}test -f "$STAGE/unpack"/{{Sh(entry)}}
                NEXT="$({{elevate}}mktemp -d "$INSTALL.relaylink-next-XXXXXX")"
                OLD="$INSTALL.relaylink-old-$(basename "$NEXT")"
                {{elevate}}cp -a "$STAGE/unpack/." "$NEXT/"
                {{ownership}}    {{elevate}}chmod 0755 "$NEXT" "$NEXT"/{{Sh(entry)}}{{executables}}
                set -- {{string.Join(" ", paths.Select(Sh))}}
                check_backup_path() {
                    original="$1"
                    ancestor="$original"
                    while [ "$ancestor" != / ]; do
                        if {{elevate}}test -L "$ancestor"; then
                            printf '%s\n' "备份路径包含符号链接：$ancestor" >&2
                            return 1
                        fi
                        ancestor=$(dirname "$ancestor")
                    done
                    if {{elevate}}test -e "$original"; then
                        source_device=$({{elevate}}{{device}} "$original") || return 1
                        parent_device=$({{elevate}}{{device}} "$(dirname "$original")") || return 1
                        if [ "$source_device" != "$parent_device" ]{{mountpoint}}; then
                            printf '%s\n' "备份源是独立挂载点，无法安全回滚，已中止升级：$original" >&2
                            return 1
                        fi
                    fi
                    if {{elevate}}test -d "$original"; then
                        links=$({{elevate}}find "$original" -type l -print) || return 1
                        if [ -n "$links" ]; then printf '%s\n' "备份目录包含符号链接：$original" >&2; return 1; fi
                    fi
                }
                for source in "$@"; do check_backup_path "$source"; done
                {{launchdStop}}
                {{stop}}
                rollback() {
                    trap - EXIT
                    set +e
                    rollback_failed=0
                    if [ -d "$OLD" ]; then
                        {{(platform.ServiceName is null ? ":" : platform.InstallKind == "macos-launchd" ? stop : stop + " || rollback_failed=1")}}
                        install_moved=1
                        if [ -d "$INSTALL" ]; then {{elevate}}mv "$INSTALL" "$NEXT" || install_moved=0; fi
                        if [ "$install_moved" = 1 ]; then {{elevate}}mv "$OLD" "$INSTALL" || rollback_failed=1
                        else rollback_failed=1
                        fi
                        i=0
                        for original in "$@"; do
                            saved="$STAGE/backup-data/$i"
                            failed="$original.relaylink-failed-$(basename "$STAGE")"
                            if {{elevate}}test -e "$original" || {{elevate}}test -L "$original"; then
                                if ! {{elevate}}mv "$original" "$failed"; then
                                    rollback_failed=1
                                    i=$((i + 1))
                                    continue
                                fi
                            fi
                            if {{elevate}}test -e "$saved"; then {{elevate}}cp -a "$saved" "$original" || rollback_failed=1; fi
                            i=$((i + 1))
                        done
                    fi
                    {{rollbackLaunch}}
                    if [ "$rollback_failed" = 0 ]; then
                        printf '%s\n' "已尝试恢复升级前状态，请核对服务。保留备份 ${STAGE}。" >&2
                    else
                        printf '%s\n' "恢复或启动服务出现错误，请检查上方输出并保留备份 ${STAGE}。" >&2
                    fi
                    exit 1
                }
                trap 'rollback "$@"' EXIT
                {{elevate}}cp -a "$INSTALL" "$STAGE/backup-bin"
                i=0
                for original in "$@"; do
                    check_backup_path "$original"
                    if {{elevate}}test -e "$original"; then {{elevate}}cp -a "$original" "$STAGE/backup-data/$i"; fi
                    i=$((i + 1))
                done
                {{elevate}}mv "$INSTALL" "$OLD"
                {{elevate}}mv "$NEXT" "$INSTALL"
                {{migrate}}    {{account}}{{run}} --config "$1" --check-config
                {{launch}}
                trap - EXIT
                # 若自动恢复失败，按上方参数次序恢复 "$STAGE/backup-bin" 和 "$STAGE/backup-data" 后启动服务。
                printf '%s\n' "确认版本和链路后清理备份 ${STAGE} 和 ${OLD}。"
            )
            """, mac ? "macOS 资产未经 Developer ID 签名或公证。优先使用服务落盘文件，避免浏览器附加隔离属性。" : null)];
    }

    internal static string Ps(string text)
    {
        var quoted = new System.Text.StringBuilder(text.Length + 2).Append('\'');
        foreach (var character in text)
        {
            if (character is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B') quoted.Append(character);
            quoted.Append(character);
        }
        return quoted.Append('\'').ToString();
    }

    private static string Sh(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
