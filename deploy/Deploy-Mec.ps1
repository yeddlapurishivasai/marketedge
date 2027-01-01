#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Inspect','Stage','Configure','Probe','Publish','Verify','Close','EnableTab','DisableTab')]
    [string]$Stage = 'Inspect',
    [string]$VerifiedRevision,
    [switch]$UpdateImages
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = '5bfc6247-f6ee-4d64-8651-711aac18f8f0'
$group = 'market-edge-dr-rg-01'
$api = 'market-edge-dr-api-01'
$location = 'centralindia'
$marker = 'mec-research-v1'
$root = "/subscriptions/$subscription/resourceGroups/$group/providers"
$arm = 'https://management.azure.com'
$graph = 'https://graph.microsoft.com'
$version = '2025-01-01'
$tokens = @{}

function Get-MecName($Resources) {
    $owned = @($Resources | Where-Object { $_.tags.mecDeployment -eq $marker })
    $known = @($owned | ForEach-Object { $_.tags.mecApp } | Sort-Object -Unique)
    if ($owned.Count) {
        if ($known.Count -ne 1 -or $known[0] -cnotmatch '\Amec(?:0[1-9]|[1-9][0-9]+)?\z') {
            throw 'Ambiguous MEC deployment. Verify ownership before continuing.'
        }
        return $known[0]
    }
    for ($i=0; $i -lt 10000; $i++) {
        $candidate = if ($i) { 'mec{0:D2}' -f $i } else { 'mec' }
        if (!($Resources | Where-Object { $_.name -in $candidate,"$candidate-env","$candidate-pull" })) {
            return $candidate
        }
    }
    throw 'No unused MEC name found.'
}

function Invoke-MecControl([string]$Url, [string]$Method='GET', $Body, [switch]$Optional) {
    $base = ([uri]$Url).GetLeftPart([UriPartial]::Authority)
    if ($base -notin $arm,$graph) { throw 'Unexpected management endpoint.' }
    if (!$tokens[$base]) {
        $value = az account get-access-token --subscription $subscription --resource "$base/" --only-show-errors --query accessToken -o tsv
        $tokens[$base] = ConvertTo-SecureString -String $value -AsPlainText -Force
    }
    $params = @{ Uri=$Url; Method=$Method; Authentication='Bearer'; Token=$tokens[$base]; TimeoutSec=100
        MaximumRedirection=0; SkipHttpErrorCheck=$true; StatusCodeVariable='status' }
    if ($null -ne $Body) {
        $params.ContentType = 'application/json'
        $params.Body = ConvertTo-Json $Body -Compress -Depth 20
    }
    $result = Invoke-RestMethod @params
    if ($Optional -and $status -eq 404) { return }
    if ($status -notin (200..299)) { throw "$Method $base$(([uri]$Url).AbsolutePath) failed (HTTP $status, $($result.error.code))." }
    return $result
}

function Assert-Owned($Resource, [string]$Id) {
    if ($Resource.id -ne $Id -or $Resource.tags.mecDeployment -cne $marker -or $Resource.tags.mecApp -cne $name -or
        $Resource.location.Replace(' ','') -ne $location) { throw "Refusing to change an unverified resource: $Id" }
}

function Get-MecApp {
    $app = Invoke-MecControl $appUrl -Optional
    if (!$app) { return }
    Assert-Owned $app $appId
    $cfg = $app.properties.configuration
    if ($app.properties.environmentId -ne $environmentId -or $cfg.activeRevisionsMode -ne 'Single' -or
        $cfg.registries.Count -ne 1 -or $cfg.registries[0].server -ne $server -or $cfg.registries[0].identity -ne $pullId -or
        $cfg.identitySettings.Count -ne 1 -or $cfg.identitySettings[0].lifecycle -ne 'None' -or
        $cfg.identitySettings[0].identity -ne $pullId -or $app.identity.type -ne 'UserAssigned' -or
        @($app.identity.userAssignedIdentities.PSObject.Properties).Count -ne 1 -or
        $pullId -notin $app.identity.userAssignedIdentities.PSObject.Properties.Name) {
        throw 'Unexpected MEC environment, registry or identity configuration.'
    }
    return $app
}

function Wait-MecApp {
    $deadline = [datetime]::UtcNow.AddMinutes(10)
    do {
        Start-Sleep -Seconds 8
        $app = Get-MecApp
        $p = $app.properties
        if ($p.provisioningState -in 'Failed','Canceled') { throw 'MEC provisioning failed. Review revision diagnostics.' }
        if ($p.provisioningState -eq 'Succeeded' -and $p.latestRevisionName -and $p.latestReadyRevisionName -eq $p.latestRevisionName) {
            $rev = Invoke-MecControl "$arm$appId/revisions/$($p.latestReadyRevisionName)?api-version=$version"
            if ($rev.properties.active -and $rev.properties.healthState -eq 'Healthy' -and $rev.properties.replicas -eq 1) {
                return $app
            }
        }
    } while ([datetime]::UtcNow -lt $deadline)
    throw 'MEC did not reach a healthy single-replica revision.'
}

function Assert-MecAuth($Auth) {
    $p = $Auth.properties
    $aad = $p.identityProviders.azureActiveDirectory
    $allowed = $aad.validation.defaultAuthorizationPolicy.allowedPrincipals
    if (!$p.platform.enabled -or !$p.httpSettings.requireHttps -or $p.globalValidation.unauthenticatedClientAction -ne 'Return401' -or
        $p.globalValidation.excludedPaths -or $p.login.tokenStore.enabled -or $p.login.allowedExternalRedirectUrls -or
        !$aad.enabled -or $aad.registration.clientId -ne $client -or $aad.registration.openIdIssuer -cne $issuer -or
        $aad.validation.allowedAudiences.Count -ne 1 -or $aad.validation.allowedAudiences[0] -ne $client -or
        $allowed.identities.Count -ne 1 -or $allowed.identities[0] -ne $owner -or $allowed.groups) {
        throw 'Cannot confirm the exact owner, tenant, HTTPS and Entra policy.'
    }
    foreach ($provider in $p.identityProviders.PSObject.Properties) {
        if ($provider.Name -ne 'azureActiveDirectory' -and ($provider.Value.enabled -or
            ($provider.Name -eq 'customOpenIdConnectProviders' -and ($provider.Value.PSObject.Properties | Where-Object { $_.Value.enabled })))) {
            throw 'Unexpected login provider.'
        }
    }
}

function Get-LoginClient {
    $display = "$name-login"
    $description = "Owner login for $appId"
    $uri = "$origin/.auth/login/aad/callback"
    $list = Invoke-MecControl "$graph/v1.0/applications?`$filter=displayName eq '$display'&`$select=appId,id"
    if ($list.'@odata.nextLink' -or $list.value.Count -gt 1) { throw 'Ambiguous login application.' }
    if (!$list.value.Count) {
        if ($Stage -ne 'Stage') { throw 'Stage the dedicated login first.' }
        $registration = Invoke-MecControl "$graph/v1.0/applications" POST @{
            displayName=$display; description=$description; signInAudience='AzureADMyOrg'; requiredResourceAccess=@()
            web=@{ redirectUris=@($uri); implicitGrantSettings=@{enableIdTokenIssuance=$true;enableAccessTokenIssuance=$false} }
        }
    } else {
        $registration = Invoke-MecControl "$graph/v1.0/applications/$($list.value[0].id)"
    }
    if ($registration.description -cne $description -or $registration.signInAudience -ne 'AzureADMyOrg' -or
        $registration.web.redirectUris.Count -ne 1 -or $registration.web.redirectUris[0] -cne $uri -or
        !$registration.web.implicitGrantSettings.enableIdTokenIssuance -or $registration.web.implicitGrantSettings.enableAccessTokenIssuance -or
        $registration.requiredResourceAccess -or $registration.passwordCredentials -or $registration.keyCredentials -or
        $registration.spa.redirectUris -or $registration.publicClient.redirectUris -or $registration.isFallbackPublicClient) {
        throw 'Unexpected login registration. Refusing to adopt it.'
    }
    $id = $registration.appId
    $sp = Invoke-MecControl "$graph/v1.0/servicePrincipals(appId='$id')" -Optional
    if (!$sp -and $Stage -eq 'Stage') {
        $sp = Invoke-MecControl "$graph/v1.0/servicePrincipals" POST @{appId=$id}
    }
    if (!$sp.accountEnabled -or $sp.appId -ne $id -or $sp.appOwnerOrganizationId -ne $tenant) { throw 'Invalid login enterprise application.' }
    return $id
}

function Publish-Image([string]$Target, [string]$Repo) {
    $tag = [guid]::NewGuid().ToString('N')
    $image = "$server/${Repo}:$tag"
    docker buildx build --platform linux/amd64 --provenance=false --target $Target --load -t $image "$PSScriptRoot\..\src\MarketEdge.OpenClaw" | Out-Host
    docker push --quiet $image | Out-Host
    $digest = az acr repository show --subscription $subscription -n $registry --image "${Repo}:$tag" --query digest -o tsv --only-show-errors
    $local = docker image inspect $image --format '{{json .RepoDigests}}' | ConvertFrom-Json
    if ($digest -cnotmatch '^sha256:[0-9a-f]{64}$' -or "$server/$Repo@$digest" -notin $local) { throw "Cannot confirm pushed $Target image." }
    return $digest
}

function New-MecTemplate($Tags, [switch]$WithGateway) {
    $edge = @{
        name="$name-edge"; image="$server/$name-edge@$($Tags.edgeDigest)"
        resources=@{cpu=0.25; memory='0.5Gi'}
        env=@(@{name='MEC_ORIGIN';value=$origin},@{name='MEC_TENANT';value=$tenant},@{name='MEC_OWNER';value=$owner})
        probes=@(@{type='Liveness';tcpSocket=@{port=8080};periodSeconds=20})
    }
    $template = @{ containers=@($edge); scale=@{minReplicas=1;maxReplicas=1} }
    if ($WithGateway) {
        $edge.probes += @{type='Readiness';httpGet=@{path='/readyz';port=8081};timeoutSeconds=4;periodSeconds=10;failureThreshold=12}
        $template.containers += @{
            name=$name; image="$server/$name@$($Tags.gatewayDigest)"; resources=@{cpu=1.0;memory='2Gi'}
            env=@(@{name='MEC_ORIGIN';value=$origin},@{name='MEC_FOUNDRY_BASE_URL';value=$foundryBase},
                @{name='MEC_FOUNDRY_KEY';secretRef='foundry-api-key'})
        }
    }
    return $template
}

function Assert-MecTemplate($App) {
    $template = $App.properties.template
    $expected = New-MecTemplate $App.tags -WithGateway
    if ($template.containers.Count -ne 2 -or $template.scale.minReplicas -ne 1 -or $template.scale.maxReplicas -ne 1 -or
        $template.initContainers -or $template.volumes -or $App.properties.configuration.dapr.enabled) { throw 'Unexpected replica layout.' }
    foreach ($wanted in $expected.containers) {
        $actual = $template.containers | Where-Object name -CEQ $wanted.name
        if (!$actual -or $actual.image -cne $wanted.image -or $actual.image -cnotmatch '@sha256:[a-f0-9]{64}$' -or
            $actual.command -or $actual.args -or $actual.volumeMounts -or $actual.env.Count -ne $wanted.env.Count) { throw 'Unverified image or command.' }
        foreach ($item in $wanted.env) {
            $setting = $actual.env | Where-Object name -CEQ $item.name
            if (!$setting -or $setting.value -cne $item.value -or $setting.secretRef -cne $item.secretRef) {
                throw "Unexpected binding for $($item.name)."
            }
        }
    }
}

function Assert-FoundrySecret($App) {
    if ('foundry-api-key' -notin $App.properties.configuration.secrets.name) {
        throw "Set foundry-api-key privately in Azure Portal > $name > Secrets, then run Configure. Ingress remains closed."
    }
}

function Assert-ProbeResult($Lines, [string]$Revision) {
    $text = ($Lines -join "`n") -replace "`e\[[0-9;]*m",''
    $messages = @($text -split '[\r\n]+' | ForEach-Object { $_.Trim() })
    foreach ($result in 'gpt-6-sol: verified','gpt-6.3-astra: verified',"Verified revision: $Revision") {
        if ($messages -cnotcontains $result) {
            $failure = [regex]::Match($text, 'gpt-6(?:-sol|\.3-astra): (?:HTTP \d{3}|incomplete or unexpected response)')
            throw "Both probes were not confirmed. $($failure.Value) Do not retry paid requests or publish."
        }
        Write-Host $result
    }
}

function Set-ProbeTag([string]$Key, [string]$Revision) {
    $null = Invoke-MecControl "$arm$appId/providers/Microsoft.Resources/tags/default?api-version=2021-04-01" PATCH @{
        operation='Merge'; properties=@{tags=@{$Key=$Revision}}
    }
    $current = Get-MecApp
    if ($current.tags.$Key -cne $Revision -or $current.properties.latestRevisionName -cne $Revision -or
        $current.properties.configuration.ingress) { throw 'Could not confirm the private revision and probe guard.' }
}

function Close-Mec {
    if ((Get-MecApp).properties.configuration.ingress) {
        az containerapp ingress disable --subscription $subscription -n $name -g $group -o none --only-show-errors
    }
    if ((Get-MecApp).properties.configuration.ingress) { throw 'Ingress is still enabled.' }
}

function Test-Published {
    $live = Wait-MecApp
    Assert-MecTemplate $live
    Assert-MecAuth (Invoke-MecControl $authUrl)
    if ($live.tags.probeVerified -cne $live.properties.latestReadyRevisionName) { throw 'The active revision is not verified.' }
    $ingress = $live.properties.configuration.ingress
    if (!$ingress.external -or $ingress.allowInsecure -or $ingress.fqdn -cne $fqdn -or $ingress.targetPort -ne 8080 -or
        $ingress.additionalPortMappings -or $ingress.customDomains -or $ingress.traffic.Count -ne 1 -or
        !$ingress.traffic[0].latestRevision -or $ingress.traffic[0].weight -ne 100) { throw 'Unexpected external ingress.' }
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $clientHttp = [Net.Http.HttpClient]::new($handler)
    try {
        foreach ($path in '/chat','/settings/mcp','/oauth/provider/callback','/','/.auth/login/aad?post_login_redirect_uri=/chat') {
            $request = [Net.Http.HttpRequestMessage]::new('GET',"$origin$path")
            if ($path -eq '/') {
                $request.Headers.Connection.ParseAdd('Upgrade')
                $request.Headers.Upgrade.ParseAdd('websocket')
                $request.Headers.Add('Sec-WebSocket-Version','13')
                $request.Headers.Add('Sec-WebSocket-Key',[Convert]::ToBase64String([guid]::NewGuid().ToByteArray()))
            }
            $response = $clientHttp.Send($request)
            if ($path.StartsWith('/.auth/')) {
                $redirect = $response.Headers.Location
                $query = [Web.HttpUtility]::ParseQueryString($redirect.Query)
                if ([int]$response.StatusCode -ne 302 -or $redirect.Scheme -ne 'https' -or
                    $redirect.Host -ne 'login.microsoftonline.com' -or $redirect.AbsolutePath -ne "/$tenant/oauth2/v2.0/authorize" -or
                    $query['client_id'] -ne $client -or $query['redirect_uri'] -cne "$origin/.auth/login/aad/callback") {
                    throw 'The gateway did not redirect to its dedicated Entra sign-in.'
                }
            } elseif ([int]$response.StatusCode -ne 401) { throw "Expected HTTP 401 on $path." }
            $response.Dispose()
            $request.Dispose()
        }
    } finally { $clientHttp.Dispose() }
    Write-Host "Verified owner-only gateway: $origin"
}

if ($MyInvocation.InvocationName -eq '.') { return }
$context = az account show --only-show-errors -o json | ConvertFrom-Json
if ($context.id -ne $subscription -or $context.environmentName -ne 'AzureCloud') { throw 'Select the expected Azure subscription first.' }
$tenant = $context.tenantId
$settings = @{}
az webapp config appsettings list -g $group -n $api --subscription $subscription --only-show-errors -o json `
    --query "[?name=='AzureAd__Enabled' || name=='AzureAd__TenantId' || name=='MarketEdge__RootAdminObjectId' || name=='AzureAiFoundry__Endpoint' || name=='AzureAiFoundry__Model' || name=='OpenClaw__PublicOrigin']" |
    ConvertFrom-Json | ForEach-Object { $settings[$_.name]=$_.value }
$owner = $settings.MarketEdge__RootAdminObjectId
if ($settings.AzureAd__Enabled -ne 'true' -or $settings.AzureAd__TenantId -ne $tenant -or
    !($owner -as [guid]) -or [guid]$owner -eq [guid]::Empty) { throw 'Root user or tenant is not configured.' }
$owner = ([guid]$owner).ToString()
$foundry = (Get-Content -Raw -LiteralPath "$PSScriptRoot\..\src\MarketEdge.Api\appsettings.json" | ConvertFrom-Json).AzureAiFoundry
if ($settings.AzureAiFoundry__Model -cne 'gpt-6-sol' -or $settings.AzureAiFoundry__Endpoint -cne $foundry.Endpoint -or
    $foundry.Endpoint -cnotmatch '\Ahttps://[a-z0-9-]+\.(openai|services\.ai|cognitiveservices)\.azure\.com/openai/v1/responses\z') {
    throw 'Unexpected Foundry configuration.'
}
$foundryBase = $foundry.Endpoint -creplace '/responses\z',''
$resources = @(az resource list --subscription $subscription -g $group --query '[].{name:name,id:id,tags:tags,location:location}' -o json --only-show-errors | ConvertFrom-Json | ForEach-Object { $_ })
$name = Get-MecName $resources
$envName = "$name-env"
$pull = "$name-pull"
$registry = "${name}acr$($subscription.Substring(0,8))"
$server = "$registry.azurecr.io"
$appId = "$root/Microsoft.App/containerApps/$name"
$appUrl = "$arm${appId}?api-version=$version"
$authUrl = "$arm$appId/authConfigs/current?api-version=$version"
$environmentId = "$root/Microsoft.App/managedEnvironments/$envName"
$pullId = "$root/Microsoft.ManagedIdentity/userAssignedIdentities/$pull"
$registryId = "$root/Microsoft.ContainerRegistry/registries/$registry"
$issuer = "https://login.microsoftonline.com/$tenant/v2.0"
$tags = @{mecDeployment=$marker;mecApp=$name}
$tagArgs = @("mecDeployment=$marker","mecApp=$name")
foreach ($r in $resources | Where-Object { $_.id -in $appId,$environmentId,$pullId,$registryId }) { Assert-Owned $r $r.id }
$app = Get-MecApp
if ($Stage -eq 'Inspect') {
    [pscustomobject]@{ Name=$name; Environment=$envName; Registry=$registry; Exists=[bool]$app
        Published=[bool]$app.properties.configuration.ingress; Revision=$app.properties.latestReadyRevisionName
        SecretConfigured=('foundry-api-key' -in $app.properties.configuration.secrets.name); TabEnabled=[bool]$settings.OpenClaw__PublicOrigin }
    return
}
if ($Stage -eq 'Close') { Close-Mec; return }
if ($Stage -eq 'DisableTab') {
    if ($settings.OpenClaw__PublicOrigin) {
        az webapp config appsettings delete --subscription $subscription -g $group -n $api --setting-names OpenClaw__PublicOrigin -o none --only-show-errors
    }
    return
}
if ($Stage -eq 'Stage') {
    if ($app.properties.configuration.ingress) { throw 'Close the published gateway before restaging.' }
    if ($environmentId -notin $resources.id) {
        az containerapp env create --subscription $subscription -g $group -n $envName -l $location --logs-destination none --tags @tagArgs --only-show-errors -o none
    }
}
$environment = Invoke-MecControl "$arm${environmentId}?api-version=$version"
Assert-Owned $environment $environmentId
$domain = $environment.properties.defaultDomain
if ($domain -cnotmatch '\A[a-z0-9-]+\.centralindia\.azurecontainerapps\.io\z') { throw 'Invalid environment domain.' }
$fqdn = "$name.$domain"
$origin = "https://$fqdn"
$user = Invoke-MecControl "$graph/v1.0/users/${owner}?`$select=id,accountEnabled"
if (!$user.accountEnabled -or $user.id -ne $owner) { throw 'Expected an active root user.' }
$client = Get-LoginClient
if ($Stage -eq 'Stage') {
    if ($registryId -notin $resources.id) {
        if ((az acr check-name -n $registry --query nameAvailable -o tsv --only-show-errors) -ne 'true') { throw 'Registry name unavailable.' }
        az acr create --subscription $subscription -g $group -n $registry -l $location --sku Basic --admin-enabled false --role-assignment-mode rbac --tags @tagArgs -o none --only-show-errors
    }
    if ($pullId -notin $resources.id) {
        az identity create --subscription $subscription -g $group -n $pull -l $location --tags @tagArgs --only-show-errors -o none
    }
    $acr = az acr show --subscription $subscription -g $group -n $registry --only-show-errors -o json | ConvertFrom-Json
    $identity = az identity show --subscription $subscription -g $group -n $pull --only-show-errors -o json | ConvertFrom-Json
    Assert-Owned $acr $registryId
    Assert-Owned $identity $pullId
    if ($acr.loginServer -cne $server -or $acr.adminUserEnabled -or $acr.anonymousPullEnabled) { throw 'Unexpected registry access.' }
    $principal = $identity.principalId
    $grants = @(az role assignment list --subscription $subscription --all --assignee-object-id $principal -o json --only-show-errors | ConvertFrom-Json | ForEach-Object { $_ })
    if (!$grants.Count) {
        az role assignment create --subscription $subscription --assignee-object-id $principal --assignee-principal-type ServicePrincipal --scope $registryId --role AcrPull -o none --only-show-errors
    } elseif ($grants.Count -ne 1 -or $grants[0].scope -ne $registryId -or $grants[0].roleDefinitionName -ne 'AcrPull') {
        throw 'Unexpected identity grants.'
    }
    if (!$app -or $UpdateImages) {
        az acr login --subscription $subscription --name $registry --only-show-errors -o none
        $tags.edgeDigest = Publish-Image edge "$name-edge"
        $tags.gatewayDigest = Publish-Image gateway $name
        if (!$app) {
            if (Invoke-MecControl $appUrl -Optional) { throw 'App appeared during staging. Reinspect.' }
            $null = Invoke-MecControl $appUrl PUT @{
                location=$location;tags=$tags
                identity=@{type='UserAssigned';userAssignedIdentities=@{$pullId=@{}}}
                properties=@{
                    environmentId=$environmentId;workloadProfileName='Consumption'
                    configuration=@{ activeRevisionsMode='Single';registries=@(@{server=$server;identity=$pullId})
                        identitySettings=@(@{identity=$pullId;lifecycle='None'}) }
                    template=(New-MecTemplate $tags)
                }
            }
        } else {
            $null = Invoke-MecControl $appUrl PATCH @{tags=$tags;properties=@{template=(New-MecTemplate $tags)}}
        }
    }
    $app = Wait-MecApp
    if ($app.properties.configuration.ingress) { throw 'Expected closed ingress.' }
    $null = Invoke-MecControl $authUrl PUT @{properties=@{
        platform=@{enabled=$true};httpSettings=@{requireHttps=$true}
        globalValidation=@{unauthenticatedClientAction='Return401';excludedPaths=@()}
        identityProviders=@{azureActiveDirectory=@{enabled=$true;registration=@{clientId=$client;openIdIssuer=$issuer}
            validation=@{allowedAudiences=@($client);defaultAuthorizationPolicy=@{allowedPrincipals=@{identities=@($owner)}}}}}
        login=@{tokenStore=@{enabled=$false}}
    }}
    Assert-MecAuth (Invoke-MecControl $authUrl)
    Write-Host "Private staging verified for $name. Add foundry-api-key under Secrets in Azure Portal, then run -Stage Configure."
    return
}
if (!$app) { throw 'Run Stage first.' }
Assert-MecAuth (Invoke-MecControl $authUrl)
Assert-FoundrySecret $app
if ($Stage -eq 'Configure') {
    if ($app.properties.configuration.ingress) { throw 'Close ingress before configuring.' }
    if ($app.properties.template.containers.Count -eq 1) {
        $null = Invoke-MecControl $appUrl PATCH @{properties=@{template=(New-MecTemplate $app.tags -WithGateway)}}
    }
    $app = Wait-MecApp
    Assert-MecTemplate $app
    Write-Host "Private revision ready: $($app.properties.latestReadyRevisionName)"
    return
}
Assert-MecTemplate $app
if ($Stage -eq 'Probe') {
    if ($app.properties.configuration.ingress) { throw 'Probe only a staged revision.' }
    $app = Wait-MecApp
    $revision = $app.properties.latestReadyRevisionName
    if ($app.tags.probeAttempt -eq $revision) { throw 'Probe already attempted. Do not repeat paid requests.' }
    Set-ProbeTag 'probeAttempt' $revision
    $output = az containerapp exec -g $group -n $name --subscription $subscription --revision $revision --container $name --command /home/node/mec-probe 2>&1
    Assert-ProbeResult $output $revision
    Set-ProbeTag 'probeVerified' $revision
    Write-Host "Sol and Astra verified. Publish with -VerifiedRevision $revision"
    return
}
if ($Stage -eq 'Publish') {
    if (!$VerifiedRevision -or $app.tags.probeVerified -cne $VerifiedRevision -or
        $app.properties.latestReadyRevisionName -ne $VerifiedRevision -or $app.properties.latestRevisionName -ne $VerifiedRevision) {
        throw 'Pass the exact revision printed after successful probes of both models.'
    }
    try {
        if (!$app.properties.configuration.ingress) {
            az containerapp ingress enable --subscription $subscription -g $group -n $name --type external --transport auto --target-port 8080 --allow-insecure false --only-show-errors -o none
        }
        Test-Published
    } catch {
        Close-Mec
        throw
    }
    return
}
Test-Published
if ($Stage -eq 'EnableTab') {
    if ($settings.OpenClaw__PublicOrigin -and $settings.OpenClaw__PublicOrigin -cne $origin) { throw 'Another gateway is configured.' }
    if (!$settings.OpenClaw__PublicOrigin) {
        az webapp config appsettings set --subscription $subscription -g $group -n $api --settings "OpenClaw__PublicOrigin=$origin" --only-show-errors -o none
    }
}
