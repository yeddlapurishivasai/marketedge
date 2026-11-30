# Probe identities, resource names and execution evidence are separate from dispatch.
$probeEnvironmentId = "$group/Microsoft.App/managedEnvironments/market-edge-paper-env-01"
$secretProbeDigest = 'sha256:d996a67bfcdc4ff29356b58835a878489287d0e65a2f56ae7ed83bb8d0551660'
$federatedProbeDigest = 'sha256:ab613147c3ca460b4f1ec8a8fcbc88ab664cf86ff75d46267b70141633c542a0'
$appPrincipals = @{planner='a0ea0c0f-4aa3-4644-8876-a09bd2fd8be2';executor='432a1a10-971b-45eb-80a4-f7988894bc85'}

function Get-ProbeIdentityId($market,$lane) {
    return "$group/Microsoft.ManagedIdentity/userAssignedIdentities/me-paper-$market-$lane-assert"
}
function Get-ProbeTrust($market,$lane,$mi) {
    $props = $mi.properties
    Assert-Paper ($lane -cin $lanes -and $market -cin $portfolioIds.Keys -and $mi.id -eq (Get-ProbeIdentityId $market $lane) -and
        $props.tenantId -eq $tenant -and $props.clientId -as [guid] -and $props.principalId -as [guid] -and
        $props.clientId -ne $props.principalId -and
        !@($props.clientId,$props.principalId | Where-Object { $_ -in (@($clientIds.Values) + @($appPrincipals.Values) + @([guid]::Empty.ToString())) }).Count) 'Require the exact dedicated assertion UAMI; no fallback or shared principal.'
    return @{name="me-paper-$market-$lane-status"; issuer="https://login.microsoftonline.com/$tenant/v2.0"
        subject=$props.principalId; audiences=@('api://AzureADTokenExchange')}
}
function Assert-ProbeTrust($rows,$trust) {
    Assert-Paper ($rows.Count -eq 1 -and $rows[0].name -ceq $trust.name -and $rows[0].issuer -ceq $trust.issuer -and
        $rows[0].subject -ceq $trust.subject -and $rows[0].audiences.Count -eq 1 -and
        $rows[0].audiences[0] -ceq $trust.audiences[0] -and !$rows[0].claimsMatchingExpression) 'Missing, conflicting or additional federation; require exact subject, tenant and exchange audience.'
}
function New-PaperIdentityProbe($market,$lane,$mi,[string]$secretUrl) {
    Assert-Paper ($market -cin $portfolioIds.Keys -and $lane -cin $lanes) 'Invalid identity probe market or lane.'
    $cfg = @{market=$market;portfolioId=$portfolioIds[$market];imageDigest=$secretProbeDigest}
    $prefix = if ($lane -ceq 'planner') { 'MARKETEDGE_PAPER_PLAN' } else { 'MARKETEDGE_PAPER_EXEC' }
    if ($secretUrl) {
        Assert-Paper (!$mi -and $secretUrl -cmatch "^https://[a-z][a-z0-9-]{1,22}[a-z0-9]\.vault\.azure\.net/secrets/paper-$market-$lane/[0-9a-f]{32}\z") 'Require a versioned secret reference for this lane only, not a value or federation.'
        $cfg["${lane}SecretUrl"]=$secretUrl
    } else {
        $null = Get-ProbeTrust $market $lane $mi
        $cfg.imageDigest = $federatedProbeDigest
    }
    $spec = New-PaperSpec $cfg $lane binding
    $spec.id = $spec.id.Replace('-check','-idcheck')
    $spec.body.tags.managedBy = 'ClawPaperIdentityProbe'
    $p = $spec.body.properties; $p.environmentId = $probeEnvironmentId
    $c = $p.template.containers[0]
    $c.env = @($c.env | Where-Object { $_.name -notlike 'MARKETEDGE_FOUNDRY_*' -and $_.name -cne 'MARKETEDGE_PAPER_CLOUD_PREFLIGHT' })
    $p.configuration.secrets = @($p.configuration.secrets | Where-Object name -CEQ $lane)
    if (!$secretUrl) {
        $p.configuration.secrets = @()
        $c.env = @($c.env | Where-Object { $_.name -notin "${prefix}_AUTH","${prefix}_CLIENT_SECRET" })
        $c.env += @(@{name="${prefix}_AUTH";value='aca-federated'},
            @{name='MARKETEDGE_PAPER_FEDERATED_MI_CLIENT_ID';value=$mi.properties.clientId},
            @{name='MARKETEDGE_PAPER_FEDERATED_MI_PRINCIPAL_ID';value=$mi.properties.principalId})
        $spec.body.identity.userAssignedIdentities[$mi.id]=@{}
        $p.configuration.identitySettings += @{identity=$mi.id;lifecycle='Main'}
    }
    return $spec
}

function Assert-ProbePortfolioRows($rows,$market,$lane) {
    Assert-Paper ($rows.Count -eq 1 -and $rows[0].PortfolioId -eq $portfolioIds[$market] -and
        $rows[0].TenantId -eq $tenant -and $rows[0].OwnerId -eq '6d3713e2-24d1-4bca-bc0b-2b1b544383a9' -and
        $rows[0].Market -ceq $market -and $rows[0].Strategy -ceq 'long_swing' -and !$rows[0].Archived -and
        $rows[0].CanPlan -eq ($lane -ceq 'planner') -and $rows[0].CanExecute -eq ($lane -ceq 'executor') -and
        !$rows[0].CanReadPositions -and !$rows[0].CanOpenPositions -and !$rows[0].CanClosePositions -and !$rows[0].CanUpdatePositions) 'Refusing to bind: the application must have exactly the selected market grant and no other portfolio privileges.'
}
function Get-ProbePortfolioRows($lane) {
    $sqlToken = az account get-access-token --subscription $subscription --resource https://database.windows.net/ --query accessToken -o tsv --only-show-errors
    Assert-Paper ($LASTEXITCODE -eq 0 -and $sqlToken) 'No existing read-only scope review available. Do not grant the operator database access.'
    $conn=[System.Data.SqlClient.SqlConnection]::new('Server=tcp:market-edge-dr-sql-server-01.database.windows.net,1433;Database=MarketEdge;Encrypt=True;TrustServerCertificate=False;Connect Timeout=10;ApplicationIntent=ReadOnly')
    try {
        $conn.AccessToken=$sqlToken; Remove-Variable sqlToken
        $conn.Open(); $cmd=$conn.CreateCommand()
        $cmd.CommandText=@'
SELECT g.PortfolioId,p.TenantId,p.OwnerId,p.Market,p.Strategy,p.Archived,
 g.CanPlan,g.CanExecute,g.CanReadPositions,g.CanOpenPositions,g.CanClosePositions,g.CanUpdatePositions
FROM portfolio.Grants g JOIN portfolio.Portfolios p ON p.Id=g.PortfolioId WHERE g.PrincipalId=@principal
'@
        $cmd.Parameters.Add('@principal',[System.Data.SqlDbType]::UniqueIdentifier).Value=[guid]$appPrincipals[$lane]
        $reader=$cmd.ExecuteReader()
        $rows=@(while ($reader.Read()) {
            $row=@{}; for($i=0;$i -lt $reader.FieldCount;$i++) { $row[$reader.GetName($i)]=$reader.GetValue($i) }; $row
        })
        return ,$rows
    } finally { $conn.Dispose() }
}

function Read-ProbeCliJson([string[]]$command) {
    $result = & az @command --only-show-errors -o json
    Assert-Paper ($LASTEXITCODE -eq 0 -and $result) 'Unable to verify authoritative identity metadata; do not expand operator permissions.'
    return ,($result | ConvertFrom-Json -AsHashtable -NoEnumerate)
}
function Get-ProbeRoles($principal) {
    $root = "https://graph.microsoft.com/v1.0/servicePrincipals/$principal"
    $membership = Read-ProbeCliJson @('rest','-m','GET','--url',"$root/transitiveMemberOf?`$select=id")
    Assert-Paper ($membership.value -is [array] -and !$membership.'@odata.nextLink' -and !$membership.value.Count) 'Group or directory-role membership is not isolated.'
    $page = Read-ProbeCliJson @('rest','-m','GET','--url',"$root/appRoleAssignments")
    Assert-Paper ($page.value -is [array] -and !$page.'@odata.nextLink') 'Incomplete app role inventory.'
    return ,$page.value
}
function Get-ProbeRbac($principal) {
    $roles = Read-ProbeCliJson @('role','assignment','list','--subscription',$subscription,'--all','--include-inherited','--assignee-object-id',$principal,'--fill-principal-name','false')
    Assert-Paper ($roles -is [array]) 'Incomplete Azure role inventory.'
    return ,$roles
}
function Confirm-ProbeRoles($lane,$mi,$pull,$secretUrl) {
    $principal=$appPrincipals[$lane]
    $role=@{planner='877ee5d9-0953-4f88-bfa5-8b697d887804';executor='17ef566f-c764-48ef-8ba9-b96906d9ddc7'}[$lane]
    $sp=Read-ProbeCliJson @('ad','sp','show','--id',$clientIds[$lane],'--query','{id:id,appId:appId,enabled:accountEnabled}')
    Assert-Paper ($sp.enabled -eq $true -and $sp.id -eq $principal -and $sp.appId -eq $clientIds[$lane]) 'Incorrect or disabled application principal.'
    $roles=Get-ProbeRoles $principal
    Assert-Paper ($roles.Count -eq 1 -and $roles[0].resourceId -eq 'ee1f81d3-316d-4174-bf79-5bccd61e3c21' -and
        $roles[0].appRoleId -eq $role -and !(Get-ProbeRbac $principal).Count) 'Existing app has missing or unrelated privileges.'
    $pullId=$pull.properties.principalId
    Assert-Paper ($pull.properties.tenantId -eq $tenant -and $pullId -as [guid] -and
        $pullId -notin $appPrincipals.Values -and $pull.properties.clientId -notin $clientIds.Values -and !(Get-ProbeRoles $pullId).Count) 'Invalid pull/secret resolution identity.'
    $pullRoles=Get-ProbeRbac $pullId
    $acrId="$group/Microsoft.ContainerRegistry/registries/$acr"
    $assignments=@($pullRoles | Where-Object { $_.scope -eq $acrId -and $_.roleDefinitionId -like '*/7f951dda-4ed3-4680-a7ca-43fe172d538d' })
    Assert-Paper ($assignments.Count -eq 1) 'Expected exact registry-scoped AcrPull.'
    if ($secretUrl) {
        $uri=[uri]$secretUrl; $vault=$uri.DnsSafeHost.Split('.')[0]; $name=$uri.Segments[2].TrimEnd('/')
        $vaultId="$group/Microsoft.KeyVault/vaults/$vault"
        $vaultMeta=Invoke-PaperArm $vaultId '2023-07-01'
        Assert-Paper ($vaultMeta.id -eq $vaultId -and $vaultMeta.properties.tenantId -eq $tenant -and
            $vaultMeta.properties.enableRbacAuthorization -eq $true -and $vaultMeta.properties.vaultUri -eq "https://$vault.vault.azure.net/") 'Require a project RBAC vault; no discovery or reading other services.'
        $kv=@($pullRoles | Where-Object { $_.scope -eq "$vaultId/secrets/$name" -and $_.roleDefinitionId -like '*/4633458b-17de-408a-b874-0445c86b69e6' })
        Assert-Paper ($pullRoles.Count -eq 2 -and $kv.Count -eq 1) 'Require secret-read limited to this one named secret, plus AcrPull.'
        $versions=Read-ProbeCliJson @('keyvault','secret','list-versions','--subscription',$subscription,'--vault-name',$vault,'--name',$name,'--query','[].{id:id,a:attributes}')
        $one=@($versions | Where-Object id -CEQ $secretUrl)
        $now=[DateTimeOffset]::UtcNow
        Assert-Paper ($one.Count -eq 1 -and $one[0].a.enabled -eq $true -and
            (!$one[0].a.notBefore -or [DateTimeOffset]$one[0].a.notBefore -le $now) -and
            (!$one[0].a.expires -or [DateTimeOffset]$one[0].a.expires -gt $now)) 'Version not visible/current. Do not fetch a secret value.'
    } else {
        Assert-Paper ($pullRoles.Count -eq 1 -and $mi.properties.principalId -ne $pullId -and
            $mi.properties.clientId -ne $pull.properties.clientId -and !(Get-ProbeRoles $mi.properties.principalId).Count -and
            !(Get-ProbeRbac $mi.properties.principalId).Count) 'Assertion UAMI must have no API or Azure role; pull UAMI may only pull.'
    }
}
