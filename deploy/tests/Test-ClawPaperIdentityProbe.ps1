#requires -Version 7.5
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
. (Join-Path $root ClawPaperWorkerSpec.ps1)
. (Join-Path $root ClawPaperIdentitySpec.ps1)
$fixture=(New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "me-paper-probe-$([guid]::NewGuid())")).FullName
$files='Set-ClawPaperWorkers.ps1','ClawPaperWorkerSpec.ps1','ClawPaperIdentitySpec.ps1'
$state=@{tests=0;writes=0;fic=$null;badRole=$false}
function Check($ok,$msg) { if (!$ok) { throw "TEST: $msg" }; $state.tests++ }
function Refuses([scriptblock]$fn,$pattern) {
    try { $null=& $fn } catch { Check ($_.Exception.Message -like "*$pattern*") "Unexpected failure: $($_.Exception.Message)"; return }
    throw "TEST: expected refusal: $pattern"
}
try {
    foreach ($f in $files) { Copy-Item -LiteralPath (Join-Path $root $f) -Destination $fixture }
    # Replace only the SQL SELECT adapter; no code path in this test opens a DB or reaches Azure.
    Add-Content -LiteralPath (Join-Path $fixture ClawPaperIdentitySpec.ps1) -Value "`nfunction Get-ProbePortfolioRows(`$lane) { return ,`$state.rows }"
    $sut=Join-Path $fixture $files[0]
    $market='india'; $lane='executor'
    $mi=@{id=(Get-ProbeIdentityId $market $lane);properties=@{tenantId=$tenant;clientId=[guid]::NewGuid().ToString();principalId=[guid]::NewGuid().ToString()}}
    $pull=@{id="$group/Microsoft.ManagedIdentity/userAssignedIdentities/me-paper-india-executor-mi";properties=@{
        tenantId=$tenant;clientId=[guid]::NewGuid().ToString();principalId=[guid]::NewGuid().ToString()}}
    $trust=Get-ProbeTrust $market $lane $mi
    $state.rows=@(@{PortfolioId=$portfolioIds.india;TenantId=$tenant;OwnerId='6d3713e2-24d1-4bca-bc0b-2b1b544383a9'
        Market='india';Strategy='long_swing';Archived=$false;CanExecute=$true;CanPlan=$false;CanReadPositions=$false;CanOpenPositions=$false;CanClosePositions=$false;CanUpdatePositions=$false})
    $s=New-PaperIdentityProbe india executor $mi $null
    $state.mi=$mi; $state.pull=$pull; $state.spec=$s
    Check ($s.id -like '*/me-paper-india-executor-idcheck' -and $s.body.properties.environmentId -eq $probeEnvironmentId -and
        $s.body.properties.environmentId -ne $environmentId) 'Exclusive probe namespace'
    foreach ($laneName in 'planner','executor') {
        $ref="https://fixture-kv.vault.azure.net/secrets/paper-india-$laneName/$('a'*32)"
        $ps=New-PaperIdentityProbe india $laneName $null $ref
        Check ($ps.body.properties.configuration.secrets.Count -eq 1 -and $ps.body.properties.configuration.secrets[0].keyVaultUrl -ceq $ref -and
            $ps.body.properties.configuration.identitySettings[0].lifecycle -ceq 'None') 'One lane secret, no exposed platform identity'
        Check ($ps.body.properties.template.containers[0].image -like "*@$secretProbeDigest" -and
            ($ps.body.properties.template.containers[0].args -join ' ') -ceq "paper-schedule-worker $laneName --status" -and
            !@($ps.body.properties.template.containers[0].env | Where-Object name -match 'FOUNDRY|SCHEDULE_WORKER|TELEGRAM').Count) 'Direct identity-only command'
    }
    Refuses { New-PaperIdentityProbe india executor $null $ref.Replace('executor','planner') } 'versioned secret'
    Refuses { New-PaperIdentityProbe india planner $mi $null } 'dedicated assertion'
    foreach ($bad in @(@(),@($trust,$trust),@(@{name=$trust.name;issuer=$trust.issuer;subject=$pull.properties.principalId;audiences=$trust.audiences}))) {
        Refuses { Assert-ProbeTrust $bad $trust } 'federation'
    }
    Refuses { Assert-ProbePortfolioRows @() india executor } 'exactly the selected market'
    Refuses { Assert-ProbePortfolioRows ($state.rows+$state.rows) india executor } 'exactly the selected market'
    Refuses { Assert-ProbePortfolioRows $state.rows us executor } 'exactly the selected market'
    $more=$state.rows[0].Clone(); $more.CanReadPositions=$true
    Refuses { Assert-ProbePortfolioRows @($more) india executor } 'exactly the selected market'
    function az {
        $global:LASTEXITCODE=0; $argsText=$args -join ' '
        if ($argsText -like 'account show *') { @{id=$subscription;tenantId=$tenant} | ConvertTo-Json; return }
        if ($argsText -like 'account get-access-token *management.azure.com/*') { 'fixture'; return }
        if ($argsText -like 'ad sp show *') { @{id=$appPrincipals.executor;appId=$clientIds.executor;enabled=$true} | ConvertTo-Json; return }
        if ($argsText -like 'rest -m GET *') {
            $data=@()
            if ($argsText -like "*$($appPrincipals.executor)/appRoleAssignments*") {
                $data=@(@{resourceId='ee1f81d3-316d-4174-bf79-5bccd61e3c21';appRoleId='17ef566f-c764-48ef-8ba9-b96906d9ddc7'})
            }
            @{value=$data} | ConvertTo-Json; return
        }
        if ($argsText -like 'role assignment list *') {
            if ($argsText -like "*$($state.pull.properties.principalId)*") {
                '[{"scope":"'+$group+'/Microsoft.ContainerRegistry/registries/'+$acr+'","roleDefinitionId":"/roles/7f951dda-4ed3-4680-a7ca-43fe172d538d"}]'
            } elseif ($state.badRole) { '[{"scope":"other","roleDefinitionId":"unrelated"}]' } else { '[]' }; return
        }
        if ($argsText -like 'ad app federated-credential list *') { if ($state.fic) { ConvertTo-Json -InputObject @($state.fic) } else { '[]' }; return }
        if ($argsText -like 'acr repository show *') { $federatedProbeDigest; return }
        throw 'TEST: unexpected CLI route'
    }
    function Invoke-WebRequest {
        param($Uri,$Method,$Token,$Authentication,$MaximumRedirection,$MaximumRetryCount,$TimeoutSec,$SkipHttpErrorCheck,$Verbose,$Debug,$ContentType,$Body)
        $id=([uri]$Uri).AbsolutePath; $res=$null; $code=200
        if ($Method -ne 'GET') { $state.writes++ }
        if ($id -eq $probeEnvironmentId -and $Method -ceq 'GET') { $res=@{id=$id;location='Central India';properties=@{provisioningState='Succeeded'}} }
        elseif ($id -eq "$probeEnvironmentId/storages" -and $Method -ceq 'GET') { $res=@{value=@()} }
        elseif ($id -eq "$group/Microsoft.ContainerRegistry/registries/$acr" -and $Method -ceq 'GET') { $res=@{properties=@{provisioningState='Succeeded';loginServer=$registry;adminUserEnabled=$false}} }
        elseif ($id -eq $state.mi.id -and $Method -ceq 'GET') { $res=$state.mi }
        elseif ($id -eq $state.pull.id -and $Method -ceq 'GET') { $res=$state.pull }
        elseif ($id -eq $state.spec.id -and $Method -ceq 'GET') { $res=$state.job; if (!$res) {$code=404} }
        elseif ($id -eq $state.spec.id -and $Method -ceq 'PUT' -and !$state.job) {
            $r=$Body | ConvertFrom-Json -AsHashtable; $r.id=$id; $r.properties.provisioningState='Succeeded'
            $r.systemData=@{lastModifiedAt=[DateTimeOffset]::UtcNow.AddMinutes(-2)}; $state.job=$r
        } elseif ($id -eq "$($state.spec.id)/start" -and $Method -ceq 'POST') {
            $template=$Body | ConvertFrom-Json -AsHashtable
            Assert-PaperContainer $template $state.spec.body.properties.template
            $state.history=@{value=@(@{properties=@{status='Succeeded';startTime=[DateTimeOffset]::UtcNow.AddSeconds(-5)
                endTime=[DateTimeOffset]::UtcNow.AddSeconds(-1);template=$template}})}
        } elseif ($id -eq "$($state.spec.id)/executions" -and $Method -ceq 'GET') { $res=$state.history }
        else { throw "TEST: unexpected ARM route: $Method $id" }
        @{StatusCode=$code;Content=$(if ($res) {ConvertTo-Json $res -Depth 20})}
    }
    $params=@{Lane='executor';Market='india'}
    $go=@{ParentGo=$true;ConfirmPortfolioId=$portfolioIds.india;IsolationReviewed=$true;Confirm=$false}
    $plan= & $sut @params -Action IdentityPlan | ConvertFrom-Json -AsHashtable
    Check ($plan.proposedTrust.subject -eq $mi.properties.principalId -and $plan.job.body.properties.configuration.secrets.Count -eq 0) 'Truthful owner-only proposed trust'
    Refuses { & $sut @params -Action IdentitySmoke @go } 'federation'
    $state.fic=$trust
    $state.badRole=$true; Refuses { & $sut @params -Action IdentitySmoke @go } 'unrelated privileges'; $state.badRole=$false
    Refuses { & $sut @params -Action IdentitySmoke @go -SharedEnvironmentCleared } 'no dispatch'
    Refuses { & $sut @params -Action Activate @go } 'cannot configure'
    Check ($state.writes -eq 0) 'No write on plan or failed guards'
    & $sut @params -Action IdentitySmoke @go
    & $sut @params -Action IdentityVerify
    Check ($state.writes -eq 2) 'One approved manual job and GET-only status execution'
    $state.job.properties.configuration.identitySettings[0].lifecycle='Main'
    Refuses { & $sut @params -Action IdentityVerify } 'identity exposure'
    Write-Output "PASS: $($state.tests) identity readiness fixtures, no network."
} finally {
    foreach ($f in $files) { Remove-Item -LiteralPath (Join-Path $fixture $f) -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $fixture
}
