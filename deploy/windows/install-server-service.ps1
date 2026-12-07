[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ExecutablePath,
    [Parameter(Mandatory = $true)][string]$ConfigurationPath,
    [string]$DataDirectory = (Join-Path $env:ProgramData 'RelayLink'),
    [string]$ServiceName = 'RelayLinkServer',
    [string]$ServiceAccount = 'NT AUTHORITY\LocalService'
)

$ErrorActionPreference = 'Stop'
$currentIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal($currentIdentity)
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Administrator privileges are required to install the Server service.'
}

$resolvedExecutable = (Resolve-Path -LiteralPath $ExecutablePath).Path
$resolvedConfiguration = [IO.Path]::GetFullPath($ConfigurationPath)
$root = [IO.Path]::GetFullPath($DataDirectory).TrimEnd('\', '/')
$accounts = @(
    [Security.Principal.SecurityIdentifier]::new('S-1-5-18'),
    [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
)
if ($ServiceAccount -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM')) {
    $accounts += ([Security.Principal.NTAccount]::new($ServiceAccount)).Translate([Security.Principal.SecurityIdentifier])
}
$configDirectory = Split-Path -Parent $resolvedConfiguration

function Test-PathWithin([string]$Path, [string]$Parent) {
    return $Path.Equals($Parent, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith(($Parent.TrimEnd('\', '/') + '\'), [StringComparison]::OrdinalIgnoreCase)
}

if ($root -notmatch '^[A-Za-z]:\\') { throw 'Choose a dedicated local RelayLink directory as -DataDirectory.' }
$leaf = Split-Path -Leaf $root
$parentLeaf = Split-Path -Leaf (Split-Path -Parent $root)
if ($leaf -notmatch '^RelayLink(?:[-_.][A-Za-z0-9_-]+)?$' -and ($leaf -ne 'Server' -or $parentLeaf -ne 'RelayLink')) {
    throw 'Choose a dedicated local RelayLink directory as -DataDirectory.'
}
foreach ($forbidden in @($env:windir, $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:TEMP, $env:PUBLIC)) {
    if ($forbidden -and (Test-PathWithin $root ([IO.Path]::GetFullPath($forbidden)))) {
        throw "The Server data directory cannot be inside a system or temporary directory: $root"
    }
}

function Assert-DedicatedServerPath([string]$Path, [bool]$Directory) {
    if (-not (Test-PathWithin $Path $root)) { throw "Place the Server path under the dedicated directory $root : $Path" }
    for ($ancestor = $Path; $ancestor; $ancestor = [IO.Path]::GetDirectoryName($ancestor)) {
        try { $item = Get-Item -LiteralPath $ancestor -Force -ErrorAction Stop }
        catch [Management.Automation.ItemNotFoundException] { continue }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Server path contains a reparse point: $ancestor"
        }
        if ($item.LinkType -eq 'HardLink') {
            throw "Server path contains a hard-linked file: $ancestor"
        }
        $expectedDirectory = $Directory -or $ancestor -ne $Path
        if ($item.PSIsContainer -ne $expectedDirectory) { throw "Unexpected Server path type: $ancestor" }
    }
}

function Resolve-ServerPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return }
    if ([IO.Path]::IsPathRooted($Path)) { return [IO.Path]::GetFullPath($Path) }
    return [IO.Path]::GetFullPath((Join-Path $configDirectory $Path))
}

function Get-ProtectedServerDirectories([string[]]$Directories, [string[]]$Files) {
    $paths = @($Directories) + @($Files | ForEach-Object { [IO.Path]::GetDirectoryName($_) })
    $ancestors = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in $paths) {
        for ($directory = $path; $directory -and (Test-PathWithin $directory $root); $directory = [IO.Path]::GetDirectoryName($directory)) {
            $null = $ancestors.Add($directory)
        }
    }
    $ancestors | Sort-Object { $_.Length }
}

function Protect-ServerPath([string]$Path, [bool]$Directory) {
    Assert-DedicatedServerPath $Path $Directory
    if ($Directory -and -not (Test-Path -LiteralPath $Path)) {
        New-Item -ItemType Directory -Path $Path -Force | Out-Null
    }
    if (-not (Test-Path -LiteralPath $Path)) { return }

    # Replace the DACL with the allowlist, including files that already have explicit grants.
    $acl = if ($Directory) { [Security.AccessControl.DirectorySecurity]::new() }
           else { [Security.AccessControl.FileSecurity]::new() }
    $acl.SetAccessRuleProtection($true, $false)
    $inherit = if ($Directory) { [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit' }
               else { [Security.AccessControl.InheritanceFlags]::None }
    foreach ($sid in ($accounts | Select-Object -Unique)) {
        $rights = if ($sid.Value -in @('S-1-5-18', 'S-1-5-32-544')) { 'FullControl' } else { 'Modify' }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, $rights, $inherit, 'None', 'Allow'))
    }
    & icacls.exe $Path /setowner '*S-1-5-32-544' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not normalize Server path ownership: $Path" }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

Assert-DedicatedServerPath $resolvedConfiguration $false
if (Get-Item -LiteralPath (Join-Path $root 'Agent') -Force -ErrorAction SilentlyContinue) {
    throw 'The data directory also contains an Agent installation. Move the server configuration and secret data into a dedicated RelayLink Server directory and specify it with -DataDirectory.'
}
$config = Get-Content -LiteralPath $resolvedConfiguration -Raw -Encoding UTF8 | ConvertFrom-Json
$clients = Resolve-ServerPath $config.clientsDirectory
$history = Resolve-ServerPath $config.history.filePath
if ($history -and [IO.Path]::GetExtension($history) -ieq '.jsonl') { $history = [IO.Path]::ChangeExtension($history, '.db') }
$audit = Resolve-ServerPath $config.audit.filePath
if (-not $audit) { $audit = if ($history) { $history } else { Join-Path $configDirectory 'audit.db' } }
$databases = @($audit, $history)
if ($config.automation.enabled) { $databases += Join-Path $configDirectory 'automation\state.db' }
$directories = @($root, $configDirectory, $clients)
$files = @($resolvedConfiguration)
foreach ($database in $databases) {
    if (-not $database) { continue }
    $directories += Split-Path -Parent $database
    $files += @($database, "$database-wal", "$database-shm")
}
foreach ($key in @($config.tunnel.privateKeyPemPath, $config.automation.privateKeyPemPath)) {
    $file = Resolve-ServerPath $key
    if ($file) { $files += $file }
}
Assert-DedicatedServerPath $clients $true
foreach ($client in Get-ChildItem -LiteralPath $clients -File -Filter '*.json' -Force) { $files += $client.FullName }
$files = @($files | Sort-Object -Unique)
foreach ($file in $files) { Assert-DedicatedServerPath $file $false }
$directories = @(Get-ProtectedServerDirectories $directories $files)
foreach ($directory in $directories) { Assert-DedicatedServerPath $directory $true }

& $resolvedExecutable --config $resolvedConfiguration --check-config
if ($LASTEXITCODE -ne 0) { throw 'Server configuration validation failed.' }
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "Windows Service '$ServiceName' already exists. Stop and remove it explicitly before reinstalling."
}
foreach ($directory in $directories) { Protect-ServerPath $directory $true }
foreach ($file in $files) { Protect-ServerPath $file $false }

$binaryPath = '"{0}" --config "{1}"' -f $resolvedExecutable, $resolvedConfiguration
$created = $false
try {
    $createResult = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
        Name = $ServiceName
        DisplayName = 'RelayLink Server'
        PathName = $binaryPath
        ServiceType = [uint32]16
        ErrorControl = [uint32]1
        StartMode = 'Automatic'
        DesktopInteract = $false
        StartName = $ServiceAccount
    }
    if ($createResult.ReturnValue -ne 0) {
        throw "Could not create the Server service (Win32_Service.Create return code $($createResult.ReturnValue))."
    }
    $created = $true

    & sc.exe description $ServiceName 'RelayLink reverse TCP / UDP proxy server' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not set the Server service description (sc.exe exit code $LASTEXITCODE)." }

    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not configure Server service recovery (sc.exe exit code $LASTEXITCODE)." }

    & sc.exe failureflag $ServiceName 1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not enable Server recovery for non-crash failures (sc.exe exit code $LASTEXITCODE)." }

    Start-Service -Name $ServiceName
} catch {
    if ($created) {
        Stop-Service -Name $ServiceName -ErrorAction SilentlyContinue
        & sc.exe delete $ServiceName | Out-Null
    }
    throw
}
