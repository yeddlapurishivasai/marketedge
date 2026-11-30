#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$file = Join-Path $PSScriptRoot '..\Set-ClawContainerAppAccess.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($file, [ref]$null, [ref]$null)
$fn = $ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Assert-App'}, $false)
. ([scriptblock]::Create($fn.Extent.Text))
$arm = 'https://management.example.invalid'
$id = '/subscriptions/fixture/resourceGroups/test/providers/Microsoft.App/containerApps/test'
$api = 'fixture'
$GatewayContainer = 'gateway'
$ExpectedGatewayImage = 'fixture@sha256:' + 'a'*64
$owner = 'fixture-owner'
$tenant = 'fixture-tenant'
$revName = 'test--ready'
$app = @{id=$id;location='Central India';properties=@{provisioningState='Succeeded';runningStatus='Running'
    latestRevisionName=$revName;latestReadyRevisionName=$revName;configuration=@{activeRevisionsMode='Single'}
    template=@{scale=@{minReplicas=1;maxReplicas=1};containers=@(@{name='gateway';image=$ExpectedGatewayImage;env=@(@{name='MARKETEDGE_ACA_OWNER_OID';value=$owner},
        @{name='MARKETEDGE_ACA_TENANT_ID';value=$tenant})})}}}
function Reset-Fixture {
    $script:revisions = @{value=@(@{name=$revName;id="$id/revisions/$revName";properties=@{
        active=$true;replicas=1;runningState='Running';healthState='Healthy'}})}
    $script:replicas = @{value=@(@{properties=@{containers=@(@{name='gateway';ready=$true;started=$true})}})}
}
function Invoke-Control($url) {
    if ($url -ceq "${arm}${id}/revisions?api-version=$api") { return $revisions }
    if ($url -ceq "${arm}${id}/revisions/$revName/replicas?api-version=$api") { return $replicas }
    throw 'Unexpected probe URL'
}
Reset-Fixture
Assert-App $app
$revisions.value[0].properties.runningState='RunningAtMaxScale'
Assert-App $app
foreach ($change in @(
    {$revisions.value[0].properties.healthState='Unhealthy'},
    {$revisions.value[0].properties.runningState='Stopped'},
    {$revisions.value[0].properties.replicas=0},
    {$revisions.value+=@(@{properties=@{active=$false;replicas=1}})},
    {$replicas.value=@()},
    {$replicas.value[0].properties.containers[0].started=$false},
    {$replicas.value[0].properties.containers[0].ready=$false},
    {$replicas.nextLink='another page'}
)) {
    Reset-Fixture
    & $change
    $rejected=$false
    try { Assert-App $app } catch {
        if ($_.Exception.Message -notmatch 'Cannot attest|replica is not ready') { throw }
        $rejected=$true
    }
    if (!$rejected) { throw 'Expected browser publication to be blocked.' }
}
Write-Host 'PASS: owner browser access requires one healthy, started, ready gateway replica.'

$fn = $ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Assert-SignInConsent'}, $false)
. ([scriptblock]::Create($fn.Extent.Text))
$grant = @{ scope=' openid profile email'; consentType='Principal'; clientId='login'; resourceId='graph'; principalId='owner' }
Assert-SignInConsent @{value=@()} 'login' 'graph' 'owner'
Assert-SignInConsent @{value=@($grant)} 'login' 'graph' 'owner'
foreach ($change in @(@{scope='openid offline_access'},@{scope='User.Read'},@{consentType='AllPrincipals'},
                       @{principalId='other'},@{resourceId='other'},@{clientId='other'})) {
    $bad=$grant.Clone()
    foreach ($k in $change.Keys) { $bad[$k]=$change[$k] }
    try { Assert-SignInConsent @{value=@($bad)} 'login' 'graph' 'owner'; throw 'Invalid consent accepted.' }
    catch { if ($_.Exception.Message -notlike 'Unexpected delegated grant:*') { throw } }
}
Write-Host 'PASS: owner-only OpenID consent is accepted; other permissions and principals are rejected.'
