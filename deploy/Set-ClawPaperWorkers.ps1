#requires -Version 7.5
<#
.SYNOPSIS
Inspect, stage GET-only cloud probes, or install two isolated PAPER worker services.
.DESCRIPTION
Inspect (default) and Verify do not write. Plan is offline. Build creates a
local linux/amd64 executor image and imports yfinance offline; no push. Smoke only starts
manual --status executions. Activate is a separate, live-action-capable step.
Requires an exclusive parent-approved deployment window; never adopts or patches
an incumbent. See deploy/ClawPaperWorkers.md for owner controls and recovery.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact='High', PositionalBinding=$false)]
param(
    [ValidateSet('Inspect','Plan','Build','Smoke','Verify','Activate','IdentityPlan','IdentitySmoke','IdentityVerify')][string]$Action='Inspect',
    [ValidateSet('india','us')][string]$Market='india',
    [string]$ConfigPath,
    [switch]$RequireReady,
    [switch]$ParentGo,
    [switch]$OwnerChecksComplete,
    [switch]$ControlPlaneChecksComplete,
    [guid]$ConfirmPortfolioId,
    [ValidateSet('planner','executor')][string]$Lane,
    [string]$VersionedSecretUrl,
    [switch]$IsolationReviewed,
    [switch]$SharedEnvironmentCleared
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 1.0 # ARM omits optional properties.
$DebugPreference = $VerbosePreference = $ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'ClawPaperWorkerSpec.ps1')
. (Join-Path $PSScriptRoot 'ClawPaperIdentitySpec.ps1')
$market = $Market.ToLowerInvariant()
$identityOnly = $Action -in 'IdentityPlan','IdentitySmoke','IdentityVerify'
$mutates = $Action -in 'Smoke','Activate','IdentitySmoke'
if ($identityOnly) {
    Assert-Paper ($Lane -and !$ConfigPath -and !$RequireReady -and !$OwnerChecksComplete -and !$ControlPlaneChecksComplete -and !$SharedEnvironmentCleared) 'Identity readiness takes one lane, no dispatch/ready/scheduling options.'
    if ($VersionedSecretUrl) { $null = New-PaperIdentityProbe $market $Lane $null $VersionedSecretUrl }
    if ($Action -eq 'IdentitySmoke') { Assert-Paper $IsolationReviewed 'Require explicit review of exclusive UAMI consumers, trust and operator privileges.' }
} else {
    Assert-Paper (!$Lane -and !$VersionedSecretUrl -and !$IsolationReviewed) 'Identity probe parameters cannot configure a service or enable a schedule.'
}
if ($Action -in 'Smoke','Activate') {
    Assert-Paper $SharedEnvironmentCleared 'Coordinate with gateway/storage owner and obtain clearance of the shared-environment guard first.'
}
if ($mutates) {
    Assert-Paper ($ParentGo -and $PSBoundParameters.ContainsKey('Market') -and $ConfirmPortfolioId -eq [guid]$portfolioIds[$market]) 'Need explicit parent GO, market and matching -ConfirmPortfolioId.'
}
if ($Action -eq 'Activate') {
    Assert-Paper ($OwnerChecksComplete -and $ControlPlaneChecksComplete) 'No activation until both personal owner and control-plane checklists are complete.'
}
Assert-Paper (!$RequireReady -or $Action -in 'Smoke','Verify') '-RequireReady is only for a status smoke or its verification.'
$checkMode = if ($RequireReady -or $Action -eq 'Activate') { 'ready' } else { 'binding' }

if ($Action -eq 'Build') {
    $context = Join-Path (Split-Path $PSScriptRoot) 'src\MarketEdge.Claw'
    $tag = "candidate-$([guid]::NewGuid().ToString('N'))"
    $image = "$registry/${repository}:$tag"
    if (!$PSCmdlet.ShouldProcess($image, 'Build and test locally only; no registry push')) { return }
    & docker buildx build --platform linux/amd64 --target executor --load -t $image $context | Out-Host
    Assert-Paper ($LASTEXITCODE -eq 0) 'Executor image build failed.'
    & docker run --rm --network none --entrypoint /opt/marketedge/python/bin/python $image -IB -c 'import yfinance; print(yfinance.__version__)' | Out-Host
    Assert-Paper ($LASTEXITCODE -eq 0) 'Image failed offline yfinance import.'
    $id = & docker image inspect $image --format '{{.Id}}'
    Assert-Paper ($LASTEXITCODE -eq 0 -and $id -cmatch '^sha256:[0-9a-f]{64}$') 'Cannot attest local image.'
    return [pscustomobject]@{Image=$image; Tag=$tag; LocalImageId=$id}
}

if ($Action -ne 'Inspect' -and !$identityOnly) {
    Assert-Paper ($ConfigPath -and (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) 'Provide reviewed, reference-only binding JSON via -ConfigPath.'
    $cfg = Read-PaperBinding $ConfigPath $market
    $jobs = @{}; $probes = @{}; $apps = @{}
    foreach ($lane in $lanes) {
        $jobs[$lane] = New-PaperSpec $cfg $lane binding
        $probes[$lane] = New-PaperSpec $cfg $lane $checkMode
        $apps[$lane] = New-PaperSpec $cfg $lane service
    }
    if ($Action -eq 'Plan') {
        @{manualStatusJobs=@($jobs.planner,$jobs.executor); afterExplicitGoOnly=@($apps.planner,$apps.executor)} | ConvertTo-Json -Depth 20
        return
    }
}

function Invoke-PaperArm([string]$id, $api='2025-01-01', $method='GET', $body, [switch]$Optional) {
    if ($method -ne 'GET') {
        $allowed = @(
            if ($Action -eq 'IdentitySmoke') { "PUT $($identityProbe.id)"; "POST $($identityProbe.id)/start" }
            foreach ($lane in $lanes) {
                if ($Action -eq 'Smoke') { "PUT $($jobs[$lane].id)"; "POST $($jobs[$lane].id)/start" }
                if ($Action -eq 'Activate') { "PUT $($apps[$lane].id)"; "POST $($apps[$lane].id)/start" }
            }
        )
        Assert-Paper ("$method $id" -cin $allowed) 'Outside approved worker-only mutation scope.'
    }
    $request = @{Uri="https://management.azure.com${id}?api-version=$api"; Method=$method
        Token=$armToken; Authentication='Bearer'; MaximumRedirection=0; MaximumRetryCount=0; TimeoutSec=90
        SkipHttpErrorCheck=$true; Verbose=$false; Debug=$false}
    if ($null -ne $body) { $request.ContentType='application/json'; $request.Body=ConvertTo-Json $body -Depth 20 -Compress }
    $r = Invoke-WebRequest @request
    if ($Optional -and $r.StatusCode -eq 404) { return }
    Assert-Paper ($r.StatusCode -in 200,201,202,204) "$method $id returned HTTP $($r.StatusCode). Inspect; no automatic retry."
    if ($r.Content) { return ($r.Content | ConvertFrom-Json -AsHashtable -DateKind String) }
}

function Get-CheckedJob($lane) {
    $spec = $jobs[$lane]
    $job = Invoke-PaperArm $spec.id
    Assert-PaperResource $job $spec
    return $job
}
function Confirm-Probes {
    foreach ($lane in $lanes) {
        if ($checkMode -ceq 'binding') {
            # The next owner PUT could immediately release an incumbent to claim work.
            $app = Invoke-PaperArm $apps[$lane].id -Optional
            if ($app) {
                Assert-PaperResource $app $apps[$lane]
                Assert-Paper ($app.properties.runningStatus -ceq 'Stopped') 'Owner enable handoff requires both services absent or verified stopped.'
            }
        }
        $job = Get-CheckedJob $lane
        $history = Invoke-PaperArm "$($job.id)/executions"
        Assert-Paper (!$history.nextLink -and $history.value.Count -gt 0) "Missing or incomplete execution history for $lane."
        foreach ($x in $history.value) { Assert-Paper ($x.properties.startTime) 'Execution start not yet known.' }
        $ordered = @($history.value | Sort-Object { [DateTimeOffset]$_.properties.startTime } -Descending)
        Assert-Paper ($ordered.Count -eq 1 -or $ordered[0].properties.startTime -ne $ordered[1].properties.startTime) 'Concurrent smoke executions; stop and inspect.'
        Assert-PaperEvidence $ordered[0] $job $probes[$lane] ([DateTimeOffset]::UtcNow)
        Write-Host "Verified $market $lane $checkMode --status: $($ordered[0].name) ended $($ordered[0].properties.endTime)"
    }
}
function Ensure-PaperResource($spec) {
    $existing = Invoke-PaperArm $spec.id -Optional
    if ($null -ne $existing) {
        Assert-PaperResource $existing $spec
        if ($Action -eq 'Activate' -and $existing.properties.runningStatus -ceq 'Stopped') {
            $null = Invoke-PaperArm "$($spec.id)/start" -method POST
        }
        return
    }
    $null = Invoke-PaperArm $spec.id -method PUT -body $spec.body
    $deadline = [datetime]::UtcNow.AddMinutes(8)
    do {
        $res = Invoke-PaperArm $spec.id -Optional
        if ($res.properties.provisioningState -ceq 'Succeeded') { Assert-PaperResource $res $spec; return }
        Assert-Paper ($res.properties.provisioningState -notin 'Failed','Canceled','Cancelled' -and [datetime]::UtcNow -lt $deadline) "Provisioning failed or timed out: $($spec.id). No automatic rollback or retry."
        Start-Sleep 5
    } while ($true)
}
function Wait-PaperReplica($spec) {
    $deadline = [datetime]::UtcNow.AddMinutes(5)
    do {
        $app = Invoke-PaperArm $spec.id
        Assert-PaperResource $app $spec
        $p = $app.properties
        $name = $p.latestReadyRevisionName
        if ($p.runningStatus -ceq 'Running' -and $name -cmatch '^[a-z0-9][a-z0-9-]+$' -and $name -ceq $p.latestRevisionName) {
            $rev = Invoke-PaperArm "$($app.id)/revisions/$name"
            Assert-PaperContainer $rev.properties.template $spec.body.properties.template
            if ($true -eq $rev.properties.active -and $rev.properties.healthState -ceq 'Healthy' -and
                $rev.properties.runningState -ceq 'Running' -and $rev.properties.replicas -eq 1) { return }
        }
        Assert-Paper ([datetime]::UtcNow -lt $deadline) "No healthy singleton confirmed: $($spec.id). Inspect both lanes; disable the owner setting if uncertain."
        Start-Sleep 5
    } while ($true)
}

$account = (& az account show --only-show-errors -o json) | ConvertFrom-Json
Assert-Paper ($LASTEXITCODE -eq 0 -and $account.id -eq $subscription -and $account.tenantId -eq $tenant) 'Wrong or unavailable Azure subscription/tenant.'
$raw = & az account get-access-token --subscription $subscription --resource https://management.azure.com/ --query accessToken -o tsv --only-show-errors
Assert-Paper ($LASTEXITCODE -eq 0 -and $raw -is [string] -and $raw.Length -gt 0) 'No authorized ARM operator session.'
$armToken = ConvertTo-SecureString $raw -AsPlainText -Force
Remove-Variable raw
try {
    $targetEnv = if ($identityOnly) { $probeEnvironmentId } else { $environmentId }
    $envResource = Invoke-PaperArm $targetEnv
    $acrResource = Invoke-PaperArm "$group/Microsoft.ContainerRegistry/registries/$acr" '2025-04-01'
    Assert-Paper ($envResource.id -eq $targetEnv -and ($envResource.location -replace ' ','') -eq 'centralindia' -and
        $envResource.properties.provisioningState -ceq 'Succeeded' -and $acrResource.properties.loginServer -ceq $registry -and
        $acrResource.properties.provisioningState -ceq 'Succeeded' -and $false -eq $acrResource.properties.adminUserEnabled -and
        !$acrResource.properties.anonymousPullEnabled) 'Unexpected environment or registry configuration.'
    if ($Action -eq 'Inspect') {
        foreach ($lane in $lanes) {
            $name = "me-paper-$market-$lane"
            [pscustomobject]@{Market=$market; PortfolioId=$portfolioIds[$market]; Lane=$lane
                WorkloadIdentity=$clientIds[$lane]
                SecretPullIdentityPresent=[bool](Invoke-PaperArm "$group/Microsoft.ManagedIdentity/userAssignedIdentities/$name-mi" '2023-01-31' -Optional)
                ManualProbePresent=[bool](Invoke-PaperArm "$group/Microsoft.App/jobs/$name-check" -Optional)
                ServicePresent=[bool](Invoke-PaperArm "$group/Microsoft.App/containerApps/$name" -Optional)}
        }
        return
    }
    if ($identityOnly) {
        $links=Invoke-PaperArm "$targetEnv/storages"
        Assert-Paper ($targetEnv -ne $environmentId -and $links.value -is [array] -and !$links.value.Count -and !$links.nextLink) 'Identity probes require a separate PAPER environment without any storage links.'
        $mi=$null
        if (!$VersionedSecretUrl) {
            $mi=Invoke-PaperArm (Get-ProbeIdentityId $market $Lane) '2023-01-31'
        }
        $identityProbe=New-PaperIdentityProbe $market $Lane $mi $VersionedSecretUrl
        $pullId=$identityProbe.body.properties.configuration.registries[0].identity
        $pull=Invoke-PaperArm $pullId '2023-01-31'
        Assert-Paper ($pull.id -eq $pullId) 'Missing dedicated infrastructure identity.'
        Confirm-ProbeRoles $Lane $mi $pull $VersionedSecretUrl
        Assert-ProbePortfolioRows (Get-ProbePortfolioRows $Lane) $market $Lane
        $trust=$null
        if ($mi) {
            $trust=Get-ProbeTrust $market $Lane $mi
            $fic=Read-ProbeCliJson @('ad','app','federated-credential','list','--id',$clientIds[$Lane])
            if ($Action -ne 'IdentityPlan' -or $fic.Count) { Assert-ProbeTrust $fic $trust }
        }
        if ($Action -eq 'IdentityPlan') {
            # Only the application owner may author the proposed trust; never POST it here.
            @{job=$identityProbe; applicationClientId=$clientIds[$Lane]; proposedTrust=$trust} | ConvertTo-Json -Depth 20
            return
        }
        $image=$identityProbe.body.properties.template.containers[0].image
        $reference=$image.Substring($registry.Length+1)
        $digest = az acr repository show -n $acr --subscription $subscription --image $reference --query digest -o tsv --only-show-errors
        Assert-Paper ($LASTEXITCODE -eq 0 -and $image -ceq "$registry/$repository@$digest") 'Exact reviewed status image unavailable; never substitute a tag.'
        if ($Action -eq 'IdentitySmoke') {
            if (!$PSCmdlet.ShouldProcess($identityProbe.id, 'Stage manual job and submit only the direct --status command')) { return }
            Ensure-PaperResource $identityProbe
            Assert-PaperResource (Invoke-PaperArm $identityProbe.id) $identityProbe
            $null=Invoke-PaperArm "$($identityProbe.id)/start" -method POST -body $identityProbe.body.properties.template
            Write-Host "Submitted identity-only $market $Lane --status. No provider, dispatch or activation evidence."
        } else {
            $actual=Invoke-PaperArm $identityProbe.id
            Assert-PaperResource $actual $identityProbe
            $history=Invoke-PaperArm "$($identityProbe.id)/executions"
            Assert-Paper (!$history.nextLink -and $history.value.Count -and !@($history.value | Where-Object { !$_.properties.startTime }).Count) 'Missing or incomplete execution history.'
            $ordered=@($history.value | Sort-Object { [DateTimeOffset]$_.properties.startTime } -Descending)
            Assert-Paper ($ordered.Count -eq 1 -or $ordered[0].properties.startTime -ne $ordered[1].properties.startTime) 'Concurrent identity checks; inspect.'
            Assert-PaperEvidence $ordered[0] $actual $identityProbe ([DateTimeOffset]::UtcNow)
            Write-Host "Verified cloud identity-only binding: $market $Lane. Not evidence for owner enable or activation."
        }
        return
    }
    $digest = & az acr repository show -n $acr --subscription $subscription --image "$repository@$($cfg.imageDigest)" --query digest -o tsv --only-show-errors
    Assert-Paper ($LASTEXITCODE -eq 0 -and $digest -ceq $cfg.imageDigest) 'Reviewed worker manifest not found in the private PAPER repository.'
    foreach ($lane in $lanes) {
        $mi = @($jobs[$lane].body.identity.userAssignedIdentities.Keys)[0]
        $res = Invoke-PaperArm $mi '2023-01-31'
        Assert-Paper ($res.id -eq $mi -and $res.properties.tenantId -eq $tenant -and $res.properties.clientId -notin $clientIds.Values) 'Missing or invalid dedicated ACA pull/secret identity.'
    }
    if ($Action -eq 'Verify') { Confirm-Probes; return }
    if ($Action -eq 'Activate') { Confirm-Probes }
    $specs = if ($Action -eq 'Activate') { $apps } else { $jobs }
    foreach ($lane in $lanes) {
        $existing = Invoke-PaperArm $specs[$lane].id -Optional
        if ($existing) { Assert-PaperResource $existing $specs[$lane] }
    }
    if (!$PSCmdlet.ShouldProcess("$market $($cfg.portfolioId)", "$Action ($checkMode), both isolated workers")) { return }
    foreach ($lane in $lanes) {
        if ($Action -eq 'Activate') { Confirm-Probes }
        Ensure-PaperResource $specs[$lane]
    }
    if ($Action -eq 'Smoke') {
        foreach ($lane in $lanes) {
            $job = Get-CheckedJob $lane
            # Send the complete reviewed --status container. No executable default is inherited.
            $null = Invoke-PaperArm "$($job.id)/start" -method POST -body $probes[$lane].body.properties.template
            Write-Host "Submitted manual $market $lane $checkMode --status. No schedule change. Run Verify after both terminate."
        }
    } else {
        foreach ($lane in $lanes) { Wait-PaperReplica $apps[$lane] }
        Write-Host 'Both private worker revisions ready. Monitor owner schedule receipts; no manual job submitted.'
    }
} finally { $armToken.Dispose() }
