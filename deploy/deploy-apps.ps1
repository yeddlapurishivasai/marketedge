<#
.SYNOPSIS
    Publishes the API (including the React UI), Python worker and .NET portfolio worker to Azure.

.DESCRIPTION
    Deploys application code only (no database). The API publish builds the React
    frontend (clientapp) and bundles it into wwwroot. Claw is deployed separately.
    Defaults target the 'dr' environment in resource group market-edge-dr-rg-01.

    App settings / connection strings are NOT changed here. Use -Configure (and supply
    -SqlUser / SQL password + storage account) to also (re)apply settings via
    configure-apps.ps1 — only needed on first deploy or when settings change.

.PARAMETER ResourceGroup
    Azure resource group name. Default: market-edge-dr-rg-01

.PARAMETER ApiAppName
    API App Service name. Default: market-edge-dr-api-01

.PARAMETER WorkerAppName
    Python worker App Service name. Default: market-edge-dr-worker-01

.PARAMETER PortfolioWorkerAppName
    Portfolio worker App Service name. Default: market-edge-dr-portfolio-worker-01

.PARAMETER Configuration
    Build configuration. Default: Release

.PARAMETER SkipApi
    Skip the API (+UI) deployment.

.PARAMETER SkipWorker
    Skip the Python worker deployment.

.PARAMETER SkipPortfolioWorker
    Skip the .NET portfolio worker deployment.

.PARAMETER Configure
    Also (re)apply app settings via configure-apps.ps1 before deploying.

.PARAMETER SqlServer
    Azure SQL server FQDN (used only with -Configure).
    Default: market-edge-dr-sql-server-01.database.windows.net

.PARAMETER SqlUser
    SQL admin username (used only with -Configure). Default: sqladmin

.PARAMETER SqlPassword
    SQL admin password (used only with -Configure; prompted securely if omitted).

.PARAMETER StorageAccountName
    Azure Storage account name (used only with -Configure). Default: marketedgedrsa01

.EXAMPLE
    # Publish API (UI) + Worker code with all dr defaults
    .\deploy-apps.ps1

.EXAMPLE
    # Publish only the .NET portfolio worker
    .\deploy-apps.ps1 -SkipApi -SkipWorker

.EXAMPLE
    # Publish only the API (including UI)
    .\deploy-apps.ps1 -SkipWorker -SkipPortfolioWorker

.EXAMPLE
    # Apply API and Python worker settings, then publish all three apps
    .\deploy-apps.ps1 -Configure -SqlUser sqladmin
#>

param(
    [string]$ResourceGroup  = "market-edge-dr-rg-01",
    [string]$ApiAppName     = "market-edge-dr-api-01",
    [string]$WorkerAppName  = "market-edge-dr-worker-01",
    [string]$PortfolioWorkerAppName = "market-edge-dr-portfolio-worker-01",
    [string]$Configuration  = "Release",

    [switch]$SkipApi,
    [switch]$SkipWorker,
    [switch]$SkipPortfolioWorker,

    [switch]$Configure,
    [string]$SqlServer          = "market-edge-dr-sql-server-01.database.windows.net",
    [string]$SqlUser            = "sqladmin",
    [SecureString]$SqlPassword,
    [string]$StorageAccountName = "marketedgedrsa01"
)

$ErrorActionPreference = "Stop"
$ScriptDir = $PSScriptRoot

Write-Host "=== MarketEdge App Deployment (API + UI + Workers) ===" -ForegroundColor Magenta
Write-Host ""

# Optional: (re)apply app settings first
if ($Configure) {
    Write-Host "--- Configure App Settings ---" -ForegroundColor Cyan
    if (-not $SqlPassword) {
        $SqlPassword = Read-Host -Prompt "Enter SQL password for $SqlUser" -AsSecureString
    }
    & "$ScriptDir\configure-apps.ps1" `
        -ResourceGroup $ResourceGroup `
        -ApiAppName $ApiAppName `
        -WorkerAppName $WorkerAppName `
        -SqlServer $SqlServer `
        -SqlUser $SqlUser `
        -SqlPassword $SqlPassword `
        -StorageAccountName $StorageAccountName
    Write-Host ""
}

# API (+ UI)
if (-not $SkipApi) {
    Write-Host "--- Deploy API (+ React UI) ---" -ForegroundColor Cyan
    & "$ScriptDir\deploy-api.ps1" `
        -ResourceGroup $ResourceGroup `
        -AppName $ApiAppName `
        -Configuration $Configuration
    Write-Host ""
}

# Worker
if (-not $SkipWorker) {
    Write-Host "--- Deploy Worker ---" -ForegroundColor Cyan
    & "$ScriptDir\deploy-worker.ps1" `
        -ResourceGroup $ResourceGroup `
        -AppName $WorkerAppName
    Write-Host ""
}

if (-not $SkipPortfolioWorker) {
    Write-Host "--- Deploy .NET portfolio worker ---" -ForegroundColor Cyan
    & "$ScriptDir\deploy-portfolio-worker.ps1" `
        -ResourceGroup $ResourceGroup `
        -AppName $PortfolioWorkerAppName `
        -Configuration $Configuration
    Write-Host ""
}

Write-Host "=== App Deployment Complete ===" -ForegroundColor Magenta
if (-not $SkipApi) { Write-Host "API/UI: https://$ApiAppName.azurewebsites.net" -ForegroundColor Green }
if (-not $SkipWorker) { Write-Host "Worker: https://$WorkerAppName.azurewebsites.net" -ForegroundColor Green }
