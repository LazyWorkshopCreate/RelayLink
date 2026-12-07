[CmdletBinding()]
param(
    [string]$AgentServerHost,
    [string]$DataRoot = $(if ([string]::IsNullOrWhiteSpace($env:RELAYLINK_DOCKER_ROOT)) {
        Join-Path $PSScriptRoot '..\.local\docker-server'
    } else { $env:RELAYLINK_DOCKER_ROOT }),
    [string[]]$ComposeFiles,
    [string]$ProjectName,
    [string]$EnvFile,
    [Nullable[uint32]]$Uid,
    [Nullable[uint32]]$Gid,
    [switch]$Upgrade,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$hasComposeOverrides = [bool]($ComposeFiles -or $EnvFile)
if (-not $ComposeFiles) { $ComposeFiles = @(Join-Path $repositoryRoot 'deploy/docker/compose.yaml') }
$composeArgs = @()
foreach ($file in $ComposeFiles) { $composeArgs += @('-f', (Resolve-Path -LiteralPath $file).Path) }
if ($ProjectName) { $composeArgs += @('--project-name', $ProjectName) }
if ($EnvFile) { $composeArgs += @('--env-file', (Resolve-Path -LiteralPath $EnvFile).Path) }
$templateFile = Join-Path $repositoryRoot 'deploy\docker\server.docker.example.json'
$dataRootPath = [System.IO.Path]::GetFullPath($DataRoot)
$configurationDirectory = Join-Path $dataRootPath 'config'
$clientsDirectory = Join-Path $configurationDirectory 'clients'
$databaseDirectory = Join-Path $dataRootPath 'data'
$logsDirectory = Join-Path $databaseDirectory 'logs'
$configurationFile = Join-Path $configurationDirectory 'server.json'
function Protect-LocalPath([string]$Path, [bool]$IsDirectory) {
    if ($IsWindows) {
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $grant = if ($IsDirectory) { "${sid}:(OI)(CI)F" } else { "${sid}:F" }
        $systemGrant = if ($IsDirectory) { '*S-1-5-18:(OI)(CI)F' } else { '*S-1-5-18:F' }
        $adminGrant = if ($IsDirectory) { '*S-1-5-32-544:(OI)(CI)F' } else { '*S-1-5-32-544:F' }
        & icacls.exe $Path /inheritance:r /grant:r $grant $systemGrant $adminGrant | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to restrict Windows ACL on $Path." }
    }
    else {
        $mode = if ($IsDirectory) { '700' } else { '600' }
        & chmod $mode $Path
        if ($LASTEXITCODE -ne 0) { throw "Failed to set mode $mode on $Path." }
    }
}

function Get-ExistingMountEntry([string]$Path) {
    try { Get-Item -Force -LiteralPath $Path -ErrorAction Stop }
    catch [Management.Automation.ItemNotFoundException] { }
}

function Assert-UnlinkedMountEntry([IO.FileSystemInfo]$Entry) {
    if ($Entry.LinkTarget -or ($Entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $Entry.LinkType -eq 'HardLink') {
        throw "Bind mount contains a filesystem link: $($Entry.FullName). Supply a dedicated, real deployment directory."
    }
}

function Assert-UnlinkedMountPaths([string[]]$Directories, [string]$File) {
    foreach ($path in @($Directories) + @($File)) {
        for ($ancestor = $path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
            $entry = Get-ExistingMountEntry $ancestor
            if (-not $entry) { continue }
            Assert-UnlinkedMountEntry $entry
            if ($entry.PSIsContainer -ne ($ancestor -ne $File)) {
                throw "Unexpected bind-mount path type: $ancestor"
            }
        }
    }
}

function Get-UnlinkedMountEntries([string]$Mount) {
    $root = Get-ExistingMountEntry $Mount
    if (-not $root) { return }
    $pending = [Collections.Generic.Stack[IO.FileSystemInfo]]::new()
    $pending.Push($root)
    while ($pending.Count -gt 0) {
        $entry = $pending.Pop()
        Assert-UnlinkedMountEntry $entry
        $entry
        if ($entry.PSIsContainer) {
            foreach ($child in Get-ChildItem -Force -LiteralPath $entry.FullName) { $pending.Push($child) }
        }
    }
}

function Test-MountMode([string]$Mode, [string]$Owner, [string]$Group, [string]$Uid, [string]$Gid, [int]$Required) {
    $modeBits = [Convert]::ToInt32($Mode, 8)
    $shift = if ($Owner -eq $Uid) { 6 } elseif ($Group -eq $Gid) { 3 } else { 0 }
    return ((($modeBits -shr $shift) -band $Required) -eq $Required)
}

function Test-PrivateMountMode([string]$Mode, [string]$Owner, [string]$Uid, [bool]$Directory) {
    $expectedMode = if ($Directory) { 448 } else { 384 } # 0700 or 0600
    return $Owner -eq $Uid -and [Convert]::ToInt32($Mode, 8) -eq $expectedMode
}

function Assert-InitializationIdentity([string]$CallerUid, [string]$CallerGid, [string]$Uid, [string]$Gid) {
    if ($CallerUid -ne '0' -and ($CallerUid -ne $Uid -or $CallerGid -ne $Gid)) {
        throw "Initialization as ${CallerUid}:${CallerGid} cannot create private bind mounts for ${Uid}:${Gid}. Use the current UID:GID or initialize the dedicated mounts as root."
    }
}

function Resolve-ContainerBindPath([string]$Path, [Collections.IDictionary]$Mounts) {
    if (-not $Path.StartsWith('/')) { $Path = '/etc/relaylink/' + $Path }
    if ($Path.Contains('\')) { throw "Invalid Linux container path: $Path" }
    $segments = [Collections.Generic.List[string]]::new()
    foreach ($segment in $Path.Split('/')) {
        if ($segment -eq '' -or $segment -eq '.') { continue }
        if ($segment -eq '..') {
            if ($segments.Count -gt 0) { $segments.RemoveAt($segments.Count - 1) }
        }
        else { $segments.Add($segment) }
    }
    $canonical = '/' + ($segments -join '/')
    $mount = $Mounts.Keys | Sort-Object Length -Descending | Where-Object {
        $canonical.Equals($_, [StringComparison]::Ordinal) -or
            $canonical.StartsWith($_ + '/', [StringComparison]::Ordinal)
    } | Select-Object -First 1
    if (-not $mount) { throw "Cannot verify sensitive container path $canonical. Place it in a dedicated Compose bind mount." }
    $relative = $canonical.Substring($mount.Length).TrimStart('/')
    if ($relative) { return Join-Path $Mounts[$mount] $relative }
    return $Mounts[$mount]
}

function Get-ComposeBindMounts($ComposeConfig, [Collections.IDictionary]$DedicatedMounts) {
    $mounts = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    foreach ($volume in $ComposeConfig.services.'relaylink-server'.volumes) {
        if ($volume.type -ne 'bind') { continue }
        $mounts[$volume.target.TrimEnd('/')] = [IO.Path]::GetFullPath($volume.source)
    }
    foreach ($target in $DedicatedMounts.Keys) {
        if (-not $mounts.ContainsKey($target) -or
            -not $mounts[$target].Equals($DedicatedMounts[$target], [StringComparison]::Ordinal)) {
            throw "Compose $target must use the dedicated host path $($DedicatedMounts[$target]). Set -DataRoot to match the deployment's managed bind mounts."
        }
    }
    return ,$mounts
}

function Read-ComposeConfiguration([string[]]$ComposeArguments, [string]$Root, [string]$Uid, [string]$Gid) {
    $previousRoot = $env:RELAYLINK_DOCKER_ROOT
    $previousUid = $env:RELAYLINK_UID
    $previousGid = $env:RELAYLINK_GID
    try {
        $env:RELAYLINK_DOCKER_ROOT = $Root
        $env:RELAYLINK_UID = $Uid
        $env:RELAYLINK_GID = $Gid
        $resolved = & docker compose @ComposeArguments config --format json
        if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the Compose bind mounts.' }
        return (($resolved -join "`n") | ConvertFrom-Json)
    }
    finally {
        $env:RELAYLINK_DOCKER_ROOT = $previousRoot
        $env:RELAYLINK_UID = $previousUid
        $env:RELAYLINK_GID = $previousGid
    }
}

function Get-PrivateMountPaths($Config, [Collections.IDictionary]$Mounts, [IO.FileSystemInfo[]]$Entries) {
    $privatePaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $clientDirectory = if ($Config.clientsDirectory) { $Config.clientsDirectory } else { 'clients' }
    $clients = Resolve-ContainerBindPath $clientDirectory $Mounts
    $null = $privatePaths.Add($clients)
    $null = $privatePaths.Add((Resolve-ContainerBindPath '/etc/relaylink/server.json' $Mounts))
    $history = $Config.history.filePath
    if ($history -and [IO.Path]::GetExtension($history) -ieq '.jsonl') { $history = [IO.Path]::ChangeExtension($history, '.db') }
    $audit = if ($Config.audit.filePath) { $Config.audit.filePath } elseif ($history) { $history } else { 'audit.db' }
    $dbFiles = @($history, $audit)
    if ($Config.automation.enabled) { $dbFiles += 'automation/state.db' }
    foreach ($db in $dbFiles) {
        if (-not $db) { continue }
        $file = Resolve-ContainerBindPath $db $Mounts
        $parent = [IO.Path]::GetDirectoryName($file)
        $null = $privatePaths.Add($parent)
        $existingParent = Get-ExistingMountEntry $parent
        if ($existingParent -and -not $existingParent.PSIsContainer) { throw "SQLite parent is not a directory: $parent" }
        foreach ($path in @($file, "$file-wal", "$file-shm", "$file-journal")) { $null = $privatePaths.Add($path) }
    }
    foreach ($secret in @($Config.tunnel.privateKeyPemPath, $Config.automation.privateKeyPemPath)) {
        if ($secret) { $null = $privatePaths.Add((Resolve-ContainerBindPath $secret $Mounts)) }
    }
    foreach ($entry in $Entries) {
        if ($entry.PSIsContainer) { continue }
        if ([IO.Path]::GetDirectoryName($entry.FullName).Equals($clients, [StringComparison]::Ordinal) -and $entry.Extension -ieq '.json') {
            $null = $privatePaths.Add($entry.FullName)
        }
        if ($entry.Name -match '\.(?:db|sqlite|sqlite3)(?:-wal|-shm|-journal)?$') {
            $null = $privatePaths.Add($entry.FullName)
            $null = $privatePaths.Add([IO.Path]::GetDirectoryName($entry.FullName))
        }
    }
    return ,$privatePaths
}

function Assert-MountAccess([IO.FileSystemInfo]$Entry, [string]$Uid, [string]$Gid, [int]$Required, [switch]$Private) {
    $stat = if ($IsMacOS) { & stat -f '%u %g %OLp' $Entry.FullName } else { & stat -c '%u %g %a' -- $Entry.FullName }
    if ($LASTEXITCODE -ne 0 -or $stat -notmatch '^(\d+) (\d+) ([0-7]+)$') {
        throw "Cannot inspect bind mount permissions: $($Entry.FullName)"
    }
    if ($Private) {
        if (-not (Test-PrivateMountMode $Matches[3] $Matches[1] $Uid $Entry.PSIsContainer)) {
            $mode = if ($Entry.PSIsContainer) { '0700' } else { '0600' }
            throw "Private bind mount path $($Entry.FullName) (owner $($Matches[1]):$($Matches[2]), mode $($Matches[3])) requires owner UID $Uid and mode $mode. Stop the service and correct ownership and permissions on this dedicated path before retrying."
        }
        return
    }
    if ($Uid -ne '0' -and -not (Test-MountMode $Matches[3] $Matches[1] $Matches[2] $Uid $Gid $Required)) {
        throw "Bind mount $($Entry.FullName) (owner $($Matches[1]):$($Matches[2]), mode $($Matches[3])) is inaccessible to ${Uid}:${Gid}. Stop the service, assign this dedicated path to that UID:GID, and grant owner read/write plus traverse for directories before retrying."
    }
}

function Assert-ComposeMountAccess($Config, [Collections.IDictionary]$Mounts, [string]$Uid, [string]$Gid, [bool]$RequireData) {
    $configRoot = $Mounts['/etc/relaylink']
    $dataRoot = $Mounts['/var/lib/relaylink']
    $configEntries = @(Get-UnlinkedMountEntries $configRoot)
    $dataEntries = @(Get-UnlinkedMountEntries $dataRoot)
    if ($RequireData -and $dataEntries.Count -eq 0) { throw "Create the dedicated writable data bind mount: $dataRoot" }
    $entries = $configEntries + $dataEntries
    $private = Get-PrivateMountPaths $Config $Mounts $entries
    $dataPrefix = $dataRoot + [IO.Path]::DirectorySeparatorChar
    foreach ($entry in $entries) {
        $required = if ($entry.PSIsContainer) { 7 } elseif ($entry.FullName.StartsWith($dataPrefix, [StringComparison]::Ordinal)) { 6 } else { 4 }
        Assert-MountAccess $entry $Uid $Gid $required -Private:($private.Remove($entry.FullName))
    }
    # Overrides can mount selected application paths outside the two managed host trees.
    foreach ($path in $private) {
        for ($ancestor = $path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
            $entry = Get-ExistingMountEntry $ancestor
            if ($entry) { Assert-UnlinkedMountEntry $entry }
        }
        $entry = Get-ExistingMountEntry $path
        if ($entry) { Assert-MountAccess $entry $Uid $Gid 0 -Private }
    }
}

if ($Upgrade -and -not (Test-Path -LiteralPath $configurationFile -PathType Leaf)) {
    throw "Cannot upgrade without server.json. Check the existing deployment data root $dataRootPath."
}

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw 'Docker is not installed or is not available on PATH.'
}

docker compose version | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Docker Compose v2 is required.' }

Assert-UnlinkedMountPaths @($dataRootPath, $configurationDirectory, $clientsDirectory, $databaseDirectory, $logsDirectory) $configurationFile
if ($IsWindows) {
    $null = @(Get-UnlinkedMountEntries $configurationDirectory)
    $null = @(Get-UnlinkedMountEntries $databaseDirectory)
}
$hasConfiguration = Test-Path -LiteralPath $configurationFile -PathType Leaf
if ($Upgrade -and -not $hasConfiguration) {
    throw "Cannot upgrade without server.json. Check the existing deployment data root $dataRootPath."
}

if (-not $IsWindows) {
    $callerUid = (& id -u).Trim()
    $callerGid = (& id -g).Trim()
    $selectedUid = if ($null -ne $Uid) { [string]$Uid }
                   elseif (-not [string]::IsNullOrWhiteSpace($env:RELAYLINK_UID)) { $env:RELAYLINK_UID }
                   elseif ($callerUid -eq '0') { '10001' } else { $callerUid }
    $selectedGid = if ($null -ne $Gid) { [string]$Gid }
                   elseif (-not [string]::IsNullOrWhiteSpace($env:RELAYLINK_GID)) { $env:RELAYLINK_GID }
                   elseif ($callerUid -eq '0') { '10001' } else { $callerGid }
    if (-not $hasConfiguration) {
        Assert-InitializationIdentity $callerUid $callerGid $selectedUid $selectedGid
    }
    $mounts = [ordered]@{ '/etc/relaylink' = $configurationDirectory; '/var/lib/relaylink' = $databaseDirectory }
    if ($hasComposeOverrides) {
        $mounts = Get-ComposeBindMounts (Read-ComposeConfiguration $composeArgs $dataRootPath $selectedUid $selectedGid) $mounts
    }
    $configSource = if ($hasConfiguration) { $configurationFile } else { $templateFile }
    $loadedConfig = Get-Content -Raw -Encoding UTF8 -LiteralPath $configSource | ConvertFrom-Json
    Assert-ComposeMountAccess $loadedConfig $mounts $selectedUid $selectedGid ([bool]$Upgrade)
}

if (-not $Upgrade) {
    # Keep existing compatible directories untouched. Normalize only entries this invocation creates.
    foreach ($dir in @($dataRootPath, $configurationDirectory, $clientsDirectory, $databaseDirectory, $logsDirectory)) {
        if (Get-ExistingMountEntry $dir) { continue }
        if (-not $IsWindows) { Assert-InitializationIdentity $callerUid $callerGid $selectedUid $selectedGid }
        New-Item -ItemType Directory -Path $dir | Out-Null
        Protect-LocalPath $dir $true
        if (-not $IsWindows -and $callerUid -eq '0') {
            & chown -- "${selectedUid}:${selectedGid}" $dir
            if ($LASTEXITCODE -ne 0) { throw "Could not assign the new bind mount directory: $dir" }
        }
    }
}

if (-not $hasConfiguration) {
    if ([string]::IsNullOrWhiteSpace($AgentServerHost)) {
        $AgentServerHost = Read-Host 'Server DNS name or IP address reachable by Agents'
    }
    if ([string]::IsNullOrWhiteSpace($AgentServerHost) -or
        $AgentServerHost -in @('0.0.0.0', '::') -or
        [Uri]::CheckHostName($AgentServerHost) -eq [UriHostNameType]::Unknown) {
        throw "Invalid Agent server host: $AgentServerHost"
    }

    $passwordHash = & (Join-Path $repositoryRoot 'scripts\new-admin-password-hash.ps1')
    if ([string]::IsNullOrWhiteSpace($passwordHash)) { throw 'Administrator password hash generation failed.' }

    $configuration = (Get-Content -Raw -LiteralPath $templateFile).
        Replace('REPLACE_WITH_AGENT_SERVER_HOST', $AgentServerHost).
        Replace('REPLACE_WITH_ADMIN_PASSWORD_HASH', $passwordHash)
    $options = [IO.FileStreamOptions]::new()
    $options.Mode = [IO.FileMode]::CreateNew
    $options.Access = [IO.FileAccess]::Write
    if (-not $IsWindows) { $options.UnixCreateMode = [IO.UnixFileMode]'UserRead,UserWrite' }
    $stream = [IO.File]::Open($configurationFile, $options)
    try {
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes($configuration)
        $stream.Write($bytes, 0, $bytes.Length)
    }
    finally { $stream.Dispose() }
    Protect-LocalPath $configurationFile $false
    if (-not $IsWindows -and $callerUid -eq '0') {
        & chown -- "${selectedUid}:${selectedGid}" $configurationFile
        if ($LASTEXITCODE -ne 0) { throw "Could not assign the new configuration file: $configurationFile" }
    }
    Write-Host "Created $configurationFile"
}
else {
    Write-Host "Using existing $configurationFile"
}

$previousVersion = $env:RELAYLINK_VERSION
$previousDataRoot = $env:RELAYLINK_DOCKER_ROOT
$previousUid = $env:RELAYLINK_UID
$previousGid = $env:RELAYLINK_GID
try {
    $env:RELAYLINK_DOCKER_ROOT = $dataRootPath
    if (-not $IsWindows) {
        $env:RELAYLINK_UID = $selectedUid
        $env:RELAYLINK_GID = $selectedGid
        Assert-UnlinkedMountPaths @($dataRootPath, $configurationDirectory, $clientsDirectory, $databaseDirectory, $logsDirectory) $configurationFile
        Assert-ComposeMountAccess $loadedConfig $mounts $selectedUid $selectedGid $true
    }
    if (-not $NoBuild) {
        if ([string]::IsNullOrWhiteSpace($env:RELAYLINK_VERSION)) {
            $env:RELAYLINK_VERSION = '0.0.0-dev'
            if (Get-Command git -ErrorAction SilentlyContinue) {
                try { $tag = & git -C $repositoryRoot describe --tags --exact-match HEAD 2>$null } catch { $tag = $null }
                if ($LASTEXITCODE -eq 0 -and $tag -cmatch '^v(?<version>.+)$') {
                    $candidate = $Matches.version
                    if ($candidate -cmatch '\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z') { $env:RELAYLINK_VERSION = $candidate }
                }
            }
        }
        docker compose @composeArgs build
        if ($LASTEXITCODE -ne 0) { throw 'RelayLink Server image build failed.' }
    }

    docker compose @composeArgs run --rm --no-deps relaylink-server --config /etc/relaylink/server.json --check-config
    if ($LASTEXITCODE -ne 0) { throw 'RelayLink Server configuration validation failed.' }

    docker compose @composeArgs up --detach --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Docker Compose startup failed.' }

    docker compose @composeArgs ps
    Write-Host 'RelayLink Server started. Dashboard default: http://127.0.0.1:18080/'
    Write-Warning 'The generated starter configuration disables tunnel TLS. Configure certificates before enabling Agent-to-Agent access or production traffic.'
}
finally {
    $env:RELAYLINK_VERSION = $previousVersion
    $env:RELAYLINK_DOCKER_ROOT = $previousDataRoot
    $env:RELAYLINK_UID = $previousUid
    $env:RELAYLINK_GID = $previousGid
}
