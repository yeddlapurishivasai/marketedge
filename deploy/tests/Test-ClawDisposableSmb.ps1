#requires -Version 7.4
<#
.SYNOPSIS
Rehearse r6 paired restart and original-state preservation on two fresh private Azure SMB shares.
.NOTES
Cloud writes require -RunDisposable. Run only under an exclusive maintenance window.
Write and remount are separate single-replica manual executions. Only a public wrapping
key is passed to the first. The second uses a temporary job secret to unwrap the original
fixture bearer in memory; no second pairing is allowed. All ephemeral resources are removed
after confirmed drain; storage soft-delete retention is never altered.
#>
param([switch]$RunDisposable)
$ErrorActionPreference='Stop'
if(!$RunDisposable){throw 'No cloud action. Explicit -RunDisposable is required.'}
$here=$PSScriptRoot
$digest='sha256:f4d70670fd04d2194e4ab3f6ddd83a18b4618020afc69a5a3af8171e086fc1c6'
$null=. (Join-Path $here '..\Deploy-ClawContainerApp.ps1') -Stage Inspect
$envResource=Invoke-Arm $envId $appApi; $store=Invoke-Arm $storeId $storeApi
$identity=Invoke-Arm $identityId $identityApi; $acr=Invoke-Arm $acrId $acrApi; $app=Invoke-Arm $appId $appApi
foreach ($resource in $envResource,$store,$identity,$acr,$app){Assert-Owner $resource}
Assert-Environment $envResource; Assert-Store $store; Assert-Registry $acr
$inventory=Invoke-Arm "$storeId/fileServices/default/shares" $storeApi -IncludeDeleted
# Azure names the deleted resource <share>_<deletion version>. Never admit a later incarnation.
$retired=@{
    'r5p-7fc1078815fa49fd-d'='01DD8034DA57F29F'; 'r5p-7fc1078815fa49fd-f'='01DD8034DAD3F4A6'
    'r5p-a35fb1e447e44981-d'='01DD8036ED25EF72'; 'r5p-a35fb1e447e44981-f'='01DD8036EDB3FE00'
    'r5p-bd6589edb2c0497c-d'='01DD80379EFB09B9'; 'r5p-bd6589edb2c0497c-f'='01DD80379FBE8902'
    'r5p-dd4ebea5cf1449c1-d'='01DD80383BA5D20A'; 'r5p-dd4ebea5cf1449c1-f'='01DD80383C76E8CF'
    'r5p-f5cfbdb092424241-d'='01DD803657A24539'; 'r5p-f5cfbdb092424241-f'='01DD8036581F1872'
}
Assert-That ($inventory.value -is [array] -and !$inventory.nextLink -and !@($inventory.value|Where-Object {
    if ($_.properties.deleted) {
        $_.name -cnotin $retired.Keys -or $_.properties.version -cne $retired[$_.name] -or
            $_.id -ne "$storeId/fileServices/default/shares/$($_.name)_$($retired[$_.name])"
    } else {$_.id -notin $shareId,$fenceShareId}
}).Count) 'Unexpected current shares or tombstones.'
$r=@(Get-List "$appId/revisions" $appApi)
Assert-That ($app.properties.latestRevisionName -ceq $incumbentRevision -and !$app.properties.configuration.ingress -and
    $app.properties.configuration.activeRevisionsMode -ceq 'Single' -and $r.Count -eq 2) 'Production contract drift.'
$server=$acr.properties.loginServer; $imageBase="$server/$repository"
foreach($rev in $r){
    Assert-That ($legacyRevisions.ContainsKey($rev.name) -and $rev.properties.template.containers.Count -eq 1 -and
        $rev.properties.template.containers[0].image -ceq "$imageBase@$($legacyRevisions[$rev.name])" -and
        !$rev.properties.active -and $rev.properties.replicas -eq 0 -and $rev.properties.runningState -ceq 'Stopped' -and
        @(Get-List "$($rev.id)/replicas" $appApi).Count -eq 0) 'Production drain or digest changed.'
}
Assert-That ($server -ceq "$acrName.azurecr.io" -and (Get-PullGrant $identity.properties.principalId)) 'Pull identity drift.'
$img="$imageBase@$digest"
$remote=az acr repository show -n $acrName --subscription $subscription --image "$repository@$digest" --query digest --only-show-errors -o tsv
Assert-That ($LASTEXITCODE -eq 0 -and $remote -ceq $digest) 'Frozen digest not found.'
$run=[guid]::NewGuid().ToString('N').Substring(0,16)
$prefix="r6p-$run"
$job="$base/Microsoft.App/jobs/$prefix"
$dep="$base/Microsoft.Resources/deployments/$prefix"
$names=@("$prefix-d","$prefix-f")
$shares=@($names | ForEach-Object {"$storeId/fileServices/default/shares/$_"})
$links=@($names | ForEach-Object {"$envId/storages/$_"})
$ownedTags=@{probe=$run;purpose='disposable-r6-smb';workload=$appName}
$wrapKey=[Security.Cryptography.RSA]::Create(2048)
$source=Get-Content -Raw -LiteralPath (Join-Path $here 'paired_smb_probe.py')
$deadline=[datetime]::UtcNow.AddMinutes(18)

function ProbeWrite([string]$id,[string]$api,[string]$verb,$payload) {
    $allow = ($verb -eq 'PUT' -and ($id -in $shares -or $id -in $job,$dep)) -or
        ($verb -eq 'DELETE' -and ($id -in $shares -or $id -in $links -or $id -in $job,$dep)) -or
        ($verb -eq 'POST' -and $id -eq "$job/start" -and !$payload)
    Assert-That $allow 'Mutation outside temporary probe scope.'
    $req=@{Uri="https://management.azure.com${id}?api-version=$api";Method=$verb;Authentication='Bearer';Token=$armToken;
        TimeoutSec=65;MaximumRedirection=0;SkipHttpErrorCheck=$true;Verbose=$false;Debug=$false}
    if ($verb -eq 'POST') {$req.ContentType='application/json'}
    if ($payload) {$req.Body=$payload|ConvertTo-Json -Depth 40 -Compress; $req.ContentType='application/json'}
    $rsp=Invoke-WebRequest @req
    if ($rsp.StatusCode -notin 200,201,202,204) {
        $err=$rsp.Content|ConvertFrom-Json -AsHashtable
        throw "$verb $id HTTP $($rsp.StatusCode) [$($err.error.code)]"
    }
}
function Drop($id,$api) {
    ProbeWrite $id $api DELETE
    while (Invoke-Arm $id $api -Optional) {Wait-Next "deleting $id"}
    Write-Host "Removed: $id"
}
function CheckShare($i) {
    $r=Invoke-Arm $shares[$i] $storeApi
    Assert-That ($r.id -eq $shares[$i] -and $r.properties.metadata.probe -ceq $run -and
        $r.properties.enabledProtocols -ceq 'SMB' -and $r.properties.shareQuota -eq 1) 'Unexpected temporary share.'
}
function CheckLink($i) {
    $r=Invoke-Arm $links[$i] $appApi
    Assert-That ($r.id -eq $links[$i] -and $r.properties.azureFile.accountName -ceq $storeName -and
        $r.properties.azureFile.shareName -ceq $names[$i] -and $r.properties.azureFile.accessMode -ceq 'ReadWrite') 'Unexpected temporary link.'
}
function JobBody($phase) {
    $body=@{location=$location;tags=$ownedTags;identity=@{type='UserAssigned';userAssignedIdentities=@{$identityId=@{}}};properties=@{
        environmentId=$envId;workloadProfileName='Consumption';configuration=@{
            triggerType='Manual';replicaTimeout=180;replicaRetryLimit=0;manualTriggerConfig=@{parallelism=1;replicaCompletionCount=1}
            registries=@(@{server=$server;identity=$identityId});identitySettings=@(@{identity=$identityId;lifecycle='None'})
        };template=@{
            containers=@(@{name='probe';image=$img;command=@('/usr/local/bin/python');args=@('-IB','-c',$source,$phase,$names[0],$names[1],$run)
                resources=@{cpu=0.25;memory='0.5Gi'};volumeMounts=@(@{volumeName='probe-data';mountPath='/zeroclaw-data'},@{volumeName='probe-fence';mountPath='/run/marketedge-fence'})})
            volumes=@(@{name='probe-data';storageType='AzureFile';storageName=$names[0];mountOptions=$dataOptions},
                @{name='probe-fence';storageType='AzureFile';storageName=$names[1];mountOptions=$fenceOptions})
        }
    }}
    if ($phase -eq 'write') {
        $body.properties.template.containers[0].env=@(@{name='PROBE_WRAP_PUBLIC';value=$wrapKey.ExportSubjectPublicKeyInfoPem()})
    }else{
        $body.properties.configuration.secrets=@(@{name='scratch-unwrap';value=$wrapKey.ExportPkcs8PrivateKeyPem()})
        $body.properties.template.containers[0].env=@(@{name='PROBE_WRAP_PRIVATE';secretRef='scratch-unwrap'})
    }
    return $body
}
function CheckJob($phase) {
    $r=Invoke-Arm $job $appApi
    $p=$r.properties;$cfg=$p.configuration;$t=$p.template;$c=$t.containers[0]
    Assert-That ($r.id -eq $job -and $r.tags.probe -ceq $run -and $p.provisioningState -eq 'Succeeded' -and
        $p.environmentId -eq $envId -and $p.workloadProfileName -eq 'Consumption' -and !$cfg.ingress -and
        $r.identity.type -eq 'UserAssigned' -and $r.identity.userAssignedIdentities.Count -eq 1 -and $identityId -in $r.identity.userAssignedIdentities.Keys -and
        $cfg.triggerType -ceq 'Manual' -and !$cfg.scheduleTriggerConfig -and !$cfg.eventTriggerConfig -and
        $cfg.manualTriggerConfig.parallelism -eq 1 -and $cfg.manualTriggerConfig.replicaCompletionCount -eq 1 -and
        $null -ne $cfg.replicaRetryLimit -and $cfg.replicaRetryLimit -eq 0 -and $cfg.replicaTimeout -eq 180 -and
        $cfg.identitySettings.Count -eq 1 -and $cfg.identitySettings[0].identity -eq $identityId -and $cfg.identitySettings[0].lifecycle -ceq 'None' -and
        $cfg.registries.Count -eq 1 -and $cfg.registries[0].server -ceq $server -and $cfg.registries[0].identity -eq $identityId -and
        !$t.initContainers -and $t.containers.Count -eq 1 -and $c.name -ceq 'probe' -and $c.image -ceq $img -and $c.env.Count -eq 1 -and
        $c.command.Count -eq 1 -and $c.command[0] -ceq '/usr/local/bin/python' -and $c.args.Count -eq 7 -and
        $c.args[0] -ceq '-IB' -and $c.args[1] -ceq '-c' -and $c.args[2] -ceq $source -and $c.args[3] -ceq $phase -and
        $c.args[4] -ceq $names[0] -and $c.args[5] -ceq $names[1] -and $c.args[6] -ceq $run -and
        $t.volumes.Count -eq 2 -and $c.volumeMounts.Count -eq 2) 'Job identity, execution limits, code, mounts or configuration drifted. Do not start.'
    if ($phase -eq 'write') {
        Assert-That (!$cfg.secrets -and $c.env[0].name -ceq 'PROBE_WRAP_PUBLIC' -and $c.env[0].value -ceq $wrapKey.ExportSubjectPublicKeyInfoPem()) 'Unexpected write-phase environment.'
    } else {
        Assert-That ($cfg.secrets.Count -eq 1 -and $cfg.secrets[0].name -ceq 'scratch-unwrap' -and
            $c.env[0].name -ceq 'PROBE_WRAP_PRIVATE' -and $c.env[0].secretRef -ceq 'scratch-unwrap' -and !$c.env[0].value) 'Unexpected remount-phase environment.'
    }
    $opts=@($dataOptions,$fenceOptions);$paths=@('/zeroclaw-data','/run/marketedge-fence');$vn=@('probe-data','probe-fence')
    foreach($i in 0,1){
        $v=@($t.volumes|Where-Object name -CEQ $vn[$i]);$m=@($c.volumeMounts|Where-Object volumeName -CEQ $vn[$i])
        Assert-That ($v.Count -eq 1 -and $v[0].storageType -ceq 'AzureFile' -and $v[0].storageName -ceq $names[$i] -and
            $v[0].mountOptions -ceq $opts[$i] -and $m.Count -eq 1 -and $m[0].mountPath -ceq $paths[$i] -and !$m[0].subPath) 'Effective job template did not retain isolated SMB mount.'
        CheckShare $i; CheckLink $i
    }
}
function Get-ProbeExecutions {Get-List "$job/executions" $appApi}
function Completed($e) {
    if($e.properties.status -notin 'Succeeded','Failed','Stopped'){return $false}
    Assert-That ($e.name -match "^${prefix}-[a-z0-9]+$") 'Foreign execution.'
    $rp=@(Get-List "$job/executions/$($e.name)/replicas" '2024-02-02-preview')
    Assert-That ($rp.Count -le 1) 'Unexpected extra replica.'
    if(!$rp.Count){return $true}
    $p=$rp[0].properties;$c=$p.containers
    if($p.runningState -ne 'NotRunning' -or $c.Count -ne 1 -or $c[0].name -ne 'probe' -or
        $c[0].runningState -ne 'Terminated' -or $c[0].ready -ne $false -or $c[0].started -ne $false){return $false}
    if ($c[0].runningStateDetails -match 'exit code:\s*(\d+)') {Write-Host "Verified drained $($e.name); probe exit $($Matches[1])."}
    return $true
}
Write-Host "Disposable run: $run; job=$prefix; shares/links=$($names -join ',')"
foreach($i in 0,1){
    Assert-That (!(Invoke-Arm $shares[$i] $storeApi -Optional) -and !(Invoke-Arm $links[$i] $appApi -Optional)) 'Probe resource already exists.'
}
Assert-That (!(Invoke-Arm $job $appApi -Optional) -and !(Invoke-Arm $dep '2022-09-01' -Optional)) 'Probe job or deployment exists.'
$starts=0
try {
    foreach($i in 0,1){
        ProbeWrite $shares[$i] $storeApi PUT @{properties=@{enabledProtocols='SMB';shareQuota=1;metadata=$ownedTags}}
        $null=Wait-Resource $shares[$i] $storeApi; CheckShare $i
    }
    $resources=@(foreach($name in $names){
        @{type='Microsoft.App/managedEnvironments/storages';apiVersion=$appApi;name="$envName/$name"
            properties=@{azureFile=@{accountName=$storeName;shareName=$name;accessMode='ReadWrite';accountKey="[listKeys('$storeId', '$storeApi').keys[0].value]"}}}
    })
    $template=@{'$schema'='https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#';contentVersion='1.0.0.0';resources=$resources}
    ProbeWrite $dep '2022-09-01' PUT @{tags=$ownedTags;properties=@{mode='Incremental';template=$template}}
    $null=Wait-Resource $dep '2022-09-01'
    foreach($i in 0,1){CheckLink $i}
    foreach($phase in 'write','remount'){
        if($starts){CheckJob 'write'}
        ProbeWrite $job $appApi PUT (JobBody $phase)
        $null=Wait-Resource $job $appApi; CheckJob $phase
        $old=@(Get-ProbeExecutions)
        Assert-That ($old.Count -eq $starts -and !@($old|Where-Object {!(Completed $_) -or $_.properties.status -ne 'Succeeded'}).Count) 'Other execution active or prior execution not successful.'
        $starts++
        ProbeWrite "$job/start" $appApi POST
        do {
            $rows=@(Get-ProbeExecutions)
            Assert-That ($rows.Count -le $starts) 'Unexpected execution appeared.'
            $new=@($rows|Where-Object name -NotIn $old.name)
            if($new.Count -eq 1 -and (Completed $new[0])){
                Write-Host "$phase $($new[0].name): $($new[0].properties.status) ($($new[0].properties.startTime) .. $($new[0].properties.endTime))"
                Assert-That ($new[0].properties.status -ceq 'Succeeded') "Real SMB $phase execution failed. No retry."
                break
            }
            Wait-Next "waiting for terminal $phase execution"
        } while($true)
    }
} finally {
    $wrapKey.Dispose()
    $deadline=[datetime]::UtcNow.AddMinutes(6)
    $r=Invoke-Arm $job $appApi -Optional
    if($r){
        Assert-That ($r.id -eq $job -and $r.tags.probe -ceq $run) 'Job cleanup ownership uncertain.'
        $rows=@(Get-ProbeExecutions)
        Assert-That ($rows.Count -eq $starts -and !@($rows|Where-Object {!(Completed $_)}).Count) 'Execution drain uncertain; retain probe resources.'
        Drop $job $appApi
    } else {Assert-That ($starts -eq 0) 'Started job disappeared unexpectedly; retain storage.'}
    $d=Invoke-Arm $dep '2022-09-01' -Optional
    if($d){Assert-That ($d.tags.probe -ceq $run -and $d.properties.provisioningState -in 'Succeeded','Failed','Canceled') 'Link deployment still active or not owned.'}
    foreach($i in 0,1){if(Invoke-Arm $links[$i] $appApi -Optional){CheckLink $i;Drop $links[$i] $appApi}}
    foreach($i in 0,1){if(Invoke-Arm $shares[$i] $storeApi -Optional){CheckShare $i;Drop $shares[$i] $storeApi}}
    if($d){Drop $dep '2022-09-01'}
    Write-Host "Disposable resources absent (GET 404); no share purge or retention change."
}
