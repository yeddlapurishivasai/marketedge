#requires -Version 7.4
<#
.SYNOPSIS
Plans or enables the outbound Telegram listener on the existing private Claw ACA.
.DESCRIPTION
PlanGatewayMount/PrepareGatewayMount handle only the gateway's explicit secret
files and never install a worker. Use -ModelOnly for chat before planner setup.
PlanSecrets/StageSecrets handle the fixed
credential set only; Plan/Enable handle worker activation. No mode lists secret
values. See docs/telegram-paper-portfolios.md for approval and pairing order.
#>
[CmdletBinding()]
param(
    [ValidateSet('PlanSecrets','StageSecrets','PlanGatewayMount','PrepareGatewayMount','Plan','Enable')][string]$Mode = 'Plan',
    [Parameter(Mandatory)][ValidatePattern('^market-edge-claw-01--[a-z0-9-]+\z',Options='None')][string]$ExpectedRevision,
    [Parameter(Mandatory)][ValidatePattern('^sha256:[a-f0-9]{64}\z',Options='None')][string]$GatewayDigest,
    [ValidatePattern('^sha256:[a-f0-9]{64}\z',Options='None')][string]$ListenerDigest,
    [ValidatePattern('^[a-f0-9]{64}\z',Options='None')][string]$ReviewedConfigSha256,
    [switch]$ParentGo,
    [switch]$ModelOnly,
    [switch]$OwnerSignedInAndPaired,
    [switch]$UseProductionPlannerCredential,
    [switch]$UseClawFoundryEnvironment,
    [guid]$TransportClientId,
    [guid]$SettingsPlannerClientId
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = $VerbosePreference = $DebugPreference = 'SilentlyContinue'
$mountPhase = $Mode -in 'PlanGatewayMount','PrepareGatewayMount'
$secretPhase = $Mode -in 'PlanSecrets','StageSecrets'
if ($ModelOnly -and !$mountPhase) { throw '-ModelOnly is only for gateway mount preparation, not listener activation or secret staging.' }
if ($Mode -in 'StageSecrets','PrepareGatewayMount','Enable' -and !$ParentGo) { throw 'Mutation requires the parent-approved private maintenance window (-ParentGo).' }
if ($Mode -in 'StageSecrets','Enable' -and !$OwnerSignedInAndPaired) { throw 'Confirmed owner sign-in and native pairing required for staging listener credentials or enabling a poller.' }
if (!$mountPhase -and !$secretPhase -and (!$ListenerDigest -or !$ReviewedConfigSha256)) { throw 'Both the listener image digest and independently reviewed config pin are required.' }
if (($mountPhase -or $secretPhase) -and ($ListenerDigest -or $ReviewedConfigSha256)) { throw 'No activation inputs permitted for this phase.' }
if ($mountPhase -and $OwnerSignedInAndPaired) { throw 'The gateway-only phase accepts no listener inputs.' }
if (!$secretPhase -and ($UseProductionPlannerCredential -or $UseClawFoundryEnvironment -or $TransportClientId -or $SettingsPlannerClientId)) { throw 'Credential source selectors are for secret staging only.' }
$sub = '5bfc6247-f6ee-4d64-8651-711aac18f8f0'
$base = "/subscriptions/$sub/resourceGroups/market-edge-dr-rg-01/providers"
$appId = "$base/Microsoft.App/containerApps/market-edge-claw-01"
$environmentId = "$base/Microsoft.App/managedEnvironments/market-edge-claw-env-01"
$pullId = "$base/Microsoft.ManagedIdentity/userAssignedIdentities/market-edge-claw-pull-01"
$repository = 'marketedgeclawacr01.azurecr.io/marketedge/claw-gateway'
$tenant = 'd526fa6e-1799-4b62-b774-984a64102a2d'
$owner = '6d3713e2-24d1-4bca-bc0b-2b1b544383a9'
$refs = [ordered]@{ TG_TRANSPORT='tg-listener-workload'; TG_PLANNER='tg-settings-planner'; TG_PAIRED_TOKEN='tg-gateway-pair' }
$nativeRefs = @('planner-client-secret','foundry-api-key')
$mountRefs = if ($ModelOnly) { 'foundry-api-key' } else { $nativeRefs }
$secretVolume = @{name='gateway-credentials'; storageType='Secret'; secrets=@($mountRefs | ForEach-Object { @{secretRef=$_;path=$_} })}
$secretMount = @{volumeName=$secretVolume.name; mountPath='/mnt/claw-gateway-secrets'}
$sidecar = @{
    name = 'telegram'; image = "$repository@$ListenerDigest"
    command = @('/usr/local/bin/python')
    args = @('-IB', '/opt/marketedge/telegram/aca_bootstrap.py')
    resources = @{cpu=0.25; memory='0.5Gi'}
    env = @($refs.GetEnumerator() | ForEach-Object { @{name=$_.Key; secretRef=$_.Value} }) +
        @(@{name='TG_REVIEWED_SHA256'; value=$ReviewedConfigSha256})
}

function Require($ok, [string]$reason) { if (!$ok) { throw $reason } }
function SameJson($a, $b) {
    $x = [System.Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $a -Depth 100 -Compress))
    $y = [System.Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $b -Depth 100 -Compress))
    return [System.Text.Json.Nodes.JsonNode]::DeepEquals($x, $y)
}
function Arm([string]$path='', [string]$method='GET', $body, $etag) {
    $request = @{ Uri="https://management.azure.com${appId}${path}?api-version=2025-01-01"
        Authentication='Bearer'; Token=$access; Method=$method; MaximumRedirection=0
        TimeoutSec=60; SkipHttpErrorCheck=$true; Verbose=$false; Debug=$false }
    if ($secretPhase) { $request.NoProxy = $true }
    if ($etag) { $request.Headers = @{'If-Match'=$etag} }
    if ($null -ne $body) { $request.Body = ConvertTo-Json $body -Depth 100 -Compress; $request.ContentType='application/json' }
    try { $response = Invoke-WebRequest @request } catch { throw "ARM $method transport failure; inspect before retrying." }
    Require ($response.StatusCode -in 200,201,202,204) "ARM $method failed (HTTP $($response.StatusCode)); no body logged."
    if ($method -eq 'GET') {
        try { $document = $response.Content | ConvertFrom-Json -AsHashtable } catch { throw 'Invalid ARM response.' }
        if ($secretPhase -and !$path -and !$document.etag -and $response.Headers -and $response.Headers['ETag']) {
            $document.etag = @($response.Headers['ETag'])[0]
        }
        return $document
    }
}
function Items([string]$path) {
    $page = Arm $path
    Require ($page.value -is [array] -and !$page.nextLink) 'Missing or paginated inventory; refusing a partial check.'
    $page.value
}
function Assert-App($app) {
    $p = $app.properties
    $c = $p.configuration
    $t = $p.template
    Require ($app.id -eq $appId -and $app.location.Replace(' ','') -eq 'centralindia' -and
        $p.environmentId -eq $environmentId -and $p.managedEnvironmentId -in @($null,$environmentId) -and $p.workloadProfileName -eq 'Consumption' -and
        $null -eq $c.ingress -and !$c.dapr.enabled -and $c.activeRevisionsMode -eq 'Single' -and
        $app.identity.type -eq 'UserAssigned' -and $app.identity.userAssignedIdentities.Count -eq 1 -and
        $pullId -in $app.identity.userAssignedIdentities.Keys -and $c.identitySettings.Count -eq 1 -and
        $c.identitySettings[0].identity -eq $pullId -and $c.identitySettings[0].lifecycle -eq 'None' -and
        $t.scale.minReplicas -eq 1 -and $t.scale.maxReplicas -eq 1 -and !$t.scale.rules -and !$t.initContainers
    ) 'Expected private, single-replica Claw app and no runtime managed identity.'
    $gateway = @($t.containers | Where-Object name -ceq 'gateway')
    Require ($gateway.Count -eq 1 -and $t.containers.Count -in 1,2 -and
        !@($t.containers | Where-Object name -cnotin 'gateway','telegram').Count -and
        $gateway[0].image -ceq "$repository@$GatewayDigest" -and !$gateway[0].command -and !$gateway[0].args -and
        @($gateway[0].probes | Where-Object { $_.type -eq 'Readiness' -and $_.tcpSocket.port -eq 8080 }).Count -eq 1
    ) 'Unexpected container, native gateway digest, entrypoint or readiness port.'
    foreach ($pair in @{ MARKETEDGE_ACA_OWNER_OID=$owner; MARKETEDGE_ACA_TENANT_ID=$tenant }.GetEnumerator()) {
        $v = @($gateway[0].env | Where-Object name -ceq $pair.Key)
        Require ($v.Count -eq 1 -and $v[0].value -ceq $pair.Value -and !$v[0].secretRef) 'Wrong gateway owner/tenant.'
    }
    foreach ($name in $refs.Values) {
        if (!$mountPhase -and !$secretPhase) { Require (@($c.secrets | Where-Object name -ceq $name).Count -eq 1) "Missing pre-provisioned ACA secret reference: $name." }
        Require (!@($gateway[0].env | Where-Object secretRef -eq $name).Count) 'Gateway must not consume listener credentials.'
        Require (!@($c.registries | Where-Object passwordSecretRef -eq $name).Count) 'Refusing registry credential reuse.'
    }
    foreach ($name in $nativeRefs) {
        if ($Mode -ne 'PlanGatewayMount' -and !$secretPhase -and $name -cin $mountRefs) {
            Require (@($c.secrets | Where-Object name -ceq $name).Count -eq 1) "Missing pre-provisioned gateway secret reference: $name."
        }
        Require (!@($gateway[0].env | Where-Object secretRef -eq $name).Count -and
            !@($c.registries | Where-Object passwordSecretRef -eq $name).Count) 'Gateway secrets are file-only and must not be used by the registry.'
    }
}
function Has-ExactMount($t) {
    $vols = @($t.volumes | Where-Object { $_.name -eq $secretVolume.name -or $_.storageType -eq 'Secret' })
    $gw = @($t.containers | Where-Object name -ceq 'gateway')[0]
    $mounts = @($gw.volumeMounts | Where-Object {
        if ($null -eq $_) { return $false }
        $path = ([string]$_.mountPath).TrimEnd('/')
        $_.volumeName -eq $secretVolume.name -or $path -ceq $secretMount.mountPath -or
            $secretMount.mountPath.StartsWith("$path/", [StringComparison]::Ordinal) -or
            $path.StartsWith("$($secretMount.mountPath)/", [StringComparison]::Ordinal)
    })
    if (!$vols.Count -and !$mounts.Count) { return $false }
    Require ($vols.Count -eq 1 -and $mounts.Count -eq 1 -and (SameJson $mounts[0] $secretMount) -and
        $vols[0].name -ceq $secretVolume.name -and $vols[0].storageType -ceq 'Secret' -and
        !$vols[0].storageName -and !$vols[0].mountOptions
    ) 'Unexpected Secret volume, wildcard, filename, reference or overlapping gateway mount. No overwrite.'
    $files = @($vols[0].secrets | Sort-Object path)
    if ($mountPhase -and !$ModelOnly -and (SameJson $files @(@{secretRef='foundry-api-key';path='foundry-api-key'}))) {
        return $false # An exact model-only mount may be promoted in place to the two-file mount.
    }
    Require (SameJson $files @($secretVolume.secrets | Sort-Object path)) 'Unexpected gateway secret projection; refusing to replace it.'
    return $true
}
function Assert-Sidecar($t) {
    $found = @($t.containers | Where-Object name -ceq 'telegram')
    Require ($found.Count -eq 1) 'Expected one Telegram sidecar.'
    $actual = $found[0] | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable
    $actual.resources.Remove('ephemeralStorage') # assigned by ACA
    foreach ($optional in 'probes','volumeMounts') {
        if (!$actual.$optional) { $actual.Remove($optional) }
    }
    $actual.env = @($actual.env | Sort-Object name)
    $expected = $sidecar.Clone()
    $expected.env = @($expected.env | Sort-Object name)
    Require (SameJson $actual $expected) 'Existing Telegram sidecar differs from the exact authorized binding. No overwrite.'
}
function Revisions {
    $revs = @(Items '/revisions')
    Require ($revs.Count -gt 0) 'Missing revision inventory.'
    foreach ($r in $revs) {
        Require ($r.name -cmatch '^market-edge-claw-01--[a-z0-9-]+\z' -and $r.id -eq "$appId/revisions/$($r.name)" -and
            $r.properties.active -is [bool] -and $null -ne $r.properties.replicas) 'Invalid revision inventory.'
    }
    $revs
}
function Active {
    $revs = @(Revisions)
    Require (!@($revs | Where-Object { !$_.properties.active -and $_.properties.replicas -ne 0 }).Count) 'Another revision still has replicas.'
    $revs | Where-Object { $_.properties.active }
}
function Is-Drained {
    $revs = @(Revisions)
    Require ($ExpectedRevision -cin $revs.name -and !@($revs | Where-Object { $_.properties.active -and $_.name -cne $ExpectedRevision }).Count) 'Unexpected active revision during drain.'
    foreach ($r in $revs) {
        if ($r.properties.replicas -ne 0 -or @(Items "/revisions/$($r.name)/replicas").Count) { return $false }
    }
    return $true
}
function Is-Ready($active, [string]$rev, [string[]]$names) {
    if ($active.Count -ne 1 -or $active[0].name -ne $rev -or $active[0].properties.healthState -ne 'Healthy' -or
        $active[0].properties.runningState -notin 'Running','RunningAtMaxScale' -or
        $active[0].properties.replicas -ne 1) { return $false }
    $replicas = @(Items "/revisions/$rev/replicas")
    if ($replicas.Count -ne 1) { return $false }
    $all = $replicas[0].properties.containers
    $auth = @($all | Where-Object name -ceq 'http-auth')
    if ($auth.Count -gt 1 -or ($auth.Count -and (!$auth[0].ready -or !$auth[0].started))) { return $false }
    $containers = @($all | Where-Object name -cne 'http-auth')
    return ($containers.Count -eq $names.Count -and !@($names | Where-Object {
        $n = $_
        @($containers | Where-Object { $_.name -ceq $n -and $_.ready -eq $true -and $_.started -eq $true }).Count -ne 1
    }).Count)
}
function Wait-Next {
    if ([datetime]::UtcNow -gt $deadline) { throw 'Cutover timed out. Inspect app state privately; no automatic retry or rollback.' }
    Start-Sleep -Seconds 5
}
function Baseline($app) {
    # Keep every gateway setting except the service-generated fields.
    $t = $app.properties.template | ConvertTo-Json -Depth 100 | ConvertFrom-Json -AsHashtable
    $t.Remove('revisionSuffix')
    $t.containers = @($t.containers | Where-Object name -cne 'telegram')
    foreach ($container in $t.containers) { $container.resources.Remove('ephemeralStorage') }
    return @{template=$t; config=$app.properties.configuration; identity=$app.identity; tags=$app.tags}
}

$raw = az account get-access-token --subscription $sub --resource https://management.azure.com/ --query accessToken -o tsv --only-show-errors 2>$null
Require ($LASTEXITCODE -eq 0 -and $raw) 'Cannot authenticate to the fixed Azure subscription.'
$access = ConvertTo-SecureString $raw -AsPlainText -Force
Remove-Variable raw
try {
    $app = Arm
    Assert-App $app
    $p = $app.properties
    Require ($p.latestRevisionName -ceq $ExpectedRevision -and $p.latestReadyRevisionName -ceq $ExpectedRevision -and
        $p.provisioningState -eq 'Succeeded' -and $p.runningStatus -eq 'Running') 'Expected a stable, ready parent-approved revision.'
    $active = @(Active)
    Require (Is-Ready $active $ExpectedRevision $p.template.containers.name) 'Expected one healthy revision and one ready replica.'
    $mounted = Has-ExactMount $p.template
    if ($secretPhase) {
        . (Join-Path $PSScriptRoot 'ClawTelegramSecretStage.ps1')
        Invoke-ClawSecretStage $app
        return
    }
    if ($mountPhase) {
        Require ($p.template.containers.Count -eq 1) 'Gateway preparation requires the worker to be absent.'
        if ($Mode -eq 'PlanGatewayMount') {
            $missing = @($mountRefs | Where-Object { $_ -cnotin $p.configuration.secrets.name })
            Write-Host "Private gateway-only plan, revision $ExpectedRevision; exact mount present: $mounted; missing reference names: [$($missing -join ', ')]. No changes."
            return
        }
        if ($mounted) { Write-Host "Gateway-only mount already present on $ExpectedRevision. No worker installed."; return }
    } else {
        Require $mounted 'Prepare and verify the gateway-only secret mount before listener activation.'
    }
    if ($p.template.containers.Count -eq 2) {
        Assert-Sidecar $p.template
        Write-Host "Already configured on $ExpectedRevision. Verify advancing owner heartbeat separately."
        return
    }
    if ($Mode -eq 'Plan') {
        Write-Host "Validated $ExpectedRevision. Enable adds telegram (0.25 vCPU/0.5 GiB) beside gateway; private maintenance stop required. No changes."
        return
    }
    $baseline = Baseline $app
    $targetBaseline = Baseline $app
    $gateway = $targetBaseline.template.containers[0]
    if ($mountPhase) {
        $targetBaseline.template.volumes = @($targetBaseline.template.volumes | Where-Object { $_ -and $_.name -cne $secretVolume.name }) + @($secretVolume)
        $gateway.volumeMounts = @($gateway.volumeMounts | Where-Object { $_ -and $_.volumeName -cne $secretVolume.name }) + @($secretMount)
    }
    $deadline = [datetime]::UtcNow.AddMinutes(15)
    # Single revision mode can surge. Drain before touching the container array, never
    # defeat a writer lock to ready the new revision. Parent holds exclusive deployment ownership.
    Arm '/stop' POST
    do {
        $app = Arm
        Require ($app.properties.latestRevisionName -ceq $ExpectedRevision -and (SameJson (Baseline $app) $baseline) -and
            $app.properties.template.containers.Count -eq 1) 'App changed during drain; inspect before continuing.'
        if ($app.properties.runningStatus -eq 'Stopped' -and (Is-Drained)) { break }
        Wait-Next
    } while ($true)
    $suffix = 'tg-' + [guid]::NewGuid().ToString('N').Substring(0,12)
    $target = "market-edge-claw-01--$suffix"
    $patch = @{revisionSuffix=$suffix; containers=@($gateway)}
    if ($mountPhase) { $patch.volumes = $targetBaseline.template.volumes }
    else { $patch.containers += $sidecar }
    Arm '' PATCH @{location=$app.location; properties=@{template=$patch}} $app.etag
    do {
        $app = Arm
        $p = $app.properties
        Require ($p.provisioningState -notin 'Failed','Canceled' -and
            $p.latestRevisionName -in $ExpectedRevision,$target) 'Unexpected change after PATCH; inspect before starting.'
        # A stopped app need not have provisioned its new replica yet.
        if ($p.template.revisionSuffix -ceq $suffix -and $p.provisioningState -eq 'Succeeded') { break }
        Wait-Next
    } while ($true)
    Require ((SameJson (Baseline $app) $targetBaseline) -and (Has-ExactMount $p.template)) 'Unexpected target template before start.'
    if ($mountPhase) { Require ($p.template.containers.Count -eq 1) 'Gateway preparation must not start a worker.' }
    else { Assert-Sidecar $p.template }
    if ($p.runningStatus -eq 'Stopped') { Arm '/start' POST }
    do {
        $app = Arm
        $p = $app.properties
        Assert-App $app
        if ($mountPhase) { Require ($p.template.containers.Count -eq 1) 'Unexpected worker during gateway preparation.' }
        else { Assert-Sidecar $p.template }
        Require ((SameJson (Baseline $app) $targetBaseline) -and $p.template.revisionSuffix -ceq $suffix -and
            $p.provisioningState -notin 'Failed','Canceled') 'Unexpected change during start; inspect before retrying.'
        if ($p.latestRevisionName -ceq $target -and $p.latestReadyRevisionName -ceq $target -and
            (Is-Ready @(Active) $target $patch.containers.name)) { break }
        Wait-Next
    } while ($true)
    if ($mountPhase) { Write-Host "Private revision ${target}: gateway-only secret files projected ($($mountRefs -join ', ')), gateway ready. No Telegram worker." }
    else { Write-Host "Private revision ${target}: gateway and telegram ready on the same replica. Verify the owner heartbeat; no link/test was requested." }
} finally {
    $access.Dispose()
}
