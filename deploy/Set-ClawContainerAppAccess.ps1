#requires -Version 7.2
<#
.SYNOPSIS
Stages and verifies owner-only browser access to the dedicated Central India Claw ACA.
.DESCRIPTION
Inspect is read-only. Stage requires a ready app with ingress disabled. It creates a
dedicated ID-token-only Entra client and configures EasyAuth, without opening ingress.
Publish independently rechecks the ready revision, portfolio owners, Graph client and
EasyAuth policy before opening HTTPS to the owner proxy. See claw-container-access.md.
#>
[CmdletBinding()]
param(
    [ValidateSet('Inspect', 'Stage', 'Publish', 'Verify', 'Close')]
    [string]$Mode = 'Inspect',
    [ValidatePattern('^[a-z0-9][a-z0-9-]*$')][string]$GatewayContainer,
    [ValidatePattern('^[a-zA-Z0-9./:_-]+@sha256:[0-9a-f]{64}$')][string]$ExpectedGatewayImage,
    [guid]$ClientId,
    [switch]$ParentGo
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = $DebugPreference = $VerbosePreference = 'SilentlyContinue'
$subscription = '5bfc6247-f6ee-4d64-8651-711aac18f8f0'
$group = 'market-edge-dr-rg-01'
$name = 'market-edge-claw-01'
$id = "/subscriptions/$subscription/resourceGroups/$group/providers/Microsoft.App/containerApps/$name"
$api = '2025-01-01'
$arm = 'https://management.azure.com'
$graph = 'https://graph.microsoft.com'
$appUrl = "${arm}${id}?api-version=$api"
$authUrl = "${arm}${id}/authConfigs/current?api-version=$api"
$tokens = @{}

function Get-Token([string]$Resource) {
    # Capture CLI output in process only. Neither REST nor SQL credentials are command arguments.
    $raw = & az account get-access-token --subscription $subscription --resource $Resource --query accessToken -o tsv --only-show-errors 2>$null
    if ($LASTEXITCODE -ne 0 -or !$raw) { throw "Cannot acquire operator access for $Resource." }
    return ConvertTo-SecureString -String $raw -AsPlainText -Force
}

function Invoke-Control([string]$Url, [string]$Method = 'GET', $Body, [switch]$AllowMissing) {
    $origin = ([uri]$Url).GetLeftPart([UriPartial]::Authority)
    if ($origin -notin $arm, $graph) { throw 'Unexpected control-plane origin.' }
    if (!$tokens[$origin]) { $tokens[$origin] = Get-Token "$origin/" }
    $options = @{ Uri=$Url; Method=$Method; Authentication='Bearer'; Token=$tokens[$origin]
        MaximumRedirection=0; SkipHttpErrorCheck=$true; StatusCodeVariable='status'; TimeoutSec=45 }
    if ($null -ne $Body) { $options.Body = ConvertTo-Json $Body -Depth 20 -Compress; $options.ContentType = 'application/json' }
    try { $response = Invoke-RestMethod @options } catch { throw "$Method to $origin failed (transport)." }
    if ($AllowMissing -and $status -eq 404) { return }
    if ($status -notin (200..299)) { throw "$Method to $origin failed (HTTP $status); no response body logged." }
    return $response
}

function Get-PortfolioOwner {
    $cn = [System.Data.SqlClient.SqlConnection]::new(
        'Server=tcp:market-edge-dr-sql-server-01.database.windows.net,1433;Database=MarketEdge;Encrypt=True;TrustServerCertificate=False;Connect Timeout=10;ApplicationIntent=ReadOnly')
    $token = Get-Token 'https://database.windows.net/'
    try {
        $cn.AccessToken = [Net.NetworkCredential]::new('', $token).Password
        $cn.Open()
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = "SELECT Market, TenantId, OwnerId FROM portfolio.Portfolios WHERE Archived=0 AND Strategy='long_swing' AND Id IN ('0cc8d4e0-b32f-4008-a30c-49e0920f3e62','e415ea48-a5ab-4759-a004-95be7bfe63c8') ORDER BY Market"
        $reader = $cmd.ExecuteReader()
        $rows = @(while ($reader.Read()) {
            [pscustomobject]@{ Market=$reader.GetString(0); Tenant=$reader.GetGuid(1).ToString(); Owner=$reader.GetGuid(2).ToString() }
        })
    } catch { throw 'Cannot verify the current portfolio pair using read-only Entra SQL access.' }
    finally { $cn.Dispose(); $token.Dispose() }
    if ($rows.Count -ne 2 -or $rows[0].Market -ne 'india' -or $rows[1].Market -ne 'us' -or
        $rows[0].Tenant -ne $rows[1].Tenant -or $rows[0].Owner -ne $rows[1].Owner -or
        $rows[0].Tenant -ne $tenant -or [guid]::Empty -eq $rows[0].Owner) {
        throw 'Expected exactly the current India/US portfolios with the same owner in the signed-in tenant.'
    }
    return $rows[0].Owner
}

function Assert-App($app, [switch]$Public) {
    $p = $app.properties
    if ($app.id -ne $id -or $app.location.Replace(' ','') -ne 'centralindia' -or $p.provisioningState -ne 'Succeeded' -or $p.runningStatus -ne 'Running' -or
        !$p.latestReadyRevisionName -or $p.latestReadyRevisionName -ne $p.latestRevisionName -or
        $p.configuration.activeRevisionsMode -ne 'Single' -or $p.configuration.dapr.enabled) {
        throw 'Expected the fixed, ready Central India app, single active revision and no Dapr listener.'
    }
    $i = $p.configuration.ingress
    if (!$Public -and $null -ne $i) { throw 'Ingress must be disabled (not merely internal) before staging or publishing.' }
    if ($Public -and ($i.external -ne $true -or $i.allowInsecure -ne $false -or $i.targetPort -ne 8080 -or
        $i.transport -notin 'http','auto' -or $i.fqdn -ne $fqdn -or $i.additionalPortMappings -or
        $i.customDomains -or $i.exposedPort -or @($i.traffic | Where-Object { $_.label -or ($_.revisionName -and $_.revisionName -ne $p.latestReadyRevisionName) }).Count)) {
        throw 'Ingress does not match the single HTTPS owner-proxy route.'
    }
    $containers = @($p.template.containers | Where-Object name -eq $GatewayContainer)
    if ($containers.Count -ne 1 -or $containers[0].image -cne $ExpectedGatewayImage -or $containers[0].command -or $containers[0].args) {
        throw 'Gateway container must use the parent-approved digest and the audited image entrypoint.'
    }
    foreach ($pair in @{ MARKETEDGE_ACA_OWNER_OID=$owner; MARKETEDGE_ACA_TENANT_ID=$tenant }.GetEnumerator()) {
        $v = @($containers[0].env | Where-Object name -ceq $pair.Key)
        if ($v.Count -ne 1 -or $v[0].value -ne $pair.Value -or $v[0].secretRef) { throw "Incorrect gateway $($pair.Key)." }
    }
    $revs = Invoke-Control "${arm}${id}/revisions?api-version=$api"
    $active = @($revs.value | Where-Object { $_.properties.active })
    $rev = $p.latestReadyRevisionName
    if ($revs.nextLink -or $active.Count -ne 1 -or $active[0].name -ne $rev -or
        $active[0].id -ne "$id/revisions/$rev" -or $active[0].properties.healthState -ne 'Healthy' -or
        $active[0].properties.runningState -notin 'Running','RunningAtMaxScale' -or $active[0].properties.replicas -ne 1 -or
        $p.template.scale.minReplicas -ne 1 -or $p.template.scale.maxReplicas -ne 1 -or
        @($revs.value | Where-Object { !$_.properties.active -and $_.properties.replicas -ne 0 }).Count) {
        throw 'Cannot attest one healthy, running gateway revision with no overlapping writer.'
    }
    $replicas = Invoke-Control "${arm}${id}/revisions/$rev/replicas?api-version=$api"
    $gateway = @($replicas.value[0].properties.containers | Where-Object name -ceq $GatewayContainer)
    if ($replicas.nextLink -or @($replicas.value).Count -ne 1 -or $gateway.Count -ne 1 -or
        $gateway[0].started -ne $true -or $gateway[0].ready -ne $true) {
        throw 'The gateway replica is not ready for browser pairing.'
    }
}

function Assert-SignInConsent($grants, $spId, $graphId, $ownerId) {
    if (!$spId -or !$graphId -or !$ownerId -or $grants.'@odata.nextLink') { throw 'Incomplete sign-in grant inventory.' }
    foreach ($g in $grants.value) {
        $scopes = @($g.scope.Trim() -split '\s+')
        if ($g.clientId -ne $spId -or $g.resourceId -ne $graphId -or $g.principalId -ne $ownerId -or
            $g.consentType -cne 'Principal' -or 'openid' -cnotin $scopes -or
            @($scopes | Where-Object { $_ -cnotin 'openid','profile','email' }).Count) {
            throw 'Unexpected delegated grant: only owner-specific OpenID sign-in consent is allowed.'
        }
    }
}

function Get-DedicatedClient([guid]$Existing, [switch]$Create) {
    $display = "$name-owner-login"
    $marker = "Dedicated ID-token-only browser login for $id"
    $base = "$graph/v1.0"
    $list = Invoke-Control "$base/applications?`$filter=displayName eq '$display'&`$select=id,appId"
    if ($list.'@odata.nextLink' -or @($list.value).Count -gt 1) { throw 'Ambiguous dedicated client; refusing to adopt an app.' }
    if ($list.value.Count -eq 0) {
        if (!$Create -or $Existing -ne [guid]::Empty) { throw 'Expected dedicated Entra application not found.' }
        $created = Invoke-Control "$base/applications" POST @{
            displayName=$display; description=$marker; signInAudience='AzureADMyOrg'; requiredResourceAccess=@()
            isFallbackPublicClient=$false; web=@{redirectUris=@($callback); implicitGrantSettings=@{
                enableIdTokenIssuance=$true; enableAccessTokenIssuance=$false }}
        }
        $Existing = [guid]$created.appId
        Write-Host "Created dedicated client ID: $Existing (not a credential; retain for resume)."
        $objectId = [guid]$created.id
    } else {
        if ($Existing -eq [guid]::Empty -or $Existing -ne $list.value[0].appId) {
            throw 'An application with that name exists. Resume only with its previously recorded dedicated -ClientId.'
        }
        $objectId = [guid]$list.value[0].id
    }
    $app = Invoke-Control "$base/applications/$objectId"
    if ($app.appId -ne $Existing.ToString() -or $app.description -cne $marker -or $app.signInAudience -ne 'AzureADMyOrg' -or
        $app.requiredResourceAccess -or $app.keyCredentials -or $app.passwordCredentials -or $app.appRoles -or
        $app.api.oauth2PermissionScopes -or $app.isFallbackPublicClient -or $app.publicClient.redirectUris -or $app.spa.redirectUris -or
        @($app.web.redirectUris).Count -ne 1 -or $app.web.redirectUris[0] -cne $callback -or
        $app.web.implicitGrantSettings.enableIdTokenIssuance -ne $true -or $app.web.implicitGrantSettings.enableAccessTokenIssuance -ne $false) {
        throw 'Dedicated registration has unexpected settings, credentials, permissions or redirect URIs.'
    }
    $federated = Invoke-Control "$base/applications/$objectId/federatedIdentityCredentials"
    if ($federated.value -or $federated.'@odata.nextLink') { throw 'Client must not have federated credentials.' }
    $spUrl = "$base/servicePrincipals(appId='$Existing')"
    $sp = Invoke-Control $spUrl -AllowMissing
    if (!$sp -and $Create) { $sp = Invoke-Control "$base/servicePrincipals" POST @{ appId=$Existing.ToString() } }
    if (!$sp -or $sp.appId -ne $Existing.ToString() -or $sp.servicePrincipalType -ne 'Application' -or
        $sp.appOwnerOrganizationId -ne $tenant -or $sp.accountEnabled -ne $true -or $sp.passwordCredentials -or $sp.keyCredentials) {
        throw 'Dedicated enterprise application is missing or unexpected.'
    }
    $roles = Invoke-Control "$base/servicePrincipals/$($sp.id)/appRoleAssignments"
    if ($roles.value -or $roles.'@odata.nextLink') { throw 'The sign-in client must not have downstream application roles.' }
    $grants = Invoke-Control "$base/oauth2PermissionGrants?`$filter=clientId eq '$($sp.id)'"
    $graphResource = Invoke-Control "$base/servicePrincipals(appId='00000003-0000-0000-c000-000000000000')?`$select=id"
    Assert-SignInConsent $grants $sp.id $graphResource.id $owner
    return $Existing.ToString()
}

function New-AuthProperties {
    return @{
        platform=@{ enabled=$true }; httpSettings=@{ requireHttps=$true }
        globalValidation=@{ unauthenticatedClientAction='Return401'; excludedPaths=@() }
        identityProviders=@{ azureActiveDirectory=@{ enabled=$true
            registration=@{ clientId=$client; openIdIssuer=$issuer }
            validation=@{ allowedAudiences=@($client); defaultAuthorizationPolicy=@{ allowedPrincipals=@{ identities=@($owner) } } }
        }}
        login=@{ tokenStore=@{ enabled=$false } }
    }
}

function Assert-Auth($cfg) {
    $p = $cfg.properties
    $aad = $p.identityProviders.azureActiveDirectory
    $allowed = $aad.validation.defaultAuthorizationPolicy.allowedPrincipals
    if ($p.platform.enabled -ne $true -or $p.httpSettings.requireHttps -ne $true -or
        $p.globalValidation.unauthenticatedClientAction -ne 'Return401' -or $p.globalValidation.excludedPaths -or
        $aad.enabled -ne $true -or $aad.registration.clientId -ne $client -or $aad.registration.openIdIssuer -cne $issuer -or
        $aad.registration.clientSecretSettingName -or $aad.registration.clientSecretCertificateThumbprint -or
        @($allowed.identities).Count -ne 1 -or $allowed.identities[0] -ne $owner -or $allowed.groups -or
        @($aad.validation.allowedAudiences).Count -ne 1 -or $aad.validation.allowedAudiences[0] -ne $client -or
        $p.login.tokenStore.enabled -or $p.login.allowedExternalRedirectUrls) {
        throw 'EasyAuth read-back did not prove exact tenant, client, owner OID, TLS and authentication on every route.'
    }
    foreach ($provider in $p.identityProviders.PSObject.Properties) {
        if ($provider.Name -ne 'azureActiveDirectory' -and ($provider.Value.enabled -or
            ($provider.Name -eq 'customOpenIdConnectProviders' -and @($provider.Value.PSObject.Properties | Where-Object { $_.Value.enabled }).Count))) {
            throw 'Unexpected alternate identity provider.'
        }
    }
}

function Set-Ingress([switch]$Close) {
    [string[]]$argsList = if ($Close) { 'disable' } else { 'enable','--type','external','--target-port','8080','--transport','http','--allow-insecure','false' }
    & az containerapp ingress @argsList -g $group -n $name --subscription $subscription --only-show-errors -o none 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'ACA ingress operation failed.' }
}

function Close-Ingress {
    Set-Ingress -Close
    if ((Invoke-Control $appUrl).properties.configuration.ingress) { throw 'Ingress closure not confirmed; disable it in the ACA portal immediately.' }
    Write-Host 'Confirmed: app ingress disabled.'
}

function Test-Anonymous {
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $http = [Net.Http.HttpClient]::new($handler)
    $http.Timeout = [timespan]::FromSeconds(15)
    try {
        foreach ($path in '/', '/pair', '/api/pair', '/ws/chat', '/.auth/login/aad') {
            $method = if ($path -in '/pair','/api/pair') { [Net.Http.HttpMethod]::Post } else { [Net.Http.HttpMethod]::Get }
            $req = [Net.Http.HttpRequestMessage]::new($method, "https://$fqdn$path")
            $res = $null
            try {
                if ($path -eq '/ws/chat') {
                    $req.Headers.Connection.Add('Upgrade')
                    $req.Headers.Upgrade.ParseAdd('websocket')
                    $req.Headers.Add('Sec-WebSocket-Version','13')
                    $req.Headers.Add('Sec-WebSocket-Key',[Convert]::ToBase64String([guid]::NewGuid().ToByteArray()))
                }
                $res = $http.Send($req, [Net.Http.HttpCompletionOption]::ResponseHeadersRead)
                $status = [int]$res.StatusCode
                if ($path -eq '/.auth/login/aad') {
                    $loc = $res.Headers.Location
                    if ($status -notin 302,303,307 -or !$loc.IsAbsoluteUri -or $loc.Scheme -ne 'https' -or
                        $loc.Host -ne 'login.microsoftonline.com' -or $loc.AbsolutePath -ne "/$tenant/oauth2/v2.0/authorize") {
                        throw 'No tenant-specific Entra browser redirect.'
                    }
                    $params = [Web.HttpUtility]::ParseQueryString($loc.Query)
                    if ($params['client_id'] -ne $client -or $params['redirect_uri'] -cne $callback) { throw 'Unexpected login client or callback.' }
                } elseif ($status -ne 401) { throw "Anonymous $path returned $status, not 401." }
                Write-Host "$($method.Method) $path -> HTTP $status"
            } finally { if ($res) { $res.Dispose() }; $req.Dispose() }
        }
    } finally { $http.Dispose() }
}

if ($Mode -in 'Stage','Publish','Close' -and !$ParentGo) { throw 'Mutating modes require explicit parent readiness GO (-ParentGo).' }
$account = (& az account show --only-show-errors --query '{id:id,tenantId:tenantId,cloud:environmentName}' -o json 2>$null) | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $account.id -ne $subscription -or $account.cloud -ne 'AzureCloud') { throw 'Incorrect active Azure subscription/cloud.' }
$tenant = ([guid]$account.tenantId).ToString()
$app = Invoke-Control $appUrl -AllowMissing
if (!$app) {
    if ($Mode -eq 'Inspect') { Write-Host "$name not provisioned. No changes."; return }
    throw 'Target does not exist. No changes.'
}
if ($app.id -ne $id -or $app.location.Replace(' ','') -ne 'centralindia') { throw 'Target identity/region mismatch.' }
if ($Mode -eq 'Inspect') {
    [pscustomobject]@{ App=$name; Region=$app.location; State=$app.properties.provisioningState
        Revision=$app.properties.latestReadyRevisionName; IngressConfigured=[bool]$app.properties.configuration.ingress }
    return
}
if ($Mode -eq 'Close') { Close-Ingress; return }
if (!$GatewayContainer -or !$ExpectedGatewayImage) { throw 'Supply the approved gateway container name and immutable image.' }

$owner = Get-PortfolioOwner
$u = Invoke-Control "$graph/v1.0/users/${owner}?`$select=id,accountEnabled"
if ($u.id -ne $owner -or $u.accountEnabled -ne $true) { throw 'Database owner must be an enabled Entra user, not an app or group.' }
$envId = $app.properties.environmentId ?? $app.properties.managedEnvironmentId
$envPrefix = "/subscriptions/$subscription/resourceGroups/$group/providers/Microsoft.App/managedEnvironments/"
if (!$envId -or !$envId.StartsWith($envPrefix, [StringComparison]::OrdinalIgnoreCase) -or $envId.Substring($envPrefix.Length) -notmatch '^[a-z0-9-]+$') {
    throw 'Unexpected managed environment resource.'
}
$environment = Invoke-Control "${arm}${envId}?api-version=$api"
$domain = $environment.properties.defaultDomain
if ($environment.location.Replace(' ','') -ne 'centralindia' -or $domain -notmatch '^[a-z0-9-]+\.centralindia\.azurecontainerapps\.io$') { throw 'Unexpected ACA default domain or environment region.' }
$fqdn = "$name.$domain"
$callback = "https://$fqdn/.auth/login/aad/callback"
$issuer = "https://login.microsoftonline.com/$tenant/v2.0"
Assert-App $app -Public:($Mode -eq 'Verify')
$cfg = Invoke-Control $authUrl -AllowMissing
$configuredClient = $cfg.properties.identityProviders.azureActiveDirectory.registration.clientId
if ($configuredClient -and $ClientId -and $ClientId -ne $configuredClient) { throw 'Refusing to replace a different configured client.' }
$existing = if ($ClientId) { $ClientId } elseif ($configuredClient) { [guid]$configuredClient } else { [guid]::Empty }
$client = Get-DedicatedClient $existing -Create:($Mode -eq 'Stage')
if ($Mode -eq 'Stage') {
    Assert-App (Invoke-Control $appUrl)
    $null = Invoke-Control $authUrl PUT @{ properties=(New-AuthProperties) }
    Assert-Auth (Invoke-Control $authUrl)
    Assert-App (Invoke-Control $appUrl)
    Write-Host "Staged: ingress disabled, exact-owner EasyAuth read back. Dedicated client: $client"
    return
}
Assert-Auth (Invoke-Control $authUrl)
if ($Mode -eq 'Publish') {
    Assert-App (Invoke-Control $appUrl)
    try {
        Set-Ingress
        Assert-Auth (Invoke-Control $authUrl)
        Test-Anonymous
        try { Assert-App (Invoke-Control $appUrl) -Public } catch {
            # Enabling ingress can replace the replica. Only allow a single drain window,
            # after checking the public auth boundary; never waive final 1/1 readiness.
            if ($_.Exception.Message -notmatch 'Cannot attest one healthy|replica is not ready') { throw }
            Start-Sleep -Seconds 90
            Assert-App (Invoke-Control $appUrl) -Public
        }
    } catch { $failure = $_; Close-Ingress; throw $failure }
} else { Test-Anonymous }
Write-Host "Anonymous denial verified. Owner login: https://$fqdn/.auth/login/aad?post_login_redirect_uri=/"
