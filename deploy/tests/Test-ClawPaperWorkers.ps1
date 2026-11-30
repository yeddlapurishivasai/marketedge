#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$file = Join-Path (Split-Path $PSScriptRoot) 'Set-ClawPaperWorkers.ps1'
. (Join-Path (Split-Path $PSScriptRoot) 'ClawPaperWorkerSpec.ps1')
$path = [IO.Path]::GetTempFileName()
$testState = @{passed=0}
function Check($ok, $why) { if (!$ok) { throw "FAIL: $why" }; $testState.passed++ }
function Refuses([scriptblock]$code, $why) {
    $rejected = $false
    try { $null = & $code } catch { $rejected = $true }
    Check $rejected $why
}
function Copy-Json($obj) { ConvertFrom-Json (ConvertTo-Json $obj -Depth 20) -AsHashtable -DateKind String }
function Save($cfg) { $cfg | ConvertTo-Json | Set-Content -LiteralPath $path }
function Mock-Resource($spec) {
    $r = Copy-Json $spec.body
    $r.id = $spec.id
    $r.properties.provisioningState = 'Succeeded'
    $r.systemData = @{lastModifiedAt=[DateTimeOffset]::UtcNow.AddMinutes(-2).ToString('o')}
    $r.properties.runningStatus='Running'; $r.properties.latestRevisionName='fixture'; $r.properties.latestReadyRevisionName='fixture'
    return $r
}
try {
    foreach ($market in 'us','india') {
        $cfg = @{market=$market; portfolioId=$portfolioIds[$market]; imageDigest=('sha256:'+'1'*64)
            foundryEndpoint='https://approved.openai.azure.com/openai/v1/responses'}
        foreach ($k in 'foundry','planner','executor') { $cfg["${k}SecretUrl"] = "https://fixture-kv.vault.azure.net/secrets/paper-$market-$k/$('0'*32)" }
        Save $cfg
        $plan = & $file -Market $market -Action Plan -ConfigPath $path | ConvertFrom-Json -AsHashtable
        Check ($plan.manualStatusJobs.Count -eq 2 -and $plan.afterExplicitGoOnly.Count -eq 2) 'paired lane manifests'
        foreach ($lane in $lanes) {
            foreach ($mode in 'binding','ready','service') {
                $s = New-PaperSpec $cfg $lane $mode
                $r = Mock-Resource $s
                Assert-PaperResource $r $s
                $container = $r.properties.template.containers[0]; $envs = $container.env
                Check (($envs | Where-Object name -eq MARKETEDGE_PAPER_PORTFOLIO_ID).value -eq $portfolioIds[$market]) 'pinned portfolio'
                Check (($envs | Where-Object name -eq MARKETEDGE_PAPER_MARKET).value -ceq $market) 'pinned market'
                Check (($envs | Where-Object name -like '*_CLIENT_ID').value -ceq $clientIds[$lane]) 'one matching client'
                $count = if ($lane -ceq 'planner') { 2 } else { 1 }
                Check ($r.properties.configuration.secrets.Count -eq $count) 'only lane secrets'
                Check (($container.args -join ' ') -ceq $(if ($mode -eq 'service') {"paper-schedule-worker $lane"} else {"paper-schedule-worker $lane --status"})) 'exact direct command'
                Check ([bool]($envs | Where-Object name -ceq MARKETEDGE_PAPER_SCHEDULE_WORKER) -eq ($mode -ceq 'service')) 'no smoke dispatch'
                Check (!$r.properties.configuration.ingress -and $s.id -notlike '*claw-01*') 'independent no-ingress resources'
            }
        }
        Refuses { & $file -Action Plan -ConfigPath $path -Market $(if ($market -eq 'india') {'us'} else {'india'}) } 'cross-market config'
    }
    foreach ($key in 'imageDigest','portfolioId','foundryEndpoint','plannerSecretUrl','executorSecretUrl','foundrySecretUrl','extra') {
        $bad = Copy-Json $cfg; $bad[$key] = 'unreviewed'; Save $bad
        Refuses { Read-PaperBinding $path india } "bad $key"
    }
    $bad = Copy-Json $cfg; $bad.executorSecretUrl=$cfg.plannerSecretUrl; Save $bad
    Refuses { Read-PaperBinding $path india } 'reused planner credential'
    Save $cfg
    $s = New-PaperSpec $cfg executor binding
    foreach ($change in @(
        {$r.id += 'other'}, {$r.tags.lane='planner'}, {$r.identity.type='SystemAssigned, UserAssigned'},
        {$r.properties.template.containers[0].args[2]='--once'}, {$r.properties.template.containers[0].image='other:latest'},
        {$r.properties.configuration.secrets[0].keyVaultUrl=$cfg.plannerSecretUrl},
        {$r.properties.configuration.triggerType='Schedule'}, {$r.properties.configuration.ingress=@{external=$true}},
        {$r.properties.configuration.identitySettings[0].lifecycle='Main'}, {$r.properties.template.containers[0].env[0].value='other'},
        {$r.properties.template.containers[0].env+=@{name='MARKETEDGE_PAPER_SCHEDULE_WORKER'; value='1'}},
        {$r.properties.template.initContainers=@(@{name='chat'})}
    )) {
        $r = Mock-Resource $s; & $change
        Refuses { Assert-PaperResource $r $s } 'resource drift'
    }
    $r = Mock-Resource $s
    $now = [DateTimeOffset]::UtcNow
    $execution = @{properties=@{status='Succeeded';startTime=$now.AddSeconds(-20);endTime=$now.AddSeconds(-2);template=$r.properties.template}}
    Assert-PaperEvidence $execution $r $s $now
    Refuses { Assert-PaperEvidence $execution $r (New-PaperSpec $cfg executor ready) $now } 'binding smoke is not ready evidence'
    Refuses { Assert-PaperEvidence $execution $r $s $now.AddMinutes(16) } 'stale evidence'
    Refuses { Assert-PaperEvidence $execution $r (New-PaperSpec $cfg planner binding) $now } 'wrong lane evidence'
    $r.systemData.lastModifiedAt = $now.AddSeconds(-3)
    Refuses { Assert-PaperEvidence $execution $r $s $now } 'changed KV binding after smoke'

    # Exercise the entry point with a closed mock ARM server. Unexpected requests throw.
    $cloud = @{}; $writes = [Collections.Generic.List[string]]::new()
    function az {
        $global:LASTEXITCODE=0
        switch ($args[0..1] -join ' ') {
            'account show' { '{"id":"5bfc6247-f6ee-4d64-8651-711aac18f8f0","tenantId":"d526fa6e-1799-4b62-b774-984a64102a2d"}' }
            'account get-access-token' { 'fixture' }
            'acr repository' { $cfg.imageDigest }
            default { throw 'Unexpected CLI request' }
        }
    }
    function Invoke-WebRequest {
        param($Uri,$Method,$Token,$Authentication,$MaximumRedirection,$MaximumRetryCount,$TimeoutSec,$SkipHttpErrorCheck,$Verbose,$Debug,$ContentType,$Body)
        $id = ([uri]$Uri).AbsolutePath
        $value = $null; $code = 200
        if ($Method -ne 'GET') { $writes.Add("$Method $id") }
        if ($id -eq $environmentId -and $Method -ceq 'GET') { $value=@{id=$id;location='Central India';properties=@{provisioningState='Succeeded'}} }
        elseif ($id -eq "$group/Microsoft.ContainerRegistry/registries/$acr" -and $Method -ceq 'GET') { $value=@{properties=@{loginServer=$registry;provisioningState='Succeeded';adminUserEnabled=$false}} }
        elseif ($id -match '/userAssignedIdentities/me-paper-india-(planner|executor)-mi$' -and $Method -ceq 'GET') { $value=@{id=$id;properties=@{tenantId=$tenant;clientId='mock-mi'}} }
        elseif ($id -match '/containerApps/me-paper-india-(planner|executor)/revisions/fixture$' -and $Method -ceq 'GET') {
            $value=@{properties=@{active=$true;healthState='Healthy';runningState='Running';replicas=1;template=$cloud[$id.Replace('/revisions/fixture','')].properties.template}}
        }
        elseif ($id -match '/Microsoft.App/(jobs|containerApps)/me-paper-india-(planner|executor)(-check)?(/executions|/start)?$') {
            if ($Method -ceq 'GET') { if ($cloud.ContainsKey($id)) { $value=$cloud[$id] } else { $code=404 } }
            elseif ($Method -ceq 'PUT' -and !$cloud.ContainsKey($id)) { $cloud[$id]=Mock-Resource @{id=$id;body=($Body | ConvertFrom-Json -AsHashtable)} }
            elseif ($Method -ceq 'POST' -and $id -like '*-check/start') {
                $tmpl=$Body | ConvertFrom-Json -AsHashtable
                Check ($tmpl.containers[0].args[-1] -ceq '--status') 'smoke only starts status override'
                $cloud[$id.Replace('/start','/executions')] = @{value=@(@{name='fixture-check';properties=@{status='Succeeded'
                    startTime=$now.AddSeconds(-20); endTime=$now.AddSeconds(-2); template=$tmpl}})}
            } elseif ($Method -ceq 'POST' -and $id -match '/containerApps/me-paper-india-(planner|executor)/start$') {
                $cloud[$id.Replace('/start','')].properties.runningStatus = 'Running'
            } else { throw 'Unexpected ARM mutation' }
        } else { throw 'Unexpected ARM resource' }
        @{StatusCode=$code; Content=$(if ($null -ne $value) { ConvertTo-Json $value -Depth 25 -Compress })}
    }
    $argsBase = @{Market='india';ConfigPath=$path}
    $go = @{ParentGo=$true;ConfirmPortfolioId=$cfg.portfolioId;Confirm=$false;SharedEnvironmentCleared=$true}
    $checks = @{OwnerChecksComplete=$true;ControlPlaneChecksComplete=$true}
    Refuses { & $file -Action Smoke @argsBase } 'no parent go'
    Refuses { & $file -Action Smoke @argsBase -ParentGo -ConfirmPortfolioId $cfg.portfolioId } 'shared environment not cleared'
    Refuses { & $file -Action Verify @argsBase } 'no execution evidence'
    Refuses { & $file -Action Activate @argsBase @go } 'owner/control plane checks missing'
    Refuses { & $file -Action Activate @argsBase @go @checks } 'no ready smoke'
    Check ($writes.Count -eq 0) 'guarded steps never mutate'
    & $file -Action Smoke @argsBase @go
    & $file -Action Verify @argsBase
    Refuses { & $file -Action Activate @argsBase @go @checks } 'cannot activate with bind-only evidence'
    Check ($writes.Count -eq 4) 'two manual jobs and two status executions only'
    & $file -Action Smoke -RequireReady @argsBase @go
    & $file -Action Verify -RequireReady @argsBase
    $execHistory = "$group/Microsoft.App/jobs/me-paper-india-executor-check/executions"
    $cloud[$execHistory].value[0].properties.status='Failed'
    Refuses { & $file -Action Activate @argsBase @go @checks } 'one ready lane insufficient'
    Check ($writes.Count -eq 6) 'failed pair cannot create either service'
    $cloud[$execHistory].value[0].properties.status='Succeeded'
    & $file -Action Activate @argsBase @go @checks
    Check ($writes.Count -eq 8 -and $writes[-2] -like 'PUT */containerApps/me-paper-india-planner' -and
        $writes[-1] -like 'PUT */containerApps/me-paper-india-executor') 'exact approved pair'
    Refuses { & $file -Action Verify @argsBase } 'owner enable handoff refuses running incumbents'
    foreach ($lane in $lanes) { $cloud["$group/Microsoft.App/containerApps/me-paper-india-$lane"].properties.runningStatus='Stopped' }
    & $file -Action Activate @argsBase @go @checks
    Check ($writes.Count -eq 10 -and $writes[-2] -like 'POST */me-paper-india-planner/start' -and
        $writes[-1] -like 'POST */me-paper-india-executor/start') 'guarded exact restarts only'
    Write-Output "PASS: $($testState.passed) offline worker guard assertions; no live requests."
} finally { Remove-Item -LiteralPath $path }
