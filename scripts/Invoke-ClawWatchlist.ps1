#requires -Version 7.4
[CmdletBinding(DefaultParameterSetName='Normal')]
param(
    [Parameter(Mandatory)][ValidateSet('india','us')][string]$Market,
    [switch]$Prepare,
    [Parameter(Mandatory, ParameterSetName='ManualPreview')][switch]$Force,
    [Parameter(ParameterSetName='Normal')]
    [ValidatePattern('^\d{4}-\d{2}-\d{2}$')][string]$ScheduledSession
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$VerbosePreference = $DebugPreference = 'SilentlyContinue'
$Market = $Market.ToLowerInvariant()
$binding = (& (Join-Path $PSScriptRoot 'Set-LocalClawSwingBinding.ps1') -PassThru)[$Market]
$id = @{india='0cc8d4e0-b32f-4008-a30c-49e0920f3e62'; us='e415ea48-a5ab-4759-a004-95be7bfe63c8'}[$Market]
$base = 'https://market-edge-dr-api-01.azurewebsites.net'
$cred = Import-Clixml -LiteralPath (Join-Path $env:LOCALAPPDATA 'MarketEdge\Claw\production-planner.credential.xml')
if ($cred -isnot [pscredential] -or $cred.UserName -ne $binding.planner) { throw 'Expected the bound production planner identity.' }
try {
    if (!$Prepare -and !$Force) {
        $auth = Invoke-RestMethod -Method Post -MaximumRedirection 0 -TimeoutSec 25 `
            -Uri "https://login.microsoftonline.com/$($binding.tenant)/oauth2/v2.0/token" -Body @{
                grant_type='client_credentials'; scope="api://$($binding.api)/.default"
                client_id=$binding.planner; client_secret=$cred.GetNetworkCredential().Password
            }
        $uri = "$base/api/portfolios/$id/agent/screen"
        if ($ScheduledSession) { $uri += "?scheduledSession=$ScheduledSession" }
        $ctx = Invoke-RestMethod -Method Get -Uri $uri -MaximumRedirection 0 -TimeoutSec 60 `
            -Headers @{Authorization="Bearer $($auth.access_token)"; 'Cache-Control'='no-cache'}
        if ($ctx.portfolioId -ne $id -or $ctx.market -cne $Market -or $ctx.prerequisitesReady -ne $true `
            -or !$ctx.targetSession -or (!$ctx.acceptedPlan -and $null -eq $ctx.eligibleCount)) { throw 'Invalid screening context.' }
        return [pscustomobject]@{market=$Market;portfolioId=$id;targetSession=$ctx.targetSession
            acceptedPlan=$ctx.acceptedPlan;candidateCount=$ctx.eligibleCount}
    }

    # Do not start a generative chat to run a budgeted job: gateway input/output would be additional spend.
    $exe = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\MarketEdge.Claw\target\release\marketedge-swing-shadow.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Build the local release planner with cargo build --locked --release first.' }
    $psi = [Diagnostics.ProcessStartInfo]::new($exe)
    $psi.UseShellExecute = $false
    $psi.ArgumentList.Add('paper-plan-budgeted')
    if ($Force) { $psi.ArgumentList.Add('--force') }
    elseif ($ScheduledSession) { $psi.ArgumentList.Add($ScheduledSession) }
    $psi.Environment.Clear()
    foreach ($key in 'SYSTEMROOT','WINDIR','TEMP','TMP','USERPROFILE','LOCALAPPDATA',
        'MARKETEDGE_FOUNDRY_ENDPOINT','MARKETEDGE_FOUNDRY_API_KEY') {
        $v = [Environment]::GetEnvironmentVariable($key)
        if ($v) { $psi.Environment[$key] = $v }
    }
    $psi.Environment['MARKETEDGE_FOUNDRY_MODEL'] = 'gpt-6-sol'
    $psi.Environment['MARKETEDGE_PAPER_API_BASE'] = $base
    $psi.Environment['MARKETEDGE_PAPER_PORTFOLIO_ID'] = $id
    $psi.Environment['MARKETEDGE_PAPER_MARKET'] = $Market
    $psi.Environment['MARKETEDGE_PAPER_API_APP_ID'] = $binding.api
    $psi.Environment['MARKETEDGE_PAPER_TENANT_ID'] = $binding.tenant
    $psi.Environment['MARKETEDGE_PAPER_PLAN_AUTH'] = 'client-secret'
    $psi.Environment['MARKETEDGE_PAPER_PLAN_CLIENT_ID'] = $binding.planner
    $psi.Environment['MARKETEDGE_PAPER_PLAN_CLIENT_SECRET'] = $cred.GetNetworkCredential().Password
    $psi.RedirectStandardOutput = $true
    $p = [Diagnostics.Process]::Start($psi)
    try {
        $receipt = $p.StandardOutput.ReadToEnd()
        $p.WaitForExit()
        if ($p.ExitCode -ne 0) { throw 'Budgeted Claw planning stopped. No retry was attempted.' }
        $result = $receipt | ConvertFrom-Json
        if ($Force -and ($result.status -cne 'preview' -or $result.published -isnot [bool] -or $result.published `
            -or $result.portfolioId -ne $id -or !$result.acceptedPlanId -or $result.planId)) {
            throw 'The runner did not return an unpublished preview for the bound portfolio.'
        }
        return $result
    } finally { $psi.Environment.Clear(); $p.Dispose() }
} finally { $cred.Password.Dispose() }
