#requires -Version 7.4
# No live CLI/ARM, Telegram, gateway, scheduler or model calls.
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot 'Enable-ClawContainerTelegram.ps1'
$rev = 'market-edge-claw-01--fixture'
$digest = 'sha256:' + 'a' * 64
$parameters = @{ExpectedRevision=$rev; GatewayDigest=$digest; ListenerDigest=('sha256:' + 'b'*64); ReviewedConfigSha256=('c'*64)}
$mountParameters = @{ExpectedRevision=$rev; GatewayDigest=$digest}
$native = @{name='gateway-credentials';storageType='Secret';secrets=@(
    @{secretRef='planner-client-secret';path='planner-client-secret'},@{secretRef='foundry-api-key';path='foundry-api-key'})}
$mount = @{volumeName='gateway-credentials';mountPath='/mnt/claw-gateway-secrets'}
$prefix = '/subscriptions/5bfc6247-f6ee-4d64-8651-711aac18f8f0/resourceGroups/market-edge-dr-rg-01/providers'
$id = "$prefix/Microsoft.App/containerApps/market-edge-claw-01"
$identity = "$prefix/Microsoft.ManagedIdentity/userAssignedIdentities/market-edge-claw-pull-01"
function Check($condition, [string]$message) { if (!$condition) { throw $message } }
function New-Fixture([switch]$Unprepared) {
    $script:writes = [Collections.Generic.List[string]]::new()
    $script:inputs = [Collections.Generic.List[string]]::new()
    $script:changeDuringInput=$false
    $script:stageError=$false
    $script:expectModelOnly=$false
    $script:replicaLocal=$false
    $script:state = @{
        id=$id; location='Central India'; tags=@{purpose='preserve'}; identity=@{type='UserAssigned';userAssignedIdentities=@{$identity=@{}}}
        properties=@{ environmentId="$prefix/Microsoft.App/managedEnvironments/market-edge-claw-env-01"
            workloadProfileName='Consumption'; provisioningState='Succeeded'; runningStatus='Running';latestReadyRevisionName=$rev;latestRevisionName=$rev
            configuration=@{activeRevisionsMode='Single';identitySettings=@(@{identity=$identity;lifecycle='None'})
                secrets=@('tg-gateway-pair','tg-settings-planner','tg-listener-workload','foundry-api-key','planner-client-secret' | ForEach-Object { @{name=$_} })}
            template=@{revisionSuffix='fixture';scale=@{minReplicas=1;maxReplicas=1};volumes=@(@{name='gw-private';storageType='AzureFile'})
                containers=@(@{name='gateway';image="marketedgeclawacr01.azurecr.io/marketedge/claw-gateway@$digest"
                    resources=@{cpu=0.25;memory='0.5Gi';ephemeralStorage='1Gi'}
                    volumeMounts=@(@{volumeName='gw-private';mountPath='/zeroclaw-data'})
                    env=@(@{name='MARKETEDGE_ACA_OWNER_OID';value='6d3713e2-24d1-4bca-bc0b-2b1b544383a9'},
                        @{name='MARKETEDGE_ACA_TENANT_ID';value='d526fa6e-1799-4b62-b774-984a64102a2d'})
                    probes=@(@{type='Readiness';tcpSocket=@{port=8080}})})}
        }
    }
    if (!$Unprepared) {
        $state.properties.template.volumes+=@($native)
        $state.properties.template.containers[0].volumeMounts+=@($mount)
    }
}
function az {
    Check (($args -join ' ') -ceq 'account get-access-token --subscription 5bfc6247-f6ee-4d64-8651-711aac18f8f0 --resource https://management.azure.com/ --query accessToken -o tsv --only-show-errors') 'Unexpected CLI action or secret in external argv.'
    $global:LASTEXITCODE=0; 'not-an-operator-token'
}
function Read-Host($Prompt,[switch]$AsSecureString) {
    Check ($AsSecureString -and $Prompt -cmatch '^Protected ([a-z-]+) input \(raw secret only; hidden\)$') 'Unsafe/unexpected prompt.'
    $name=$Matches[1]
    $inputs.Add($name)
    if ($changeDuringInput) { $state.properties.configuration.ingress=@{external=$true;targetPort=8080} }
    return (ConvertTo-SecureString "offline-canary-not-a-credential-$name" -AsPlainText -Force)
}
function Invoke-WebRequest {
    param($Uri,$Method,$Authentication,$Token,$MaximumRedirection,$TimeoutSec,$SkipHttpErrorCheck,$Verbose,$Debug,$Body,$ContentType,$Headers,$NoProxy)
    $route = ([uri]$Uri).AbsolutePath.Substring($id.Length)
    $p = $state.properties
    Check ($Uri.StartsWith("https://management.azure.com$id") -and $Authentication -eq 'Bearer') 'Wrong ARM endpoint.'
    $data = switch ("$Method $route") {
        'GET ' { $state; break }
        'GET /revisions' { @{value=@(@{id="$id/revisions/$($p.latestRevisionName)";name=$p.latestRevisionName;properties=@{
            active=$true;healthState='Healthy';runningState='RunningAtMaxScale';replicas=[int]($p.runningStatus -ne 'Stopped')}})}; break }
        "GET /revisions/$($p.latestRevisionName)/replicas" {
            $replicas = @()
            if ($p.runningStatus -ne 'Stopped') {
                $replicas += @{properties=@{containers=(@($p.template.containers | ForEach-Object { @{name=$_.name;ready=$true;started=$true} }) + @(@{name='http-auth';ready=$true;started=$true}))}}
            }
            @{value=$replicas}; break
        }
        'POST /stop' { $writes.Add('stop'); $p.runningStatus='Stopped'; break }
        'PATCH ' {
            $patch = $Body | ConvertFrom-Json -AsHashtable
            if ($patch.properties.configuration) {
                Check ($NoProxy -and $MaximumRedirection -eq 0 -and !$Verbose -and !$Debug -and $p.runningStatus -eq 'Running' -and !$p.configuration.ingress -and
                    $Headers['If-Match'] -ceq '"offline-fixture-etag"' -and $patch.Count -eq 2 -and $patch.properties.Count -eq 1 -and $patch.properties.configuration.Count -eq 1) 'Unsafe secret PATCH.'
                if ($stageError) { return @{StatusCode=409;Content=$Body} }
                $rows=$patch.properties.configuration.secrets
                Check ($rows.Count -eq 5) 'Secret array incomplete.'
                foreach ($row in $rows) {
                    if ($row.name -in 'planner-client-secret','foundry-api-key') {
                        if ($row.keyVaultUrl) {
                            Check ($p.configuration.secrets.Where({$_.name -ceq $row.name -and $_.keyVaultUrl -ceq $row.keyVaultUrl -and $_.identity -ceq $row.identity}).Count -eq 1 -and !$row.Contains('value')) 'Reference changed.'
                            continue
                        }
                    } elseif ($row.name -in 'tg-listener-workload','tg-settings-planner') {
                        $workload = $row.value | ConvertFrom-Json -AsHashtable
                        $expectedId=if ($row.name -ceq 'tg-listener-workload') { $secretIds.TransportClientId } else { $secretIds.SettingsPlannerClientId }
                        Check ($workload.Count -eq 2 -and $workload.clientId -ceq $expectedId -and $workload.clientSecret -ceq "offline-canary-not-a-credential-$($row.name)") 'Incorrect workload credential shape/binding.'
                        continue
                    } else { Check ($row.name -ceq 'tg-gateway-pair') 'Unexpected secret name.' }
                    Check ($row.value -ceq "offline-canary-not-a-credential-$($row.name)") 'Wrong staged source.'
                }
                $writes.Add('stage')
                foreach ($row in $rows) { $row.Remove('value') }
                $p.configuration.secrets=$rows
                break
            }
            Check ($p.runningStatus -eq 'Stopped') 'Patch without drain.'
            $writes.Add('patch')
            Check ($patch.Count -eq 2 -and $patch.location -eq $state.location -and $patch.properties.Count -eq 1) 'Mutation outside template.'
            $t = $patch.properties.template
            if ($t.Contains('volumes')) {
                $existingData = [int](!$replicaLocal)
                $expectedRefs = if ($expectModelOnly) { @('foundry-api-key') } else { @('foundry-api-key','planner-client-secret') }
                $v = $t.volumes[$existingData]
                Check ($t.Count -eq 3 -and $t.containers.Count -eq 1 -and $t.containers[0].name -eq 'gateway' -and
                    $t.containers[0].volumeMounts.Count -eq ($existingData+1) -and $t.containers[0].volumeMounts[$existingData].mountPath -ceq '/mnt/claw-gateway-secrets' -and
                    $t.volumes.Count -eq ($existingData+1) -and ($replicaLocal -or $t.volumes[0].name -ceq 'gw-private') -and
                    $v.storageType -ceq 'Secret' -and ($v.secrets.path | Sort-Object -Unique) -join ',' -ceq ($expectedRefs -join ',') -and
                    $v.secrets.Count -eq $expectedRefs.Count -and !@($v.secrets | Where-Object { $_.path -cne $_.secretRef }).Count
                ) 'Mount prep must preserve state, use explicit filename projections and install no worker.'
                $p.template.volumes=$t.volumes
            } else {
                Check ($t.Count -eq 2 -and $t.containers.Count -eq 2 -and $t.containers[1].name -eq 'telegram' -and !$t.containers[1].volumeMounts -and
                    @($t.containers[1].env | Where-Object { $_.secretRef -and !$_.Contains('value') }).Count -eq 3) 'Incorrect listener secrets or mounts.'
            }
            Check (!$t.containers[0].resources.Contains('ephemeralStorage')) 'Patch included service-assigned storage.'
            $t.containers[0].resources.ephemeralStorage='1Gi'
            $p.template.containers=$t.containers
            $p.template.revisionSuffix=$t.revisionSuffix
            $p.latestRevisionName="market-edge-claw-01--$($t.revisionSuffix)"
            break
        }
        'POST /start' { $writes.Add('start'); $p.runningStatus='Running'; $p.latestReadyRevisionName=$p.latestRevisionName; break }
        default { throw 'Unexpected ARM operation.' }
    }
    return @{StatusCode=200; Headers=@{ETag=@('"offline-fixture-etag"')}; Content=(ConvertTo-Json -InputObject $data -Depth 100 -Compress)}
}
function Denied($run) {
    $failed=$false
    try { & $run } catch { $failed=$true }
    Check $failed 'Unsafe fixture was accepted.'
    Check ($writes.Count -eq 0) 'Unsafe fixture caused mutation.'
}
New-Fixture -Unprepared
$state.properties.configuration.secrets=@()
& $scriptPath @mountParameters -Mode PlanGatewayMount
Check ($writes.Count -eq 0) 'Gateway mount plan mutated.'
Denied { & $scriptPath @mountParameters -Mode PrepareGatewayMount -ParentGo }
$state.properties.configuration.secrets=@(@{name='foundry-api-key'},@{name='planner-client-secret'})
Denied { & $scriptPath @mountParameters -Mode PrepareGatewayMount }
& $scriptPath @mountParameters -Mode PrepareGatewayMount -ParentGo
Check (($writes -join ',') -ceq 'stop,patch,start' -and $state.properties.template.containers.Count -eq 1) 'Gateway-only prep failed.'
$writes.Clear()
& $scriptPath -ExpectedRevision $state.properties.latestReadyRevisionName -GatewayDigest $digest -Mode PrepareGatewayMount -ParentGo
Check ($writes.Count -eq 0) 'Gateway-only prep not idempotent.'
New-Fixture -Unprepared
$replicaLocal=$true
$expectModelOnly=$true
$state.properties.template.volumes=@()
$state.properties.template.containers[0].volumeMounts=$null
$state.properties.configuration.secrets=@(@{name='foundry-api-key'})
& $scriptPath @mountParameters -Mode PrepareGatewayMount -ModelOnly -ParentGo
Check (($writes -join ',') -ceq 'stop,patch,start') 'Direct ACA model-only secret was not projected.'
$writes.Clear()
$newParams=@{ExpectedRevision=$state.properties.latestReadyRevisionName; GatewayDigest=$digest}
& $scriptPath @newParams -Mode PrepareGatewayMount -ModelOnly -ParentGo
Check ($writes.Count -eq 0) 'Repeat model-only prep disturbed pairing.'
Denied { & $scriptPath @newParams -Mode PrepareGatewayMount -ParentGo }
$state.properties.configuration.secrets+=@(@{name='planner-client-secret'})
$expectModelOnly=$false
& $scriptPath @newParams -Mode PrepareGatewayMount -ParentGo
Check (($writes -join ',') -ceq 'stop,patch,start') 'Expected promotion to inline model and planner references without overwriting secrets.'
New-Fixture -Unprepared
Denied { & $scriptPath @parameters -Mode Enable -ParentGo -OwnerSignedInAndPaired }
New-Fixture
& $scriptPath @parameters
Check ($writes.Count -eq 0) 'Plan mutated.'
Denied { & $scriptPath @parameters -Mode Enable -OwnerSignedInAndPaired }
Denied { & $scriptPath @parameters -Mode Enable -ParentGo }
foreach ($change in @(
    { $state.properties.configuration.ingress=@{external=$false;targetPort=8080} },
    { $state.properties.template.scale.maxReplicas=2 },
    { $state.properties.template.containers[0].env[0].value='another-owner' },
    { $state.properties.template.containers[0].env+=@{name='BAD';secretRef='tg-settings-planner'} },
    { $state.properties.template.volumes+=@{name='all';storageType='Secret'} },
    { $state.properties.template.volumes[1]=@{name='gateway-credentials';storageType='Secret'} },
    { $state.properties.template.volumes[1]=@{name='gateway-credentials';storageType='Secret';secrets=@(@{secretRef='tg-gateway-pair';path='foundry-api-key'},@{secretRef='planner-client-secret';path='planner-client-secret'})} },
    { $state.properties.template.containers[0].volumeMounts+=@{volumeName='gw-private';mountPath='/mnt'} },
    { $state.properties.template.containers[0].image='mutable:tag' },
    { $state.properties.configuration.secrets=@() },
    { $state.properties.latestReadyRevisionName='old' }
)) {
    New-Fixture
    & $change
    Denied { & $scriptPath @parameters -Mode Enable -ParentGo -OwnerSignedInAndPaired }
}
New-Fixture
$before = $state.properties.template.containers[0] | ConvertTo-Json -Depth 100 -Compress
& $scriptPath @parameters -Mode Enable -ParentGo -OwnerSignedInAndPaired
Check (($writes -join ',') -ceq 'stop,patch,start') 'Unexpected activation sequence.'
Check ([System.Text.Json.Nodes.JsonNode]::DeepEquals([System.Text.Json.Nodes.JsonNode]::Parse($before),
    [System.Text.Json.Nodes.JsonNode]::Parse(($state.properties.template.containers[0] | ConvertTo-Json -Depth 100 -Compress)))) 'Gateway lost settings.'
$parameters.ExpectedRevision=$state.properties.latestRevisionName
$writes.Clear()
& $scriptPath @parameters -Mode Enable -ParentGo -OwnerSignedInAndPaired
Check ($writes.Count -eq 0) 'Already enabled was mutated.'
$state.properties.template.containers[1].env+=@{name='TG_UNREVIEWED';value='no'}
Denied { & $scriptPath @parameters -Mode Enable -ParentGo -OwnerSignedInAndPaired }
Write-Host 'PASS: offline private activation, preservation, idempotency, and refusal checks.'

$secretIds=@{TransportClientId='10000000-0000-4000-8000-000000000001'; SettingsPlannerClientId='10000000-0000-4000-8000-000000000002'}
$stage=@{Mode='StageSecrets';ParentGo=$true;OwnerSignedInAndPaired=$true}
New-Fixture -Unprepared
$state.properties.configuration.secrets=@()
$log=(& $scriptPath @mountParameters -Mode PlanSecrets -UseProductionPlannerCredential -UseClawFoundryEnvironment *>&1 | Out-String)
Check ($log -match 'CreateFive' -and !$inputs.Count -and !$writes.Count) 'Dry run read a credential or wrote to ARM.'
Denied { & $scriptPath @mountParameters @secretIds -Mode StageSecrets -OwnerSignedInAndPaired }
Denied { & $scriptPath @mountParameters @secretIds -Mode StageSecrets -ParentGo }
Denied { & $scriptPath @mountParameters @stage }
Check (!$inputs.Count) 'Prompt reached before gates.'
$log=(& $scriptPath @mountParameters @stage @secretIds *>&1 | Out-String)
Check (($writes -join ',') -ceq 'stage' -and $inputs.Count -eq 5 -and $log -notmatch 'offline-canary') 'Unsafe secret staging or public output.'
$writes.Clear()
$inputs.Clear()
& $scriptPath @mountParameters @secretIds @stage
Check (!$writes.Count -and !$inputs.Count) 'Staging re-read or rotated an existing set.'
foreach ($change in @(
    { $state.properties.configuration.ingress=@{external=$false} },
    { $state.properties.template.volumes+=@{name='wild';storageType='Secret'} },
    { $state.properties.latestReadyRevisionName='other' },
    { $state.properties.configuration.secrets=@(@{name='outside-scope'}) },
    { $state.properties.configuration.secrets=@(@{name='foundry-api-key'},@{name='planner-client-secret'}) },
    { $state.properties.configuration.secrets=@(@{name='foundry-api-key';keyVaultUrl='https://invalid';identity=$identity}) }
)) {
    New-Fixture -Unprepared
    $state.properties.configuration.secrets=@()
    & $change
    Denied { & $scriptPath @mountParameters @secretIds @stage }
    Check (!$inputs.Count) 'A source was opened before validation.'
}
New-Fixture -Unprepared
$state.properties.configuration.secrets=@()
$script:changeDuringInput=$true
Denied { & $scriptPath @mountParameters @secretIds @stage }
New-Fixture -Unprepared
$state.properties.configuration.secrets=@()
$script:stageError=$true
$failure=$null
try { $null=& $scriptPath @mountParameters @secretIds @stage *>&1 } catch { $failure=$_.Exception.Message }
Check ($failure -match 'HTTP 409' -and $failure -notmatch 'offline-canary' -and !$writes.Count) 'Secret-bearing ARM failure was leaked/retried or not surfaced.'
New-Fixture
$state.properties.configuration.secrets=@('foundry-api-key','planner-client-secret' | ForEach-Object {
    @{name=$_;keyVaultUrl="https://fixture-claw.vault.azure.net/secrets/$_/$('a'*32)";identity=$identity}
})
$log=(& $scriptPath @mountParameters @secretIds @stage *>&1 | Out-String)
Check (($writes -join ',') -ceq 'stage' -and $inputs.Count -eq 3 -and $log -notmatch 'offline-canary') 'Failed pinned-reference preservation.'
Write-Host 'PASS: tested PlanSecrets/CreateFive without inputs or writes; StageSecrets fixed body, no CLI values, pinned refs, missing/unsafe/drift rejection and idempotency (offline).'
