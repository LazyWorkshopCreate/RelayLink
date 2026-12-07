$ErrorActionPreference = 'Stop'

function Read-ScriptAst([string]$Path) {
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    if ($errors) { throw $errors[0] }
    return $ast
}

function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -match $Message) { return }
        throw
    }
    throw "Expected preflight rejection matching $Message."
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$serverInstaller = Read-ScriptAst (Join-Path $repo 'deploy/windows/install-server-service.ps1')
$agentInstaller = Read-ScriptAst (Join-Path $repo 'deploy/windows/install-agent-service.ps1')
$compose = Read-ScriptAst (Join-Path $repo 'scripts/start-server-compose.ps1')
$functions = @('Assert-DedicatedServerPath', 'Test-PathWithin', 'Get-ProtectedServerDirectories',
    'Get-ExistingMountEntry', 'Assert-UnlinkedMountEntry', 'Assert-UnlinkedMountPaths', 'Get-UnlinkedMountEntries', 'Test-MountMode',
    'Get-UnlinkedAgentEntry', 'Set-ProtectedAgentAcl', 'Protect-ManagedAgentData', 'Assert-InitializationIdentity',
    'Get-PrivateMountPaths', 'Resolve-ContainerBindPath', 'Test-PrivateMountMode', 'Assert-MountAccess', 'Get-ComposeBindMounts')
foreach ($ast in @($serverInstaller, $agentInstaller, $compose)) {
    $definitions = $ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $functions
    }, $false)
    foreach ($definition in $definitions) { . ([scriptblock]::Create($definition.Extent.Text)) }
}

# Keep this fixture ASCII so Windows PowerShell can read the script without a BOM.
$chinese = [string][char]0x4e2d + [char]0x6587
$fixtureParent = (New-Item -ItemType Directory -Path (Join-Path $repo '.local') -Force).FullName
$fixture = (New-Item -ItemType Directory -Path (Join-Path $fixtureParent ('deployment-preflight-' + [guid]::NewGuid().ToString('N')))).FullName
$root = (New-Item -ItemType Directory -Path (Join-Path $fixture 'RelayLink-Server')).FullName
$configurationDirectory = (New-Item -ItemType Directory -Path (Join-Path $root 'config')).FullName
$shared = (New-Item -ItemType Directory -Path (Join-Path $fixture 'shared')).FullName
$resolvedConfiguration = Join-Path $configurationDirectory 'server.json'
$link = Join-Path $configurationDirectory 'link'
$windowsHost = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
try {
    $expected = Join-Path $configurationDirectory $chinese
    $contents = @{ clientsDirectory = $expected; history = @{filePath = (Join-Path $expected 'a.db')};
        tunnel = @{privateKeyPemPath = (Join-Path $expected 'key.pem')} } | ConvertTo-Json
    if (-not $contents.Contains($chinese)) { throw 'The fixture must contain unescaped UTF-8 paths.' }
    [IO.File]::WriteAllText($resolvedConfiguration, $contents, [Text.UTF8Encoding]::new($false))
    $read = $serverInstaller.Find({ param($node)
        $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$config'
    }, $false)
    . ([scriptblock]::Create($read.Extent.Text))
    if ($config.clientsDirectory -cne $expected -or $config.history.filePath -cne (Join-Path $expected 'a.db') -or
        $config.tunnel.privateKeyPemPath -cne (Join-Path $expected 'key.pem')) { throw 'BOM-less UTF-8 paths changed during installer parsing.' }

    if ($windowsHost) {
        $key = Join-Path $expected 'nested\key.pem'
        $ordered = @(Get-ProtectedServerDirectories @($configurationDirectory) @($resolvedConfiguration, $key))
        if ($ordered.Count -ne 4 -or $ordered[0] -ne $root -or $ordered[1] -ne $configurationDirectory -or
            $ordered[2] -ne $expected -or $ordered[3] -ne (Split-Path -Parent $key)) { throw 'A sensitive intermediate directory was omitted.' }
        Assert-DedicatedServerPath $key $false
        Assert-Rejected { Assert-DedicatedServerPath (Join-Path $shared 'audit.db') $false } 'dedicated directory'
        New-Item -ItemType Junction -Path $link -Target $shared | Out-Null
        Assert-Rejected { Assert-DedicatedServerPath (Join-Path $link 'key.pem') $false } 'reparse point'

        # Exercise the upgrade permissions against an inherited agent.json without installing a service.
        & {
            $agentRoot = (New-Item -ItemType Directory -Path (Join-Path $fixture 'agent')).FullName
            $agentState = (New-Item -ItemType Directory -Path (Join-Path $agentRoot 'state/primary') -Force).FullName
            $agentConfig = Join-Path $agentRoot 'agent.json'
            $agentBackup = $agentConfig + '.legacy'
            $identity = Join-Path $agentState 'identity.pfx'
            foreach ($file in @($agentConfig, $agentBackup, $identity)) { [IO.File]::WriteAllText($file, 'fixture') }
            if ((Get-Acl -LiteralPath $agentConfig).AreAccessRulesProtected) { throw 'Upgrade fixture needs an inheriting agent.json.' }

            $acls = @{}
            $owners = @{}
            function Set-Acl($LiteralPath, $AclObject) { $acls[$LiteralPath] = $AclObject }
            function icacls.exe {
                if ($args.Count -ne 3 -or $args[1] -ne '/setowner') { throw 'Expected an ownership normalization request.' }
                $owners[$args[0]] = $args[2]
                $global:LASTEXITCODE = 0
            }
            Protect-ManagedAgentData $agentRoot ([Security.Principal.SecurityIdentifier]::new('S-1-5-19'))
            foreach ($file in @($agentRoot, $agentConfig, $agentBackup, (Split-Path -Parent $agentState), $agentState, $identity)) {
                $acl = $acls[$file]
                if (-not $acl.AreAccessRulesProtected -or $owners[$file] -ne '*S-1-5-32-544') {
                    throw "Missing protected ACL or Administrator ownership for $file"
                }
                $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
                $sids = ($rules | ForEach-Object { $_.IdentityReference.Value } | Sort-Object) -join ','
                if ($sids -ne 'S-1-5-18,S-1-5-19,S-1-5-32-544' -or ($rules | Where-Object { $_.IsInherited -or $_.AccessControlType -ne 'Allow' })) {
                    throw "Incorrect protected SID allowlist for $file"
                }
                $service = $rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-19' }
                if (-not $service.FileSystemRights.HasFlag([Security.AccessControl.FileSystemRights]::Modify)) {
                    throw "LocalService cannot modify managed data $file"
                }
            }
        }
    }
    else { New-Item -ItemType SymbolicLink -Path $link -Target $shared | Out-Null }

    $newConfiguration = Join-Path $link 'not-created.json'
    Assert-Rejected { Assert-UnlinkedMountPaths @($root, $configurationDirectory, $link) $newConfiguration } 'filesystem link'
    Assert-Rejected { $null = @(Get-UnlinkedMountEntries $configurationDirectory) } 'filesystem link'
    if (Test-MountMode '700' '1000' '1000' '10001' '10001' 7) { throw 'Accepted another owner private directory.' }
    if (Test-MountMode '600' '1000' '1000' '10001' '1000' 4) { throw 'Accepted an unreadable private file.' }
    if (-not (Test-MountMode '770' '1000' '10001' '10001' '10001' 7)) { throw 'Rejected a compatible group directory.' }
    if (Test-MountMode '470' '10001' '10001' '10001' '10001' 6) { throw 'Ignored the owner mode precedence.' }
    Assert-Rejected { Assert-InitializationIdentity '1000' '1000' '10001' '10001' } 'cannot create private bind mounts'
    Assert-Rejected { Assert-InitializationIdentity '1000' '1000' '1000' '10001' } 'cannot create private bind mounts'
    Assert-InitializationIdentity '1000' '1000' '1000' '1000'
    Assert-InitializationIdentity '0' '0' '10001' '10001'

    $dataMount = (New-Item -ItemType Directory -Path (Join-Path $root 'data')).FullName
    $clients = (New-Item -ItemType Directory -Path (Join-Path $configurationDirectory 'clients')).FullName
    $client = Join-Path $clients 'pre-staged.json'
    $historicalDb = Join-Path $dataMount 'pre-staged.sqlite'
    foreach ($file in @($client, $historicalDb)) { [IO.File]::WriteAllText($file, 'fixture') }
    $mounts = [ordered]@{ '/etc/relaylink' = $configurationDirectory; '/var/lib/relaylink' = $dataMount }
    $rendered = @{ services = @{ 'relaylink-server' = @{ volumes = @(
        @{ type = 'bind'; target = '/etc/relaylink'; source = $configurationDirectory },
        @{ type = 'bind'; target = '/var/lib/relaylink'; source = $dataMount },
        @{ type = 'bind'; target = '/etc/relaylink/tls'; source = $shared }
    ) } } }
    $effective = Get-ComposeBindMounts $rendered $mounts
    if ((Resolve-ContainerBindPath 'tls/key.custom' $effective) -ne (Join-Path $shared 'key.custom')) {
        throw 'Missed the more specific configured bind mount.'
    }
    $composeConfig = '{"clientsDirectory":"/etc/relaylink/clients","audit":{"filePath":"/var/lib/relaylink/nested/audit.custom"},"tunnel":{"privateKeyPemPath":"tls/key.custom"}}' | ConvertFrom-Json
    $private = Get-PrivateMountPaths $composeConfig $mounts @((Get-Item $client), (Get-Item $historicalDb))
    foreach ($path in @($client, $historicalDb, $dataMount, (Join-Path $dataMount 'nested'), (Join-Path $dataMount 'nested/audit.custom-wal'),
        (Join-Path $configurationDirectory 'tls/key.custom'))) {
        if (-not $private.Contains($path)) { throw "Missed private bind mount path: $path" }
    }
    if (Test-PrivateMountMode '770' '10001' '10001' $true) { throw 'Accepted a group-writable SQLite parent.' }
    if (Test-PrivateMountMode '600' '1000' '10001' $false) { throw 'Accepted a private file owned by another UID.' }
    if (-not (Test-PrivateMountMode '700' '10001' '10001' $true) -or -not (Test-PrivateMountMode '600' '10001' '10001' $false)) {
        throw 'Rejected compatible private mounts.'
    }
    & {
        function stat { $global:LASTEXITCODE = 0; '1000 10001 770' }
        Assert-Rejected { Assert-MountAccess (Get-Item $dataMount) '10001' '10001' 7 -Private } ([regex]::Escape($dataMount))
    }
    'Deployment preflight fixtures passed.'
}
finally {
    if (Test-Path -LiteralPath $link) {
        if ($windowsHost) { [IO.Directory]::Delete($link) }
        else { Remove-Item -LiteralPath $link -Force }
    }
    $fullFixture = (Resolve-Path -LiteralPath $fixture).Path
    $prefix = $fixtureParent + [IO.Path]::DirectorySeparatorChar
    if (-not $fullFixture.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Fixture escaped the workspace.' }
    Remove-Item -LiteralPath $fullFixture -Force -Recurse
}
