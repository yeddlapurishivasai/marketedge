#requires -Version 7.4
<#
.SYNOPSIS
Bootstraps the single, private MarketEdge paper gateway. Defaults to read-only inventory.
.EXAMPLE
./deploy/Deploy-ClawContainerApp.ps1 -Stage Platform
.EXAMPLE
./deploy/Deploy-ClawContainerApp.ps1 -Stage Image -ImageTag candidate-001
.EXAMPLE
./deploy/Deploy-ClawContainerApp.ps1 -Stage App -ImageDigest sha256:<64 hex digits from Image>
.EXAMPLE
./deploy/Deploy-ClawContainerApp.ps1 -Stage FencePlan
.EXAMPLE
./deploy/Deploy-ClawContainerApp.ps1 -Stage FenceStorage
.EXAMPLE
./deploy/Deploy-ClawContainerApp.ps1 -Stage FenceDrain
.NOTES
Platform is independent of Docker. Image builds the repository's aca-gateway target, logs
in with the current operator and pushes to private ACR. App accepts only immutable digests
from that repository. No ingress, model credentials, browser setup, jobs or schedules.
Never use this bootstrap to overwrite a revision or a gateway already handed to the edge owner.
FencePlan checks the existing private incumbent and previews only the proposed mount changes.
FenceStorage only creates missing, unattached fence storage. Neither stage stops the app,
opens a file, breaks a lock, reads an account key locally, or publishes an image.
FenceDrain stops only the verified pre-fence writer and checks both legacy revisions for
zero replicas. It never installs an image, starts a revision or clears a sentinel.
App upgrades require a separately reviewed fenced digest and explicit -FinalGo. A server lock
on the second share alone does not fence data writes after loss of that lock.

The r5 scratch test (tests/Test-ClawDisposableSmb.ps1) verified original-bearer authentication
after remount with these exact options. Native v0.9.0 cannot publish its first .secret_key
using a hard link on Azure SMB. The disposable fixture used a private, fsynced temporary key
and RENAME_NOREPLACE under the persistent writer claim. This bootstrap does NOT initialize
or replace production keys. Existing state/key preservation requires a separate owner check.
#>
[CmdletBinding()]
param(
    [ValidateSet('Inspect', 'Platform', 'Image', 'App', 'FencePlan', 'FenceStorage', 'FenceDrain')][string]$Stage = 'Inspect',
    [ValidatePattern('^[a-z0-9][a-z0-9._-]{0,95}$')][string]$ImageTag,
    [ValidatePattern('^sha256:[0-9a-f]{64}$')][string]$ImageDigest,
    [ValidatePattern('^sha256:[0-9a-f]{64}$')][string]$PreviousImageDigest,
    [switch]$FinalGo,
    [ValidateRange(1,60)][int]$WaitMinutes = 15
)
$ErrorActionPreference = 'Stop'
$subscription = '5bfc6247-f6ee-4d64-8651-711aac18f8f0'
$group = "/subscriptions/$subscription/resourceGroups/market-edge-dr-rg-01"
$base = "$group/providers"
$appName = 'market-edge-claw-01'
$envName = 'market-edge-claw-env-01'
$acrName = 'marketedgeclawacr01'
$storeName = 'marketedgeclawdata01'
$repository = 'marketedge/claw-gateway'
$shareName = 'zeroclaw-data'
$appId = "$base/Microsoft.App/containerApps/$appName"
$envId = "$base/Microsoft.App/managedEnvironments/$envName"
$acrId = "$base/Microsoft.ContainerRegistry/registries/$acrName"
$storeId = "$base/Microsoft.Storage/storageAccounts/$storeName"
$identityId = "$base/Microsoft.ManagedIdentity/userAssignedIdentities/market-edge-claw-pull-01"
$shareId = "$storeId/fileServices/default/shares/$shareName"
$mountId = "$envId/storages/$shareName"
$fenceName = 'zeroclaw-fence'
$fenceShareId = "$storeId/fileServices/default/shares/$fenceName"
$fenceLinkId = "$envId/storages/$fenceName"
$legacyOptions = 'uid=65534,gid=65534,dir_mode=0700,file_mode=0600'
$dataOptions = "nobrl,cache=strict,$legacyOptions"
$fenceOptions = 'uid=65534,gid=65534,file_mode=0600,dir_mode=0700'
$ownerOid = '6d3713e2-24d1-4bca-bc0b-2b1b544383a9'
$ownerTenant = 'd526fa6e-1799-4b62-b774-984a64102a2d'
$incumbentDigest = 'sha256:84b1ff479e6326397a8cc97b42359153d7c0ba6e720c2a0886789514a3459b75'
$incumbentRevision = 'market-edge-claw-01--0000001'
$legacyRevisions = @{
    'market-edge-claw-01--orua9fd' = 'sha256:82d9476988c9bdaed3c557835a4b6dba48e58bc9c6346f9c1e0d383e144bf65c'
    $incumbentRevision = $incumbentDigest
}
# Do not set from the command line. Only pin a parent-reviewed build once lock loss,
# including a surviving native child or stale writer, is known to fail closed.
$reviewedFenceDigest = $null
$acrPull = "/subscriptions/$subscription/providers/Microsoft.Authorization/roleDefinitions/7f951dda-4ed3-4680-a7ca-43fe172d538d"
$tags = @{ workload = $appName; purpose = 'exclusive-paper-gateway'; managedBy = 'Deploy-ClawContainerApp' }
$appApi = '2025-01-01'
$acrApi = '2025-04-01'
$storeApi = '2023-05-01'
$identityApi = '2023-01-31'
$roleApi = '2022-04-01'
$deadline = [datetime]::UtcNow.AddMinutes($WaitMinutes)

function Assert-That($condition, [string]$message) {
    if (!$condition) { throw $message }
}
function Wait-Next([string]$reason) {
    if ([datetime]::UtcNow.AddSeconds(6) -ge $deadline) { throw "Timed out: $reason. Inspect; no automatic cleanup." }
    Start-Sleep -Seconds 6
}
function Invoke-Arm([string]$id, [string]$api, [string]$method = 'GET', $body, [switch]$Optional, [switch]$IncludeDeleted) {
    $uri = "https://management.azure.com${id}?api-version=$api"
    if ($IncludeDeleted) { $uri += '&$expand=deleted' }
    if ($method -ne 'GET' -and $Stage -eq 'FenceDrain') {
        Assert-That ($method -eq 'POST' -and $id -eq "$appId/revisions/$incumbentRevision/deactivate" -and
            $null -eq $body) 'Forbidden ARM mutation in drain-only stage.'
    }
    if ($method -ne 'GET' -and $Stage -in 'FencePlan','FenceStorage') {
        $d = $body.properties
        $children = $d.template.resources
        $linkOnly = $id -like "$base/Microsoft.Resources/deployments/claw-mount-*" -and $d.mode -ceq 'Incremental' -and
            $children.Count -eq 1 -and $children[0].type -ceq 'Microsoft.App/managedEnvironments/storages' -and
            $children[0].name -ceq "$envName/$fenceName" -and !$children[0].resources -and !$d.template.outputs
        Assert-That ($Stage -eq 'FenceStorage' -and $method -eq 'PUT' -and ($id -eq $fenceShareId -or $linkOnly)) 'Forbidden ARM mutation in storage-only stage.'
    }
    do {
        $request = @{
            Uri = $uri; Method = $method; Authentication = 'Bearer'; Token = $armToken
            TimeoutSec = 60; MaximumRedirection = 0; SkipHttpErrorCheck = $true
            Verbose = $false; Debug = $false
        }
        if ($null -ne $body) { $request.Body = $body | ConvertTo-Json -Depth 40 -Compress; $request.ContentType = 'application/json' }
        $result = Invoke-WebRequest @request
        if ($Optional -and $result.StatusCode -eq 404) { return }
        if ($method -eq 'GET' -and $result.StatusCode -in 429,502,503,504) { Wait-Next "reading $id"; continue }
        $content = if ($result.Content) { $result.Content | ConvertFrom-Json -AsHashtable }
        if ($result.StatusCode -notin 200,201,202,204) {
            # Never include an unfiltered response (including a PUT body or credentials).
            throw "$method $id returned HTTP $($result.StatusCode) [$($content.error.code)]"
        }
        return $content
    } while ($true)
}
function Get-List([string]$id, [string]$api) {
    $page = Invoke-Arm $id $api
    Assert-That ($page.value -is [array] -and !$page.nextLink) "Incomplete inventory at $id; refusing partial checks."
    $page.value
}
function Wait-Resource([string]$id, [string]$api) {
    do {
        $r = Invoke-Arm $id $api -Optional
        if ($r -and $r.properties.provisioningState -in @($null,'Succeeded')) { return $r }
        if ($r.properties.provisioningState -in 'Failed','Canceled','Cancelled') {
            throw "$id provisioning $($r.properties.provisioningState) [$($r.properties.error.code)]; inspect before retrying."
        }
        Wait-Next "provisioning $id"
    } while ($true)
}
function Assert-Owner($resource) {
    if (!$resource) { return }
    foreach ($key in $tags.Keys) {
        Assert-That ($resource.tags.$key -ceq $tags.$key) "Refusing existing $($resource.id): ownership tag '$key' does not match."
    }
    Assert-That ($resource.location.Replace(' ','').ToLowerInvariant() -eq $location) "Refusing $($resource.id): unexpected location."
}
function Start-Exclusive([string]$id, [string]$api, $existing, [hashtable]$settings) {
    if ($existing) { return }
    Write-Host "Provisioning $id"
    $settings.location = $location
    $settings.tags = $tags
    $null = Invoke-Arm $id $api PUT $settings
}
function Assert-Store($store) {
    Assert-That ($store.kind -eq 'StorageV2' -and $store.sku.name -eq 'Standard_LRS' -and
        $store.properties.allowBlobPublicAccess -eq $false -and $store.properties.supportsHttpsTrafficOnly -and
        $store.properties.minimumTlsVersion -eq 'TLS1_2') 'Incompatible dedicated storage account.'
    # ACA SMB uses an account-wide key: never give the environment a key to other workloads' data.
    foreach ($path in 'blobServices/default/containers','queueServices/default/queues','tableServices/default/tables','fileServices/default/shares') {
        $others = @(Get-List "$storeId/$path" $storeApi | Where-Object { $path -notlike 'fileServices/*' -or $_.id -notin $shareId,$fenceShareId })
        Assert-That (!$others.Count) "Storage is not exclusive: $path contains unrelated data."
    }
}
function Assert-Registry($registry) {
    Assert-That ($registry.sku.name -eq 'Basic' -and $registry.properties.adminUserEnabled -eq $false -and
        !$registry.properties.anonymousPullEnabled -and $registry.properties.roleAssignmentMode -ne 'AbacRepositoryPermissions' -and
        $registry.properties.policies.azureADAuthenticationAsArmPolicy.status -eq 'enabled') 'Incompatible private ACR, admin/anonymous access, or ARM-token pulls disabled.'
}
function Assert-Environment($environment) {
    $profiles = @($environment.properties.workloadProfiles | Where-Object workloadProfileType -ne 'Consumption')
    Assert-That (!$profiles.Count -and $environment.properties.appLogsConfiguration.destination -in @($null,'none','')) 'Incompatible environment billing/logging configuration.'
    foreach ($collection in 'containerApps','jobs') {
        # Check the whole subscription: an environment may serve another resource group.
        foreach ($item in (Get-List "/subscriptions/$subscription/providers/Microsoft.App/$collection" $appApi)) {
            if ($envId -in $item.properties.environmentId,$item.properties.managedEnvironmentId) {
                Assert-That ($item.id -eq $appId) "Refusing shared environment: $($item.id)"
            }
        }
    }
    foreach ($m in (Get-List "$envId/storages" $appApi)) {
        Assert-That ($m.id -in $mountId,$fenceLinkId -and $m.id -eq "$envId/storages/$($m.properties.azureFile.shareName)" -and
            $m.properties.azureFile.accountName -eq $storeName -and $m.properties.azureFile.accessMode -eq 'ReadWrite' -and
            !$m.properties.nfsAzureFile) 'Refusing incompatible environment storage link.'
    }
}
function Get-PullGrant($principal) {
    Get-List "$acrId/providers/Microsoft.Authorization/roleAssignments" $roleApi | Where-Object {
        $_.properties.scope -eq $acrId -and $_.properties.principalId -eq $principal -and
        $_.properties.roleDefinitionId -eq $acrPull -and !$_.properties.condition
    }
}
function Set-FileLink([ValidateSet('zeroclaw-data','zeroclaw-fence')][string]$name = 'zeroclaw-data') {
    if (Invoke-Arm "$envId/storages/$name" $appApi -Optional) { return }
    # Resolve listKeys inside ARM, not in the CLI, terminal, local files or deployment outputs.
    $template = @{
        '$schema' = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#'
        contentVersion = '1.0.0.0'
        resources = @(@{
            type = 'Microsoft.App/managedEnvironments/storages'; apiVersion = $appApi; name = "$envName/$name"
            properties = @{ azureFile = @{ accountName = $storeName; shareName = $name; accessMode = 'ReadWrite'
                accountKey = "[listKeys('$storeId', '$storeApi').keys[0].value]" } }
        })
    }
    $deployment = "$base/Microsoft.Resources/deployments/claw-mount-$([guid]::NewGuid().ToString('N'))"
    $null = Invoke-Arm $deployment '2022-09-01' PUT @{ properties = @{ mode = 'Incremental'; template = $template } }
    $null = Wait-Resource $deployment '2022-09-01'
    Assert-Environment (Invoke-Arm $envId $appApi)
}

$current = az account show --query id -o tsv --only-show-errors
Assert-That ($LASTEXITCODE -eq 0 -and $current -eq $subscription) 'Select the authorized subscription first; refusing to switch CLI context.'
$token = az account get-access-token --subscription $subscription --resource https://management.azure.com/ --query accessToken -o tsv --only-show-errors
Assert-That ($LASTEXITCODE -eq 0 -and $token) 'Cannot authenticate to Azure Resource Manager.'
$armToken = ConvertTo-SecureString $token -AsPlainText -Force
Remove-Variable token
$rg = Invoke-Arm $group '2022-09-01'
$planId = "$base/Microsoft.Web/serverfarms/market-edge-dr-asp-01"
$plan = Invoke-Arm $planId '2023-12-01'
$location = $plan.location.Replace(' ','').ToLowerInvariant()
Assert-That ($plan.id -eq $planId -and $rg.id -eq $group -and $location -eq 'centralindia') 'Unexpected plan, group or region.'
$inventory = @(Get-List "$group/resources" '2021-04-01')
Write-Host "Verified subscription $subscription, plan $($plan.name), group $($rg.name), region $location."
if ($Stage -eq 'Inspect') {
    $inventory | Select-Object id,location
    return
}

$provider = Invoke-Arm "/subscriptions/$subscription/providers/Microsoft.App" '2021-04-01'
Assert-That ($provider.registrationState -eq 'Registered') 'Microsoft.App registration is not complete.'
$envResource = Invoke-Arm $envId $appApi -Optional
$acr = Invoke-Arm $acrId $acrApi -Optional
$store = Invoke-Arm $storeId $storeApi -Optional
$identity = Invoke-Arm $identityId $identityApi -Optional
$app = Invoke-Arm $appId $appApi -Optional
foreach ($resource in $envResource,$acr,$store,$identity,$app) { Assert-Owner $resource }
if ($envResource) { Assert-Environment $envResource }
if ($store -and $store.properties.provisioningState -eq 'Succeeded') { Assert-Store $store }
if ($acr -and $acr.properties.provisioningState -eq 'Succeeded') { Assert-Registry $acr }

if ($Stage -eq 'Platform') {
    Start-Exclusive $envId $appApi $envResource @{ properties = @{ appLogsConfiguration = @{ destination = $null }
        workloadProfiles = @(@{ name = 'Consumption'; workloadProfileType = 'Consumption' }) } }
    Start-Exclusive $acrId $acrApi $acr @{ sku = @{ name = 'Basic' }; properties = @{
        adminUserEnabled = $false; roleAssignmentMode = 'LegacyRegistryPermissions'
        policies = @{ azureADAuthenticationAsArmPolicy = @{ status = 'enabled' } } } }
    Start-Exclusive $storeId $storeApi $store @{ kind = 'StorageV2'; sku = @{ name = 'Standard_LRS' }
        properties = @{ supportsHttpsTrafficOnly = $true; minimumTlsVersion = 'TLS1_2'; allowBlobPublicAccess = $false; allowSharedKeyAccess = $true } }
    Start-Exclusive $identityId $identityApi $identity @{ properties = @{} }
    $identity = Wait-Resource $identityId $identityApi
    $principal = $identity.properties.principalId
    Assert-That ($principal -as [guid]) 'Dedicated pull identity not ready.'
    $acr = Wait-Resource $acrId $acrApi
    Assert-Registry $acr
    if (!(Get-PullGrant $principal)) {
        $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$acrId/${principal}/AcrPull".ToLowerInvariant()))
        $assignment = [guid]::new([byte[]]$hash[0..15])
        $null = Invoke-Arm "$acrId/providers/Microsoft.Authorization/roleAssignments/$assignment" $roleApi PUT @{
            properties = @{ principalId = $principal; principalType = 'ServicePrincipal'; roleDefinitionId = $acrPull }
        }
        while (!(Get-PullGrant $principal)) { Wait-Next 'ACR-scoped AcrPull assignment visibility' }
    }
    $store = Wait-Resource $storeId $storeApi
    Assert-Store $store
    if (!(Invoke-Arm $shareId $storeApi -Optional)) {
        $null = Invoke-Arm $shareId $storeApi PUT @{properties = @{shareQuota = 5; enabledProtocols = 'SMB'}}
    }
    $share = Wait-Resource $shareId $storeApi
    Assert-That ($share.properties.enabledProtocols -eq 'SMB') 'Existing share is not SMB.'
    $envResource = Wait-Resource $envId $appApi
    Assert-Environment $envResource
    Set-FileLink
    Write-Host "Platform ready: $($acr.properties.loginServer); pull principal $principal; dedicated SMB share $storeName/$shareName. No app deployed by Platform."
    return
}

Assert-That ($acr.properties.provisioningState -eq 'Succeeded') 'Run Platform before publishing the image.'
$server = $acr.properties.loginServer
$imageBase = "$server/$repository"

function Invoke-Docker([string[]]$arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Command docker -CommandType Application | Select-Object -First 1).Source)
    $start.UseShellExecute = $false
    foreach ($arg in $arguments) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $ms = [Math]::Max(1, ($deadline - [datetime]::UtcNow).TotalMilliseconds)
        if (!$process.WaitForExit([int]$ms)) {
            $process.Kill($true)
            throw "Timed out: docker $($arguments[0])."
        }
        Assert-That ($process.ExitCode -eq 0) "docker $($arguments[0]) failed ($($process.ExitCode))."
    } finally { $process.Dispose() }
}
function Get-RemoteDigest([string]$reference) {
    $digest = az acr repository show -n $acrName --subscription $subscription --image $reference --query digest -o tsv --only-show-errors
    Assert-That ($LASTEXITCODE -eq 0 -and $digest -cmatch '^sha256:[0-9a-f]{64}$') "Cannot verify manifest in $repository."
    $digest
}
if ($Stage -eq 'Image') {
    Assert-That $ImageTag 'Image requires an explicit candidate -ImageTag.'
    $context = (Resolve-Path (Join-Path $PSScriptRoot '../src/MarketEdge.Claw')).Path
    $dockerfile = Join-Path $context 'Dockerfile'
    Assert-That (Select-String -Quiet -Path $dockerfile -Pattern '(?i)^FROM\s+\S+\s+AS\s+aca-gateway\s*$') 'The aca-gateway Dockerfile target is not present. No image pushed.'
    $ref = "${imageBase}:$ImageTag"
    Invoke-Docker @('build','--quiet','--platform','linux/amd64','--target','aca-gateway','-f',$dockerfile,'-t',$ref,$context)
    $imageUser = docker image inspect --format '{{.Config.User}}' $ref
    Assert-That ($LASTEXITCODE -eq 0 -and $imageUser -in '65534:65534','65534') 'Target must run with UID 65534.'
    $repos = @(az acr repository list --name $acrName --subscription $subscription -o tsv --only-show-errors)
    Assert-That ($LASTEXITCODE -eq 0 -and !@($repos | Where-Object { $_ -ne $repository }).Count) 'Registry inventory failed or ACR contains an unrelated repository.'
    $remoteTags = if ($repos -contains $repository) {
        az acr repository show-tags --name $acrName --subscription $subscription --repository $repository -o tsv --only-show-errors
        Assert-That ($LASTEXITCODE -eq 0) 'Cannot inspect remote tags.'
    }
    if ($remoteTags -contains $ImageTag) {
        $digest = Get-RemoteDigest "${repository}:$ImageTag"
        $local = docker image inspect --format '{{json .RepoDigests}}' $ref | ConvertFrom-Json
        Assert-That ($LASTEXITCODE -eq 0 -and "$imageBase@$digest" -in $local) 'Candidate tag exists with unverified contents. Use a new tag.'
    } else {
        az acr login --name $acrName --subscription $subscription --only-show-errors -o none
        Assert-That ($LASTEXITCODE -eq 0) 'Operator ACR login failed.'
        Invoke-Docker @('push','--quiet',$ref)
        $digest = Get-RemoteDigest "${repository}:$ImageTag"
    }
    Write-Host "Private image: $imageBase@$digest"
    return $digest
}

function Assert-PrivateApp($resource, [string]$expectedImage, [switch]$Fenced) {
    Assert-Owner $resource
    $p = $resource.properties
    $t = $p.template
    $c = $t.containers[0]
    $config = $p.configuration
    Assert-That ($resource.id -eq $appId -and $server -ceq "$acrName.azurecr.io" -and $p.environmentId -eq $envId -and
        $p.managedEnvironmentId -in @($null,$envId) -and !$config.ingress -and
        $config.activeRevisionsMode -eq 'Single' -and $p.workloadProfileName -eq 'Consumption' -and
        $resource.identity.type -eq 'UserAssigned' -and $resource.identity.userAssignedIdentities.Count -eq 1 -and
        $identityId -in $resource.identity.userAssignedIdentities.Keys -and $config.registries.Count -eq 1 -and
        $config.registries[0].identity -eq $identityId -and $config.registries[0].server -eq $server -and
        $config.identitySettings.Count -eq 1 -and $config.identitySettings[0].identity -eq $identityId -and
        $config.identitySettings[0].lifecycle -eq 'None' -and !$config.secrets -and !$config.dapr -and
        !$config.service -and !$config.runtime -and !$t.serviceBinds -and
        $t.containers.Count -eq 1 -and !$t.initContainers -and $c.name -eq 'gateway' -and $c.image -ceq $expectedImage -and
        !$c.command -and !$c.args -and !$c.securityContext -and $c.env.Count -eq 2 -and
        @($c.env | Where-Object { $_.name -ceq 'MARKETEDGE_ACA_OWNER_OID' -and $_.value -ceq $ownerOid }).Count -eq 1 -and
        @($c.env | Where-Object { $_.name -ceq 'MARKETEDGE_ACA_TENANT_ID' -and $_.value -ceq $ownerTenant }).Count -eq 1 -and
        $c.resources.cpu -eq 0.25 -and $c.resources.memory -eq '0.5Gi' -and
        $t.scale.minReplicas -eq 1 -and $t.scale.maxReplicas -eq 1 -and !$t.scale.rules -and
        $c.probes.Count -eq 1 -and $c.probes[0].type -eq 'Readiness' -and
        $c.probes[0].tcpSocket.port -eq 8080 -and !$c.probes[0].tcpSocket.host -and
        $c.probes[0].periodSeconds -eq 5 -and $c.probes[0].timeoutSeconds -eq 2 -and $c.probes[0].failureThreshold -eq 6
    ) 'App differs from the private bootstrap contract. Refusing to modify it; coordinate with its owner.'
    $volumes = @(@{name='gateway-data';share=$shareName;path='/zeroclaw-data';options=$legacyOptions})
    if ($Fenced) {
        $volumes[0].options = $dataOptions
        $volumes += @{name='gateway-fence';share=$fenceName;path='/run/marketedge-fence';options=$fenceOptions}
    }
    Assert-That ($t.volumes.Count -eq $volumes.Count -and $c.volumeMounts.Count -eq $volumes.Count) 'Unexpected number of volumes or mounts.'
    foreach ($want in $volumes) {
        $v = @($t.volumes | Where-Object name -CEQ $want.name)
        $m = @($c.volumeMounts | Where-Object volumeName -CEQ $want.name)
        Assert-That ($v.Count -eq 1 -and $v[0].storageType -ceq 'AzureFile' -and
            $v[0].storageName -ceq $want.share -and $v[0].mountOptions -ceq $want.options -and
            $m.Count -eq 1 -and $m[0].mountPath -ceq $want.path -and !$m[0].subPath) "Incompatible $($want.name) volume or mount."
    }
}

function Get-FenceStorage {
    $all = Invoke-Arm "$storeId/fileServices/default/shares" $storeApi -IncludeDeleted
    Assert-That ($all.value -is [array] -and !$all.nextLink -and
        !@($all.value | Where-Object { $_.properties.deleted -or $_.id -notin $shareId,$fenceShareId }).Count) 'Unexpected or soft-deleted share; do not adopt, recreate or restore it.'
    $data = Invoke-Arm $shareId $storeApi
    $link = Invoke-Arm $mountId $appApi
    Assert-That ($data.id -eq $shareId -and $data.properties.enabledProtocols -ceq 'SMB' -and
        $data.properties.shareQuota -eq 5 -and $link.id -eq $mountId -and
        $link.properties.azureFile.shareName -ceq $shareName -and $link.properties.azureFile.accountName -ceq $storeName -and
        $link.properties.azureFile.accessMode -eq 'ReadWrite') 'Missing or incompatible original data share/link; will not repair or replace it.'
    $f = Invoke-Arm $fenceShareId $storeApi -Optional
    $l = Invoke-Arm $fenceLinkId $appApi -Optional
    if ($f) {
        Assert-That ($f.id -eq $fenceShareId -and $f.properties.enabledProtocols -ceq 'SMB' -and
            $f.properties.shareQuota -eq 1 -and $f.properties.metadata.workload -ceq $appName -and
            $f.properties.metadata.purpose -ceq 'writer-fence' -and !$f.properties.signedIdentifiers -and
            !$f.properties.deleted -and $f.properties.leaseState -ceq 'available') 'Refusing incompatible or leased fence share; never replace it or break a lease.'
    }
    if ($l) {
        Assert-That ($f -and $l.id -eq $fenceLinkId -and $l.properties.azureFile.accountName -ceq $storeName -and
            $l.properties.azureFile.shareName -ceq $fenceName -and $l.properties.azureFile.accessMode -ceq 'ReadWrite') 'Refusing orphaned or incompatible fence link.'
    }
    @{ ShareExists = [bool]$f; LinkExists = [bool]$l }
}
function Get-RepairRevisions {
    $revs = @(Get-List "$appId/revisions" $appApi)
    Assert-That ($revs.Count -gt 0) 'Missing revision inventory.'
    foreach ($rev in $revs) {
        Assert-That ($rev.name -cmatch '^market-edge-claw-01--[a-z0-9-]+$' -and
            $rev.id -eq "$appId/revisions/$($rev.name)" -and $rev.properties.active -is [bool] -and
            $null -ne $rev.properties.replicas) 'Incomplete or foreign revision inventory.'
    }
    $revs
}
function Assert-RevisionTemplate($resource, $revision, [string]$expectedImage, [switch]$Fenced) {
    # Validate the immutable revision itself, not just the app's desired template.
    $snapshot = $resource | ConvertTo-Json -Depth 40 -Compress | ConvertFrom-Json -AsHashtable
    $snapshot.properties.template = $revision.properties.template
    Assert-PrivateApp $snapshot $expectedImage -Fenced:$Fenced
}
function Get-LegacyRevisions($resource) {
    Assert-That ($resource.properties.latestRevisionName -ceq $incumbentRevision) 'Unexpected incumbent revision.'
    $revs = @(Get-RepairRevisions)
    Assert-That ($revs.Count -eq $legacyRevisions.Count) 'Legacy revision inventory changed.'
    foreach ($name in $legacyRevisions.Keys) {
        $match = @($revs | Where-Object name -CEQ $name)
        Assert-That ($match.Count -eq 1) 'Missing or duplicate legacy revision.'
        Assert-RevisionTemplate $resource $match[0] "$imageBase@$($legacyRevisions[$name])"
    }
    $revs
}
function Assert-Incumbent($resource) {
    Assert-PrivateApp $resource "$imageBase@$incumbentDigest"
    Assert-That ($resource.properties.provisioningState -eq 'Succeeded' -and $resource.properties.runningStatus -in 'Running','Stopped') 'Incumbent is transitioning; refusing automatic recovery.'
    $revs = @(Get-LegacyRevisions $resource)
    $active = @($revs | Where-Object { $_.properties.active })
    if (!$active.Count) {
        Wait-IncumbentDrain $incumbentRevision
        return
    }
    Assert-That ($resource.properties.runningStatus -eq 'Running') 'A stopped app still has an active legacy revision; do not start it.'
    Assert-That ($active.Count -eq 1 -and $active[0].name -ceq $resource.properties.latestRevisionName -and
        $active[0].properties.replicas -in 0,1 -and
        !@($revs | Where-Object { !$_.properties.active -and $_.properties.replicas -ne 0 }).Count) 'Revision drift, rollout in progress or overlapping replicas.'
    foreach ($rev in $revs) {
        $replicas = @(Get-List "$($rev.id)/replicas" $appApi)
        Assert-That ($replicas.Count -le [int]$rev.properties.active) 'Unexpected replicas in revision inventory.'
    }
}
function Get-FenceTemplate($resource, [string]$targetImage) {
    $copy = $resource | ConvertTo-Json -Depth 40 -Compress | ConvertFrom-Json -AsHashtable
    $t = $copy.properties.template
    $c = $t.containers[0]
    $c.image = $targetImage
    $t.volumes[0].mountOptions = $dataOptions
    $t.volumes += @{name='gateway-fence';storageType='AzureFile';storageName=$fenceName;mountOptions=$fenceOptions}
    $c.volumeMounts += @{volumeName='gateway-fence';mountPath='/run/marketedge-fence'}
    $null = $c.resources.Remove('ephemeralStorage') # Assigned by ACA
    Assert-PrivateApp $copy $targetImage -Fenced
    $t
}
function Wait-IncumbentDrain($old) {
    do {
        $before = Invoke-Arm $appId $appApi
        Assert-PrivateApp $before "$imageBase@$incumbentDigest"
        Assert-That ($before.properties.latestRevisionName -ceq $old) 'Concurrent rollout; no swap.'
        $revs = @(Get-LegacyRevisions $before)
        Assert-That ($old -in $revs.name -and !@($revs | Where-Object { $_.properties.active -and $_.name -ne $old }).Count) 'Unexpected active revision during drain.'
        $busy = $false
        foreach ($rev in $revs) {
            $replicas = @(Get-List "$($rev.id)/replicas" $appApi)
            if ($rev.properties.active -or $rev.properties.runningState -ne 'Stopped' -or
                $rev.properties.replicas -ne 0 -or $replicas.Count -gt 0) { $busy = $true }
        }
        if (!$busy) { return }
        Wait-Next "deactivating and draining $old (no image patch yet)"
    } while ($true)
}
function Assert-RepairScope {
    foreach ($id in $appId,$envId,$acrId,$storeId,$identityId) {
        $api = if ($id -eq $acrId) {$acrApi} elseif ($id -eq $storeId) {$storeApi} elseif ($id -eq $identityId) {$identityApi} else {$appApi}
        $r = Invoke-Arm $id $api
        Assert-That ($r.id -eq $id) "Unexpected resource at $id."
        Assert-Owner $r
        if ($id -ne $identityId) { Assert-That ($r.properties.provisioningState -eq 'Succeeded') "Resource is not stable: $id." }
        if ($id -eq $envId) { Assert-Environment $r }
        if ($id -eq $storeId) {
            Assert-Store $r
            Assert-That ($r.properties.allowSharedKeyAccess -eq $true) 'Storage key access is disabled; do not change it.'
        }
        if ($id -eq $acrId) { Assert-Registry $r }
        if ($id -eq $appId) { Assert-Incumbent $r }
    }
}

if ($Stage -in 'FencePlan','FenceStorage','FenceDrain') {
    Assert-That (!$FinalGo -and !$PreviousImageDigest -and !$ImageTag -and ($Stage -eq 'FencePlan' -or !$ImageDigest)) 'Storage preparation or draining cannot authorize an image change.'
    Assert-RepairScope
    $state = Get-FenceStorage
    if ($Stage -eq 'FenceDrain') {
        Assert-That ($state.ShareExists -and $state.LinkExists) 'Expected independent fence schema.'
        $app = Invoke-Arm $appId $appApi
        Assert-Incumbent $app
        $revs = @(Get-LegacyRevisions $app)
        if (@($revs | Where-Object { $_.name -ceq $incumbentRevision -and $_.properties.active }).Count) {
            $null = Invoke-Arm "$appId/revisions/$incumbentRevision/deactivate" $appApi POST
        }
        Wait-IncumbentDrain $incumbentRevision
        Write-Host "Both legacy revisions are inactive, Stopped, with zero reported and listed replicas. No replacement started."
        return
    }
    if ($Stage -eq 'FencePlan') {
        $previewImage = if ($ImageDigest) { "$imageBase@$ImageDigest" } else { '<parent digest pending; preview only>' }
        $t = Get-FenceTemplate $app $previewImage
        return [pscustomobject]@{
            Stage='Read-only plan'; Incumbent=$app.properties.latestRevisionName; Storage=$state
            Image=$previewImage; Volumes=$t.volumes; Mounts=$t.containers[0].volumeMounts
            Single=$true; MinReplicas=1; MaxReplicas=1; RuntimeDigestApproved=[bool]$reviewedFenceDigest
        }
    }
    if (!$state.ShareExists) {
        $null = Invoke-Arm $fenceShareId $storeApi PUT @{properties=@{
            shareQuota=1; enabledProtocols='SMB'; metadata=@{workload=$appName;purpose='writer-fence'}
        }}
        $null = Wait-Resource $fenceShareId $storeApi
    }
    if (!$state.LinkExists) {
        Assert-RepairScope
        $state = Get-FenceStorage
        Assert-That $state.ShareExists 'Fence share did not pass read-back; no link created.'
        Set-FileLink $fenceName
    }
    $state = Get-FenceStorage
    Assert-That ($state.ShareExists -and $state.LinkExists) 'Fence schema not ready. Inspect; no automatic cleanup.'
    Assert-Incumbent (Invoke-Arm $appId $appApi)
    Write-Host "Verified SMB share $storeName/$fenceName and its ReadWrite link. No app, file or image operation."
    return
}

Assert-That $ImageDigest 'App requires -ImageDigest as returned by the Image stage.'
$image = "$imageBase@$ImageDigest"
$upgrade = $app -and $app.properties.template.containers[0].image -cne $image
$fenced = $false
if ($upgrade -or $PreviousImageDigest -or $FinalGo -or (!$app -and (Invoke-Arm $fenceShareId $storeApi -Optional))) {
    Assert-That ($app -and $FinalGo -and $reviewedFenceDigest -and $ImageDigest -ceq $reviewedFenceDigest -and
        $PreviousImageDigest -ceq $incumbentDigest -and $ImageDigest -cne $PreviousImageDigest) 'Existing app: refusing rollout before reviewed lock-loss-safe runtime digest, matching incumbent and final GO. No stop, restart or image update.'
}
Assert-That ($identity -and (Get-PullGrant $identity.properties.principalId)) 'Missing dedicated AcrPull assignment. Run Platform.'
Assert-That ($envResource.properties.provisioningState -eq 'Succeeded' -and (Invoke-Arm $mountId $appApi -Optional)) 'Platform is not ready.'
Assert-That ((Get-RemoteDigest "$repository@$ImageDigest") -ceq $ImageDigest) 'Remote manifest digest mismatch.'
if (!$app) {
    $container = @{
        name = 'gateway'; image = $image; resources = @{cpu = 0.25; memory = '0.5Gi'}
        env = @(@{name='MARKETEDGE_ACA_OWNER_OID';value=$ownerOid},@{name='MARKETEDGE_ACA_TENANT_ID';value=$ownerTenant})
        volumeMounts = @(@{ volumeName = 'gateway-data'; mountPath = '/zeroclaw-data' })
        probes = @(@{ type = 'Readiness'; tcpSocket = @{ port = 8080 }; periodSeconds = 5; timeoutSeconds = 2; failureThreshold = 6 })
    }
    Start-Exclusive $appId $appApi $null @{
        identity = @{type = 'UserAssigned'; userAssignedIdentities = @{ $identityId = @{} }}
        properties = @{
            environmentId = $envId; workloadProfileName = 'Consumption'
            configuration = @{ activeRevisionsMode = 'Single'; registries = @(@{server = $server; identity = $identityId})
                identitySettings = @(@{identity = $identityId; lifecycle = 'None'}) }
            template = @{containers = @($container); scale = @{minReplicas = 1; maxReplicas = 1}
                volumes = @(@{name = 'gateway-data'; storageType = 'AzureFile'; storageName = $shareName; mountOptions = $legacyOptions})}
        }
    }
} elseif ($upgrade) {
    Assert-RepairScope
    $state = Get-FenceStorage
    Assert-That ($state.ShareExists -and $state.LinkExists) 'Unverified storage schema; refusing to stop the incumbent.'
    $app = Invoke-Arm $appId $appApi
    Assert-Incumbent $app
    $old = $app.properties.latestRevisionName
    $template = Get-FenceTemplate $app $image

    # Deactivation shuts down the revision and prevents it from being revived on start.
    # Fail closed if ACA disallows this in Single mode. Never switch modes or roll back.
    if (@(Get-LegacyRevisions $app | Where-Object { $_.name -ceq $old -and $_.properties.active }).Count) {
        $null = Invoke-Arm "$appId/revisions/$old/deactivate" $appApi POST
    }
    Wait-IncumbentDrain $old
    $null = Invoke-Arm $appId $appApi PATCH @{properties=@{template=$template}}
    $fenced = $true
} else {
    $fenced = $reviewedFenceDigest -and $ImageDigest -ceq $reviewedFenceDigest
    Assert-PrivateApp $app $image -Fenced:$fenced
}
$app = Wait-Resource $appId $appApi
Assert-PrivateApp $app $image -Fenced:$fenced
do {
    $app = Invoke-Arm $appId $appApi
    Assert-PrivateApp $app $image -Fenced:$fenced
    $revision = $app.properties.latestRevisionName
    if ($revision -and $app.properties.latestReadyRevisionName -eq $revision) {
        $r = Invoke-Arm "$appId/revisions/$revision" $appApi
        $replicas = @(Get-List "$appId/revisions/$revision/replicas" $appApi)
        if ($r.properties.active -and $r.properties.healthState -eq 'Healthy' -and $r.properties.runningState -eq 'Running' -and
            $r.properties.provisioningState -eq 'Provisioned' -and $replicas.Count -eq 1 -and
            @($replicas[0].properties.containers | Where-Object { $_.name -eq 'gateway' -and $_.ready -and $_.started }).Count -eq 1) {
            if ($fenced) {
                Assert-That ($revision -cne $old -and $r.properties.template.containers[0].image -ceq $image) 'Readiness belongs to the incumbent, not the new image.'
                Assert-RevisionTemplate $app $r $image -Fenced
                foreach ($rev in (Get-RepairRevisions | Where-Object name -CNE $revision)) {
                    Assert-That (!$rev.properties.active -and $rev.properties.replicas -eq 0 -and
                        @(Get-List "$($rev.id)/replicas" $appApi).Count -eq 0) 'Unexpected surviving writer after cutover.'
                }
            }
            Write-Host "Private gateway healthy: $revision; 1/1 replica ready; $image; AzureFiles $shareName; no ingress."
            return
        }
    }
    Wait-Next "waiting for private gateway readiness (revision $revision)"
} while ($true)
