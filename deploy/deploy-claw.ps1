<#
.SYNOPSIS
    Builds the replica-local Claw gateway image, pushes it to the private ACR and rolls
    the market-edge-claw-01 Container App to that immutable digest.

.DESCRIPTION
    Builds the `aca-gateway-local` target of src/MarketEdge.Claw/Dockerfile (Rust runner,
    Go owner edge, skills, gateway.py) for linux/amd64 and pushes it to ACR. The app is
    then updated to `<acr>/<repo>@sha256:...` with revision suffix `native-<first 8 hex>`,
    which matches the existing revision naming. Only the image changes: identities,
    secrets, env vars, ingress, scale and probes are left as configured on the app.

    The app runs in Single revision mode with one replica, so the old revision is
    deactivated once the new one is ready. After a replica replacement, re-pair the
    browser dashboard (native pairings live on the container's writable layer).

    Requires Docker Desktop (Linux containers) with buildx, and an Azure CLI login with
    push rights on the ACR and write access to the Container App.

.PARAMETER ResourceGroup
    Azure resource group. Default: market-edge-dr-rg-01

.PARAMETER AppName
    Container App name. Default: market-edge-claw-01

.PARAMETER AcrName
    Azure Container Registry name. Default: marketedgeclawacr01

.PARAMETER Repository
    ACR repository. Default: marketedge/claw-gateway

.PARAMETER ImageTag
    Tag to push. Default: native-<yyyyMMddHHmmss>-<git short sha>

.PARAMETER ImageDigest
    Skip the build and deploy an already-pushed digest (sha256:...).

.PARAMETER WaitMinutes
    How long to wait for the new revision to become healthy. Default: 10

.EXAMPLE
    .\deploy-claw.ps1

.EXAMPLE
    # Roll back / redeploy a known image
    .\deploy-claw.ps1 -ImageDigest sha256:e8bcce5498e5059f85734497a1f3d533798dde8013763011423650e046dbc19e
#>

param(
    [string]$ResourceGroup = "market-edge-dr-rg-01",
    [string]$AppName = "market-edge-claw-01",
    [string]$AcrName = "marketedgeclawacr01",
    [string]$Repository = "marketedge/claw-gateway",
    [ValidatePattern('^[a-z0-9][a-z0-9._-]{0,95}$')][string]$ImageTag,
    [ValidatePattern('^sha256:[0-9a-f]{64}$')][string]$ImageDigest,
    [ValidateRange(1, 60)][int]$WaitMinutes = 10
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ClawDir = Join-Path $RepoRoot "src\MarketEdge.Claw"
$registry = "$AcrName.azurecr.io"

function Invoke-Native([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" }
}

if (-not $ImageDigest) {
    if (-not $ImageTag) {
        $sha = (git -C $RepoRoot rev-parse --short=8 HEAD).Trim()
        $dirty = if (git -C $RepoRoot status --porcelain) { "-dirty" } else { "" }
        $ImageTag = "native-$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))-$sha$dirty"
    }
    $image = "${registry}/${Repository}:$ImageTag"

    Write-Host "Logging in to $registry..." -ForegroundColor Cyan
    Invoke-Native "az acr login" { az acr login --name $AcrName --output none }

    # The aca-gateway-local stage builds FROM a pinned image in this ACR, so log in first.
    Write-Host "Building and pushing $image (target aca-gateway-local)..." -ForegroundColor Cyan
    Invoke-Native "docker buildx build" {
        docker buildx build --platform linux/amd64 --provenance=false --target aca-gateway-local `
            --tag $image --push $ClawDir
    }

    $ImageDigest = (az acr repository show --name $AcrName --image "${Repository}:$ImageTag" --query digest -o tsv).Trim()
    if ($LASTEXITCODE -ne 0 -or $ImageDigest -notmatch '^sha256:[0-9a-f]{64}$') {
        throw "Could not resolve the pushed digest for $image"
    }
    Write-Host "Pushed $ImageDigest" -ForegroundColor Green
}

$pinned = "${registry}/${Repository}@$ImageDigest"
$suffix = "native-" + $ImageDigest.Substring(7, 8)
$revision = "$AppName--$suffix"

$current = az containerapp show -n $AppName -g $ResourceGroup --query "{image:properties.template.containers[0].image, rev:properties.latestReadyRevisionName}" -o json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Could not read $AppName" }
Write-Host "Current: $($current.rev) ($($current.image))"

if ($current.image -eq $pinned) {
    Write-Host "$AppName already runs $ImageDigest; nothing to deploy." -ForegroundColor Yellow
    return $ImageDigest
}

Write-Host "Updating $AppName to $pinned (revision $revision)..." -ForegroundColor Cyan
Invoke-Native "az containerapp update" {
    az containerapp update -n $AppName -g $ResourceGroup --image $pinned --revision-suffix $suffix --output none
}

$deadline = [DateTime]::UtcNow.AddMinutes($WaitMinutes)
do {
    Start-Sleep -Seconds 10
    $r = az containerapp revision show -n $AppName -g $ResourceGroup --revision $revision `
        --query "{active:properties.active, health:properties.healthState, running:properties.runningState, replicas:properties.replicas, state:properties.provisioningState}" -o json 2>$null | ConvertFrom-Json
    if ($r) { Write-Host ("  {0}: provisioning={1} running={2} health={3} replicas={4}" -f $revision, $r.state, $r.running, $r.health, $r.replicas) }
    if ($r.state -eq 'Failed' -or $r.running -eq 'Failed') { throw "Revision $revision failed; check 'az containerapp logs show -n $AppName -g $ResourceGroup'." }
    if ($r.active -and $r.health -eq 'Healthy' -and $r.replicas -ge 1 -and $r.running -match '^Running') { break }
    if ([DateTime]::UtcNow -gt $deadline) { throw "Timed out waiting for $revision to become healthy." }
} while ($true)

Write-Host "`nClaw gateway deployed: $revision ($ImageDigest)" -ForegroundColor Green
Write-Host "Re-pair the owner dashboard if prompted (native pairings do not survive replica replacement)." -ForegroundColor Yellow
return $ImageDigest
