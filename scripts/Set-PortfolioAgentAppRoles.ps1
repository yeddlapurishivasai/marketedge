[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][Guid]$ApiClientId,
    [Parameter(Mandatory)][Guid]$TenantId,
    [Guid]$PlanningPrincipalId,
    [Guid]$ExecutionPrincipalId,
    [Guid]$TelegramTransportPrincipalId
)

$ErrorActionPreference = 'Stop'
$provided = @($PlanningPrincipalId, $ExecutionPrincipalId, $TelegramTransportPrincipalId) |
    Where-Object { $_ -and $_ -ne [Guid]::Empty }
if (@($provided | Sort-Object -Unique).Count -ne @($provided).Count) {
    throw 'Planning, execution, and Telegram transport require separate service principals.'
}

$context = Get-MgContext
if (-not $context -or $context.TenantId -ne $TenantId.ToString()) {
    throw 'Connect Microsoft Graph to the target tenant with application and app-role assignment permissions first.'
}

$api = @(Get-MgApplication -Filter "appId eq '$ApiClientId'" -Property Id,AppRoles)
$resource = @(Get-MgServicePrincipal -Filter "appId eq '$ApiClientId'" -Property Id)
if ($api.Count -ne 1 -or $resource.Count -ne 1) {
    throw 'Expected one existing MarketEdge API registration and enterprise application.'
}

$principals = [ordered]@{
    'Portfolio.Plan' = $PlanningPrincipalId
    'Portfolio.Execute' = $ExecutionPrincipalId
}
if ($TelegramTransportPrincipalId -and $TelegramTransportPrincipalId -ne [Guid]::Empty) {
    $principals['Portfolio.Telegram.Transport'] = $TelegramTransportPrincipalId
}
$roles = @($api[0].AppRoles | ForEach-Object {
    @{
        allowedMemberTypes = @($_.AllowedMemberTypes)
        description = $_.Description
        displayName = $_.DisplayName
        id = $_.Id
        isEnabled = $_.IsEnabled
        value = $_.Value
    }
})
$changed = $false
foreach ($key in $principals.Keys) {
    $role = @($roles | Where-Object { $_.value -eq $key })
    if ($role.Count -eq 0) {
        $roles += @{
            allowedMemberTypes = @('Application')
            description = "Scoped MarketEdge paper portfolio access: $key"
            displayName = $key
            id = [Guid]::NewGuid()
            isEnabled = $true
            value = $key
        }
        $changed = $true
    }
    elseif ($role.Count -ne 1 -or -not $role[0].isEnabled -or
            $role[0].allowedMemberTypes.Count -ne 1 -or $role[0].allowedMemberTypes[0] -ne 'Application') {
        throw "The existing $key role is incompatible; repair it before granting access."
    }
}

if ($changed -and $PSCmdlet.ShouldProcess($ApiClientId, 'Add scoped paper portfolio app roles')) {
    Update-MgApplication -ApplicationId $api[0].Id -BodyParameter @{ appRoles = $roles }
}
foreach ($key in $principals.Keys) {
    $id = $principals[$key]
    if (!$id -or $id -eq [Guid]::Empty) { continue }
    $role = $roles | Where-Object { $_.value -eq $key }
    $grant = Get-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $id -All |
        Where-Object { $_.ResourceId -eq $resource[0].Id -and $_.AppRoleId -eq $role.id }
    if (-not $grant -and $PSCmdlet.ShouldProcess($id, "Assign $key")) {
        New-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $id -BodyParameter @{
            PrincipalId = $id
            ResourceId = $resource[0].Id
            AppRoleId = $role.id
        } | Out-Null
    }
}
