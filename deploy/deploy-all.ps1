<#
.SYNOPSIS
    Full deployment: database schema + seed, API, Python worker and portfolio worker to Azure.

.PARAMETER ResourceGroup
    Azure resource group name.

.PARAMETER SqlServer
    Azure SQL server FQDN.

.PARAMETER SqlUser
    SQL admin username.

.PARAMETER SqlPassword
    SQL admin password (prompted securely if not provided).

.PARAMETER StorageAccountName
    Azure Storage account name.

.PARAMETER ApiAppName
    API App Service name. Default: market-edge-dr-api-01

.PARAMETER WorkerAppName
    Worker App Service name. Default: market-edge-dr-worker-01

.PARAMETER PortfolioWorkerAppName
    Portfolio worker App Service name. Default: market-edge-dr-portfolio-worker-01

.PARAMETER SeedData
    If specified, seeds the database after schema deployment.

.PARAMETER SkipDatabase
    Skip database deployment.

.PARAMETER SkipApi
    Skip API deployment.

.PARAMETER SkipWorker
    Skip Python worker deployment.

.PARAMETER SkipPortfolioWorker
    Skip .NET portfolio worker deployment.

.EXAMPLE
    .\deploy-all.ps1 `
        -ResourceGroup "market-edge-dr-rg-01" `
        -SqlServer "market-edge-dr-sql-server-01.database.windows.net" `
        -SqlUser sqladmin `
        -StorageAccountName marketedgedrsa01 `
        -SeedData
#>

param(
    [string]$ResourceGroup = "market-edge-dr-rg-01",

    [string]$SqlServer = "market-edge-dr-sql-server-01.database.windows.net",

    [string]$SqlUser = "sqladmin",

    [SecureString]$SqlPassword,

    [string]$StorageAccountName = "marketedgedrsa01",

    [string]$ApiAppName = "market-edge-dr-api-01",
    [string]$WorkerAppName = "market-edge-dr-worker-01",
    [string]$PortfolioWorkerAppName = "market-edge-dr-portfolio-worker-01",

    [switch]$SeedData,
    [switch]$SkipDatabase,
    [switch]$SkipApi,
    [switch]$SkipWorker,
    [switch]$SkipPortfolioWorker,

    # Optional data-preserving SQL migration run before the dacpac publish.
    [string]$PreMigrationScript
)

$ErrorActionPreference = "Stop"
$ScriptDir = $PSScriptRoot

# Prompt for password once
if (-not $SqlPassword) {
    $SqlPassword = Read-Host -Prompt "Enter SQL password for $SqlUser" -AsSecureString
}

Write-Host "=== MarketEdge Full Deployment ===" -ForegroundColor Magenta
Write-Host ""

# 1. Database
if (-not $SkipDatabase) {
    Write-Host "--- Step 1: Database ---" -ForegroundColor Cyan
    $dbArgs = @{
        SqlServer     = $SqlServer
        SqlUser       = $SqlUser
        SqlPassword   = $SqlPassword
    }
    if ($SeedData) { $dbArgs.SeedData = $true }
    if ($PreMigrationScript) { $dbArgs.PreMigrationScript = $PreMigrationScript }
    & "$ScriptDir\deploy-database.ps1" @dbArgs
    Write-Host ""
}

& "$ScriptDir\deploy-apps.ps1" -Configure `
    -ResourceGroup $ResourceGroup `
    -ApiAppName $ApiAppName `
    -WorkerAppName $WorkerAppName `
    -PortfolioWorkerAppName $PortfolioWorkerAppName `
    -SkipApi:$SkipApi -SkipWorker:$SkipWorker -SkipPortfolioWorker:$SkipPortfolioWorker `
    -SqlServer $SqlServer `
    -SqlUser $SqlUser `
    -SqlPassword $SqlPassword `
    -StorageAccountName $StorageAccountName
Write-Host ""

Write-Host "=== Deployment Complete ===" -ForegroundColor Magenta
