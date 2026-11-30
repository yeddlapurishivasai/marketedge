#requires -Version 7.4
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\ClawTelegramSecretStage.ps1')
function Require($ok,$msg) { if (!$ok) { throw $msg } }
function Refuses([scriptblock]$run) {
    $refused=$false
    try { $null = & $run } catch { $refused=$true }
    Require $refused 'Unsafe synthetic credential source was accepted.'
}
function Read-Host { throw 'Unexpected prompt: explicit selection must never silently fall back.' }
$reads = [Collections.Generic.List[string]]::new()
$UseClawFoundryEnvironment=$true
$approvedEndpoint='https://yeddlapurishivasai-6995-resource.services.ai.azure.com/openai/v1/responses'
$fixtureEndpoint='https://example.invalid/'
function Get-ClawProcessSetting($name) {
    $reads.Add($name)
    if ($name -ceq 'MARKETEDGE_FOUNDRY_ENDPOINT') { return $fixtureEndpoint }
    Require ($name -ceq 'MARKETEDGE_FOUNDRY_API_KEY') 'Unexpected environment lookup.'
    return 'offline-fixture-key'
}
Refuses { Read-ClawInput 'foundry-api-key' }
Require (($reads -join ',') -ceq 'MARKETEDGE_FOUNDRY_ENDPOINT') 'Read key for incorrect origin.'
$fixtureEndpoint=$approvedEndpoint
$reads.Clear()
$got=Read-ClawInput 'foundry-api-key'
try {
    Require ($got -is [securestring] -and [Net.NetworkCredential]::new('', $got).Password -ceq 'offline-fixture-key' -and
        ($reads -join ',') -ceq 'MARKETEDGE_FOUNDRY_ENDPOINT,MARKETEDGE_FOUNDRY_API_KEY') 'Incorrect selected Foundry source.'
} finally { $got.Dispose() }

if ($IsWindows) {
    # Never open the real production profile. Exercise the exact importer under an isolated local root.
    $root=[IO.Directory]::CreateTempSubdirectory('claw-staging-fixture-')
    $dir=Join-Path $root.FullName 'MarketEdge'
    $subdir=Join-Path $dir 'Claw'
    $file=Join-Path $subdir 'production-planner.credential.xml'
    $fixture=ConvertTo-SecureString 'offline-fixture-planner' -AsPlainText -Force
    try {
        $null=[IO.Directory]::CreateDirectory($dir)
        $me=[Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl=[Security.AccessControl.DirectorySecurity]::new()
        $acl.SetOwner($me)
        $acl.SetAccessRuleProtection($true,$false)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($me,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        Set-Acl -LiteralPath $dir -AclObject $acl
        $null=[IO.Directory]::CreateDirectory($subdir)
        [pscredential]::new('wrong-application',$fixture) | Export-Clixml -LiteralPath $file
        Refuses { Import-ClawPlannerInput $root.FullName }
        [pscredential]::new('31a501e5-2ddd-4fba-ad6c-6ca63d5587cc',$fixture) | Export-Clixml -LiteralPath $file
        $got=Import-ClawPlannerInput $root.FullName
        try { Require ([Net.NetworkCredential]::new('', $got).Password -ceq 'offline-fixture-planner') 'Wrong DPAPI import.' }
        finally { $got.Dispose() }
        $weak=Get-Acl -LiteralPath $file
        $weak.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new('S-1-1-0'),'Read','Allow'))
        Set-Acl -LiteralPath $file -AclObject $weak
        Refuses { Import-ClawPlannerInput $root.FullName }
    } finally {
        $fixture.Dispose()
        if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) }
        foreach ($d in $subdir,$dir,$root.FullName) { if ([IO.Directory]::Exists($d)) { [IO.Directory]::Delete($d) } }
    }
}
Write-Host 'PASS: scoped source selection, protected input and refusal checks (synthetic only).'
