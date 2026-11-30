# Private helpers for Set-ClawPaperWorkers.ps1 and its offline contract tests.
$subscription = '5bfc6247-f6ee-4d64-8651-711aac18f8f0'
$tenant = 'd526fa6e-1799-4b62-b774-984a64102a2d'
$group = "/subscriptions/$subscription/resourceGroups/market-edge-dr-rg-01/providers"
$environmentId = "$group/Microsoft.App/managedEnvironments/market-edge-claw-env-01"
$acr = 'marketedgeclawacr01'
$registry = "${acr}.azurecr.io"
$repository = 'marketedge/paper-schedule'
$portfolioIds = @{ india = '0cc8d4e0-b32f-4008-a30c-49e0920f3e62'; us = 'e415ea48-a5ab-4759-a004-95be7bfe63c8' }
$clientIds = @{ planner = '31a501e5-2ddd-4fba-ad6c-6ca63d5587cc'; executor = 'dae427e9-0df0-4733-ae6e-54e9bd5a1d16' }
$lanes = 'planner','executor'

function Assert-Paper($ok, [string]$message) { if (!$ok) { throw $message } }

function Read-PaperBinding([string]$path, [string]$market) {
    $keys = 'market','portfolioId','imageDigest','plannerSecretUrl','executorSecretUrl','foundrySecretUrl','foundryEndpoint'
    $doc = [System.Text.Json.JsonDocument]::Parse([string](Get-Content -LiteralPath $path -Raw))
    try {
        $cfg = @{}
        foreach ($p in $doc.RootElement.EnumerateObject()) {
            Assert-Paper ($p.Name -cin $keys -and !$cfg.ContainsKey($p.Name)) 'Unexpected or duplicate binding key; never supply secret values.'
            $cfg.Add($p.Name, $p.Value.GetString())
        }
        Assert-Paper ($cfg.Count -eq $keys.Count -and $cfg.market -ceq $market -and $cfg.portfolioId -ceq $portfolioIds[$market]) 'Config must match the pinned market and portfolio.'
        Assert-Paper ($cfg.imageDigest -cmatch '^sha256:[0-9a-f]{64}\z') 'Require reviewed immutable executor image digest.'
        foreach ($purpose in 'planner','executor','foundry') {
            $url = $cfg["${purpose}SecretUrl"]
            Assert-Paper ($url -cmatch "^https://[a-z][a-z0-9-]{1,22}[a-z0-9]\.vault\.azure\.net/secrets/paper-$market-$purpose/[0-9a-f]{32}\z") "Require versioned Key Vault reference for paper-$market-$purpose."
        }
        Assert-Paper ($cfg.foundryEndpoint -cmatch '^https://[a-z0-9][a-z0-9-]*\.(?:openai\.azure|services\.ai\.azure|cognitiveservices\.azure)\.com/openai/v1/responses\z') 'Require approved Foundry Responses endpoint.'
        return $cfg
    } finally { $doc.Dispose() }
}

function New-PaperSpec($cfg, [string]$lane, [ValidateSet('binding','ready','service')]$mode) {
    Assert-Paper ($lane -cin $lanes) 'Invalid PAPER lane.'
    $market = $cfg.market
    $name = "me-paper-$market-$lane"
    $identity = "$group/Microsoft.ManagedIdentity/userAssignedIdentities/$name-mi"
    $service = $mode -ceq 'service'
    if (!$service) { $name += '-check' }
    $prefix = if ($lane -ceq 'planner') { 'MARKETEDGE_PAPER_PLAN' } else { 'MARKETEDGE_PAPER_EXEC' }
    $envMap = [ordered]@{
        MARKETEDGE_PAPER_API_BASE = 'https://market-edge-dr-api-01.azurewebsites.net'
        MARKETEDGE_PAPER_API_APP_ID = '46dd4800-5daf-4625-a493-94607daeba42'
        MARKETEDGE_PAPER_TENANT_ID = $tenant
        MARKETEDGE_PAPER_MARKET = $market
        MARKETEDGE_PAPER_PORTFOLIO_ID = $cfg.portfolioId
        "${prefix}_AUTH" = 'client-secret'
        "${prefix}_CLIENT_ID" = $clientIds[$lane]
    }
    $secretRefs = [ordered]@{ "${prefix}_CLIENT_SECRET" = $lane }
    if ($lane -ceq 'planner') {
        $envMap.MARKETEDGE_FOUNDRY_MODEL = 'gpt-6-sol'
        $envMap.MARKETEDGE_FOUNDRY_ENDPOINT = $cfg.foundryEndpoint
        $secretRefs.MARKETEDGE_FOUNDRY_API_KEY = 'foundry'
    }
    $arguments = @('paper-schedule-worker', $lane)
    if ($service) { $envMap.MARKETEDGE_PAPER_SCHEDULE_WORKER = '1' }
    else { $arguments += '--status'; $envMap.MARKETEDGE_PAPER_CLOUD_PREFLIGHT = $mode }
    $envVars = @(foreach ($k in $envMap.Keys) { @{name=$k; value=$envMap[$k]} })
    $envVars += @(foreach ($k in $secretRefs.Keys) { @{name=$k; secretRef=$secretRefs[$k]} })
    $config = @{
        registries = @(@{server=$registry; identity=$identity})
        identitySettings = @(@{identity=$identity; lifecycle='None'})
        secrets = @(foreach ($k in $secretRefs.Values) { @{name=$k; keyVaultUrl=$cfg["${k}SecretUrl"]; identity=$identity} })
    }
    $template = @{ containers = @(@{
        name=$lane; image="$registry/$repository@$($cfg.imageDigest)"
        command=@('/usr/local/bin/marketedge-swing-shadow'); args=$arguments
        resources=@{cpu=0.25; memory='0.5Gi'}; env=$envVars
    }) }
    $props = @{environmentId=$environmentId; configuration=$config; template=$template}
    if ($service) {
        $kind = 'containerApps'
        $config.activeRevisionsMode = 'Single'
        $template.scale = @{minReplicas=1; maxReplicas=1}
    } else {
        $kind = 'jobs'
        $config.triggerType = 'Manual'
        $config.manualTriggerConfig = @{parallelism=1; replicaCompletionCount=1}
        $config.replicaRetryLimit = 0
        $config.replicaTimeout = 180
    }
    return @{id="$group/Microsoft.App/$kind/$name"; body=@{
        location='centralindia'; tags=@{managedBy='Set-ClawPaperWorkers'; market=$market; lane=$lane}
        identity=@{type='UserAssigned'; userAssignedIdentities=@{$identity=@{}}}; properties=$props
    }}
}

function Assert-PaperContainer($actual, $expected) {
    Assert-Paper ($actual.containers.Count -eq 1 -and !$actual.initContainers -and !$actual.volumes) 'Require one container and no volumes or init containers.'
    $a = $actual.containers[0]; $e = $expected.containers[0]
    Assert-Paper ($a.name -ceq $e.name -and $a.image -ceq $e.image -and !$a.volumeMounts -and !$a.probes -and
        $a.resources.cpu -eq $e.resources.cpu -and $a.resources.memory -ceq $e.resources.memory) 'Worker container/image differs from reviewed spec.'
    foreach ($key in 'command','args') {
        Assert-Paper ($a[$key].Count -eq $e[$key].Count) 'Unexpected command length.'
        for ($i=0; $i -lt $e[$key].Count; $i++) { Assert-Paper ($a[$key][$i] -ceq $e[$key][$i]) 'Unexpected worker command or argument.' }
    }
    Assert-Paper ($a.env.Count -eq $e.env.Count) 'Unexpected worker environment.'
    foreach ($v in $e.env) {
        $found = @($a.env | Where-Object name -CEQ $v.name)
        Assert-Paper ($found.Count -eq 1 -and $found[0].value -ceq $v.value -and $found[0].secretRef -ceq $v.secretRef) "Ambiguous or incorrect worker binding: $($v.name)"
    }
}

function Assert-PaperResource($actual, $spec) {
    $ex = $spec.body; $a = $actual.properties; $e = $ex.properties
    $identities = @($ex.identity.userAssignedIdentities.Keys)
    $identity = $e.configuration.registries[0].identity
    Assert-Paper ($actual.id -eq $spec.id -and ($actual.location -replace ' ','') -eq $ex.location -and
        $actual.tags.managedBy -ceq $ex.tags.managedBy -and $actual.tags.market -ceq $ex.tags.market -and $actual.tags.lane -ceq $ex.tags.lane -and
        $actual.identity.type -ceq 'UserAssigned' -and $actual.identity.userAssignedIdentities.Count -eq $identities.Count -and
        !@($actual.identity.userAssignedIdentities.Keys | Where-Object { $_ -notin $identities }).Count -and
        ($a.environmentId -eq $e.environmentId -or (!$a.environmentId -and $a.managedEnvironmentId -eq $e.environmentId)) -and
        $a.provisioningState -ceq 'Succeeded') 'Refusing unowned, unready or differently bound ACA resource.'
    $c = $a.configuration
    Assert-Paper (!$c.ingress -and !$c.dapr.enabled -and !$a.serviceBinds -and !$a.template.serviceBinds -and
        $c.registries.Count -eq 1 -and $c.registries[0].server -ceq $registry -and $c.registries[0].identity -eq $identity -and
        !$c.registries[0].passwordSecretRef -and !$c.registries[0].username -and
        $c.identitySettings.Count -eq $e.configuration.identitySettings.Count) 'Refusing unexpected ACA access configuration.'
    foreach ($setting in $e.configuration.identitySettings) {
        $matches = @($c.identitySettings | Where-Object { $_.identity -eq $setting.identity -and $_.lifecycle -ceq $setting.lifecycle })
        Assert-Paper ($matches.Count -eq 1) 'Refusing unexpected ACA identity exposure.'
    }
    Assert-Paper ($c.secrets.Count -eq $e.configuration.secrets.Count) 'Unexpected secret count.'
    foreach ($s in $e.configuration.secrets) {
        $found = @($c.secrets | Where-Object name -CEQ $s.name)
        Assert-Paper ($found.Count -eq 1 -and $found[0].keyVaultUrl -ceq $s.keyVaultUrl -and
            $found[0].identity -eq $identity -and !$found[0].value) 'Expected exact versioned Key Vault reference.'
    }
    if ($e.configuration.triggerType) {
        Assert-Paper ($c.triggerType -ceq 'Manual' -and !$c.eventTriggerConfig -and !$c.scheduleTriggerConfig -and
            $null -ne $c.replicaRetryLimit -and $c.replicaRetryLimit -eq 0 -and $c.replicaTimeout -eq 180 -and
            $c.manualTriggerConfig.parallelism -eq 1 -and $c.manualTriggerConfig.replicaCompletionCount -eq 1) 'Refusing non-manual or changed smoke job.'
    } else {
        Assert-Paper ($c.activeRevisionsMode -ceq 'Single' -and !$a.template.scale.rules -and
            $a.template.scale.minReplicas -eq 1 -and $a.template.scale.maxReplicas -eq 1) 'Require private singleton service.'
    }
    Assert-PaperContainer $a.template $e.template
}

function Assert-PaperEvidence($execution, $job, $expected, [DateTimeOffset]$now) {
    $p = $execution.properties
    Assert-Paper ($p.status -ceq 'Succeeded' -and $p.startTime -and $p.endTime -and $job.systemData.lastModifiedAt) 'Missing successful smoke execution or resource modification time.'
    $start = [DateTimeOffset]$p.startTime; $end = [DateTimeOffset]$p.endTime
    Assert-Paper ($start -ge $now.AddMinutes(-15) -and $start -le $end -and $end -le $now -and
        $start -ge [DateTimeOffset]$job.systemData.lastModifiedAt) 'Stale smoke evidence; re-run both cloud status probes.'
    Assert-PaperContainer $p.template $expected.body.properties.template
}
