<#
.SYNOPSIS
    Deploys the MarketEdge database schema (dacpac) and optionally seeds data.

.PARAMETER SqlServer
    Azure SQL server name (e.g., market-edge-dr-sql-server-01.database.windows.net)

.PARAMETER DatabaseName
    Target database name. Default: MarketEdge

.PARAMETER SqlUser
    SQL admin username.

.PARAMETER SqlPassword
    SQL admin password (prompted securely if not provided).

.PARAMETER UseEntra
    Uses Microsoft Entra authentication for Azure SQL instead of SQL credentials. For a local
    deployment, sign in with the authorized Azure CLI account first.

.PARAMETER ReportPath
    Writes a read-only deployment report before publishing.

.PARAMETER ReportOnly
    Generates the report, without publishing or running pre-deployment or seed scripts.

.PARAMETER RequireAdditive
    Publishes only when the deployment report contains no non-create operations or alerts.

.PARAMETER PortfolioOnly
    Uses the same SQL project to publish only portfolio and Swing evidence objects, leaving
    existing catalog, options, constraints, and reference data untouched.

.PARAMETER SwingContextOnly
    Updates only the Swing Stage 2 source view and context capture and available-data procedures. The deployment
    report must contain no other changes or alerts.

.PARAMETER PaperPositionsOnly
    Read-only preview of the legacy paper positions upgrade. Requires -ReportOnly and a
    fresh -ReportPath. Writes and checks both the DAC report and complete generated SQL.

.PARAMETER SwingThesesOnly
    Read-only preview of the entry-thesis table and weekly Stage 2 context changes.
    Requires -ReportOnly and a fresh -ReportPath. Rejects partial plans and unrelated DDL.

.PARAMETER WatchlistLifecycleOnly
    Read-only preview of the watch-item status check and reservation table.
    Requires -ReportOnly and a fresh -ReportPath. Never publishes.

.PARAMETER SeedData
    If specified, runs SeedData.sql after schema deployment.

.PARAMETER PreviewTicketsOnly
    Read-only preview targeting only the manual preview test ticket table.

.PARAMETER NightlyReviewOnly
    Isolates the pending-watchlist review columns and review receipt table. Preview first
    with -ReportOnly, then publish using the reviewed complete script's SHA-256.

.PARAMETER PortfolioAllocationOnly
    Isolates the Swing portfolio allocation-cap column and check constraint. Preview first
    with -ReportOnly, then publish using the reviewed complete script's SHA-256.

.PARAMETER ApprovedScriptHash
    Required to publish -NightlyReviewOnly or -PortfolioAllocationOnly. Must match the
    complete generated SQL exactly.

.PARAMETER Configuration
    Build configuration. Default: Release

.EXAMPLE
    .\deploy-database.ps1 -SqlServer "market-edge-dr-sql-server-01.database.windows.net" -SqlUser sqladmin -SeedData
#>

param(
    [string]$SqlServer = "market-edge-dr-sql-server-01.database.windows.net",

    [string]$DatabaseName = "MarketEdge",

    [string]$SqlUser = "sqladmin",

    [SecureString]$SqlPassword,

    [switch]$UseEntra,

    [string]$ReportPath,

    [switch]$ReportOnly,

    [switch]$RequireAdditive,

    [switch]$PortfolioOnly,

    [switch]$SwingContextOnly,

    [switch]$PaperPositionsOnly,

    [switch]$SwingThesesOnly,

    [switch]$WatchlistLifecycleOnly,

    [switch]$PreviewTicketsOnly,

    [switch]$TelegramSwingOnly,

    [switch]$NightlyReviewOnly,

    [switch]$PortfolioAllocationOnly,

    [ValidatePattern('^[A-Fa-f0-9]{64}$')][string]$ApprovedScriptHash,

    [switch]$SeedData,

    # Optional SQL script run AGAINST THE TARGET *before* the dacpac publish.
    # Used for data-preserving schema migrations (e.g. table renames) so the
    # publish does not have to drop/recreate tables. Safe to leave unset.
    [string]$PreMigrationScript,

    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$DbProject = Join-Path $RepoRoot "src\MarketEdge.Database"
$DacpacPath = Join-Path $DbProject "bin\$Configuration\MarketEdge.Database.dacpac"
$SeedScript = Join-Path $DbProject "Scripts\SeedData.sql"

# Determine if target is Azure SQL (needs SqlAzureV12 provider)
$isAzure = $SqlServer -match '\.database\.windows\.net$'
if ($UseEntra -and (-not $isAzure -or $SqlPassword -or $SeedData -or $PreMigrationScript)) {
    throw '-UseEntra requires Azure SQL, no SQL password, and no seed or pre-migration scripts.'
}
if (($ReportOnly -or $RequireAdditive) -and -not $ReportPath) {
    throw '-ReportPath is required with -ReportOnly or -RequireAdditive.'
}
if ($ReportPath -and ($SeedData -or $PreMigrationScript)) {
    throw 'Previewed deployments do not run seed or pre-migration scripts.'
}
if ($PortfolioOnly -and (-not $RequireAdditive -or -not $ReportPath)) {
    throw '-PortfolioOnly requires -RequireAdditive and -ReportPath.'
}
if ($SwingContextOnly -and (-not $ReportPath -or $PortfolioOnly -or $RequireAdditive)) {
    throw '-SwingContextOnly requires -ReportPath and cannot be combined with -PortfolioOnly or -RequireAdditive.'
}
$strictPreview = $PaperPositionsOnly -or $SwingThesesOnly -or $WatchlistLifecycleOnly -or $PreviewTicketsOnly -or
    $TelegramSwingOnly -or $PortfolioAllocationOnly
if ($ApprovedScriptHash -and ((-not $NightlyReviewOnly -and -not $PortfolioAllocationOnly) -or $ReportOnly)) {
    throw '-ApprovedScriptHash is only valid when publishing an approved isolated schema scope.'
}
if ($strictPreview -or $NightlyReviewOnly) {
    if ((-not $ReportOnly -and -not $NightlyReviewOnly -and -not $PortfolioAllocationOnly) -or -not $ReportPath -or
        $PortfolioOnly -or $SwingContextOnly -or $RequireAdditive -or
        @(@($PaperPositionsOnly, $SwingThesesOnly, $WatchlistLifecycleOnly, $PreviewTicketsOnly, $TelegramSwingOnly,
                $NightlyReviewOnly, $PortfolioAllocationOnly) | Where-Object { $_ }).Count -ne 1) {
        throw 'Choose one isolated scope with -ReportPath; legacy strict scopes also require -ReportOnly.'
    }
    if (($NightlyReviewOnly -or $PortfolioAllocationOnly) -and -not $ReportOnly -and -not $ApprovedScriptHash) {
        throw 'Preview the isolated scope first, inspect the complete SQL, then provide -ApprovedScriptHash.'
    }
    $localPattern = if ($PortfolioAllocationOnly) { '^ME_AllocationRehearsal_[a-f0-9]{32}$' }
        elseif ($WatchlistLifecycleOnly) { '^ME_WatchlistRehearsal_[a-f0-9]{32}$' }
        elseif ($SwingThesesOnly) { '^ME_ThesisRehearsal_[a-f0-9]{32}$' }
        else { '^ME_PositionsRehearsal_[a-f0-9]{32}$' }
    if ($PreviewTicketsOnly) { $localPattern = '^ME_TicketRehearsal_[a-f0-9]{32}$' }
    if ($TelegramSwingOnly) { $localPattern = '^ME_TelegramRehearsal_[a-f0-9]{32}$' }
    if ($NightlyReviewOnly) { $localPattern = '^ME_ReviewRehearsal_[a-f0-9]{32}$' }
    if (($isAzure -and -not $UseEntra) -or (-not $isAzure -and ($SqlServer -ne 'localhost' -or
            $DatabaseName -cnotmatch $localPattern -or $SqlPassword))) {
        throw 'Use -UseEntra on Azure, or the disposable localhost Windows-authenticated rehearsal.'
    }
    if ($DatabaseName -cnotmatch '^[A-Za-z0-9_]+$') { throw 'Unexpected target database name.' }
    $ReportPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportPath)
    if ([IO.Path]::GetExtension($ReportPath) -ne '.xml') { throw 'Provide a new .xml report path.' }
    $scriptPath = [IO.Path]::ChangeExtension($ReportPath, '.sql')
    $masterScript = [IO.Path]::ChangeExtension($ReportPath, $null).TrimEnd('.') + '_Master.sql'
    foreach ($path in @($ReportPath, $scriptPath, $masterScript)) {
        if (Test-Path -LiteralPath $path) { throw "Use fresh preview output paths: $path already exists." }
    }
}

if ($UseEntra) {
    $connection = [System.Data.Common.DbConnectionStringBuilder]::new()
    $connection['Server'] = "tcp:$SqlServer,1433"
    $connection['Database'] = $DatabaseName
    $connection['Authentication'] = 'Active Directory Default'
    $connection['Encrypt'] = $true
    $connection['TrustServerCertificate'] = $false
    $connection['Connect Timeout'] = 15
    $target = @("/TargetConnectionString:$($connection.ConnectionString)")
} elseif ($strictPreview -or $NightlyReviewOnly) {
    $target = @("/TargetConnectionString:Server=localhost;Initial Catalog=$DatabaseName;Integrated Security=True;TrustServerCertificate=True")
} else {
    if (-not $SqlPassword) {
        $SqlPassword = Read-Host -Prompt "Enter SQL password for $SqlUser" -AsSecureString
    }
    $passwordPointer = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($SqlPassword)
    try {
        $PlainPassword = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($passwordPointer)
    } finally {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($passwordPointer)
    }
    $target = @("/TargetServerName:$SqlServer", "/TargetDatabaseName:$DatabaseName",
        "/TargetUser:$SqlUser", "/TargetPassword:$PlainPassword", '/TargetTrustServerCertificate:True')
}

# Build dacpac
Write-Host "Building database project..." -ForegroundColor Cyan
$buildArgs = @("-c", $Configuration, "/p:NetCoreBuild=true", "/p:TargetFramework=netstandard2.1")
if ($isAzure) {
    $buildArgs += "/p:DSP=Microsoft.Data.Tools.Schema.Sql.SqlAzureV12DatabaseSchemaProvider"
    Write-Host "  Target: Azure SQL Database" -ForegroundColor Yellow
} else {
    Write-Host "  Target: SQL Server (on-premises)" -ForegroundColor Yellow
}
Push-Location $DbProject
try {
    if ($PortfolioOnly -or $SwingContextOnly -or $strictPreview -or $NightlyReviewOnly) {
        $baselineName = if ($SwingContextOnly) { 'SwingContextBaseline' } else { 'PortfolioBaseline' }
        $baselineScope = if ($SwingContextOnly) { 'SwingContextBaseline' } else { 'Baseline' }
        $packageName = if ($SwingContextOnly) { 'SwingContextOnly' } else { 'PortfolioOnly' }
        $packageScope = if ($SwingContextOnly) { 'SwingContextOnly' } else { 'Portfolio' }
        if ($strictPreview -or $NightlyReviewOnly) {
            # Keep different target platforms out of each other's incremental build outputs.
            $platform = if ($isAzure) { 'Azure' } else { 'Local' }
            $baselineScope = if ($SwingThesesOnly) { 'SwingThesesBaseline' } else { 'PaperPositionsBaseline' }
            $packageScope = if ($SwingThesesOnly) { 'SwingThesesOnly' } else { 'PaperPositionsOnly' }
            if ($WatchlistLifecycleOnly) { $baselineScope = 'WatchlistLifecycleBaseline'; $packageScope = 'WatchlistLifecycleOnly' }
            if ($PreviewTicketsOnly) { $baselineScope = 'WatchlistLifecycleBaseline'; $packageScope = 'PreviewTicketsOnly' }
            if ($TelegramSwingOnly) { $baselineScope = 'WatchlistLifecycleBaseline'; $packageScope = 'TelegramSwingOnly' }
            if ($NightlyReviewOnly) { $baselineScope = 'WatchlistLifecycleBaseline'; $packageScope = 'NightlyReviewOnly' }
            if ($PortfolioAllocationOnly) { $packageScope = 'PortfolioAllocationOnly' }
            $baselineName = $baselineScope + $platform
            $packageName = $packageScope + $platform
        }
        $packageDir = Join-Path $DbProject "bin\$Configuration\$packageName"
        if ($PortfolioAllocationOnly) {
            dotnet build @buildArgs "/p:PortfolioSchemaScope=$packageScope" `
                "/p:IntermediateOutputPath=obj\$Configuration\$packageName\" -o $packageDir
            if ($LASTEXITCODE -ne 0) { throw "Scoped database build failed: $packageName." }
        } else {
            $baselineDir = Join-Path $DbProject "bin\$Configuration\$baselineName"
            $baseline = Join-Path $baselineDir "MarketEdge.$baselineName.dacpac"
            dotnet build @buildArgs "/p:PortfolioSchemaScope=$baselineScope" "/p:IntermediateOutputPath=obj\$Configuration\$baselineName\" -o $baselineDir
            if ($LASTEXITCODE -ne 0) { throw "Database baseline build failed: $baselineName." }
            Copy-Item -LiteralPath (Join-Path $baselineDir 'MarketEdge.Database.dacpac') -Destination $baseline -Force
            dotnet build @buildArgs "/p:PortfolioSchemaScope=$packageScope" "/p:PortfolioBaselineDacpac=$baseline" `
                "/p:IntermediateOutputPath=obj\$Configuration\$packageName\" -o $packageDir
            if ($LASTEXITCODE -ne 0) { throw "Scoped database build failed: $packageName." }
        }
        $DacpacPath = Join-Path $packageDir 'MarketEdge.Database.dacpac'
    } else {
        dotnet build @buildArgs
        if ($LASTEXITCODE -ne 0) { throw 'Database project build failed.' }
    }
} finally {
    Pop-Location
}

# Find sqlpackage
$sqlpackage = Get-Command sqlpackage -ErrorAction SilentlyContinue
if (-not $sqlpackage) {
    $sqlpackage = Join-Path $env:USERPROFILE ".dotnet\tools\sqlpackage.exe"
    if (-not (Test-Path $sqlpackage)) {
        throw "sqlpackage not found. Install with: dotnet tool install -g microsoft.sqlpackage"
    }
}

$publishOptions = @('/p:BlockOnPossibleDataLoss=True', '/p:DropObjectsNotInSource=False')
if ($RequireAdditive -or $SwingContextOnly -or $strictPreview -or $NightlyReviewOnly) {
    $publishOptions += @('/p:DropConstraintsNotInSource=False', '/p:DropIndexesNotInSource=False',
        '/p:IncludeCompositeObjects=False', '/p:ScriptDatabaseOptions=False',
        '/p:IgnorePreDeployScript=True', '/p:IgnorePostDeployScript=True')
}

if ($strictPreview -or $NightlyReviewOnly) {
    $publishOptions += @('/p:AllowTableRecreation=False', '/p:IgnoreColumnOrder=True', '/p:ScriptNewConstraintValidation=True',
        '/p:GenerateSmartDefaults=False', '/p:IgnorePermissions=True', '/p:IgnoreRoleMembership=True')
    & $sqlpackage /Action:DeployReport "/SourceFile:$DacpacPath" @target @publishOptions "/OutputPath:$ReportPath"
    if ($LASTEXITCODE -ne 0) { throw 'Scoped database report failed. No publish.' }
    # On Azure the combined /DeployScriptPath + /DeployReportPath form can omit the final
    # WITH CHECK CHECK batches. Request the complete standalone Script; verify both outputs.
    & $sqlpackage /Action:Script "/SourceFile:$DacpacPath" @target @publishOptions "/OutputPath:$scriptPath"
    if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath $masterScript)) {
        throw 'Scoped database preview failed or proposed a master database script. No publish.'
    }
    if ($NightlyReviewOnly) {
        [xml]$reviewReport = Get-Content -LiteralPath $ReportPath -Raw
        if ($reviewReport.SelectNodes("//*[local-name()='Alert' or local-name()='Issue']").Count -ne 0) {
            throw 'Nightly review preview contains alerts. No publish.'
        }
        $allowedReviewOperations = @(
            'Alter SqlTable [portfolio].[WatchlistItems]',
            'Create SqlTable [portfolio].[WatchlistReviewRuns]',
            'Create SqlIndex [portfolio].[WatchlistReviewRuns].[IX_WatchlistReviewRuns_History]',
            'Create SqlForeignKeyConstraint Foreign Key: unnamed constraint on [portfolio].[WatchlistReviewRuns]',
            'Create SqlForeignKeyConstraint [portfolio].[FK_WatchlistReviewRuns_Plan]',
            'Create SqlCheckConstraint [portfolio].[CK_WatchlistReviewRuns_Json]',
            'Create SqlCheckConstraint [portfolio].[CK_WatchlistItems_Review]'
        )
        $actualReviewOperations = @(
            foreach ($operation in $reviewReport.SelectNodes("//*[local-name()='Operations']/*")) {
                if ($operation.LocalName -ne 'Operation' -or $operation.ChildNodes.Count -eq 0) {
                    throw 'Unexpected nightly review report structure. No publish.'
                }
                foreach ($item in $operation.ChildNodes) {
                    if ($item.LocalName -ne 'Item') { throw 'Unexpected nightly review item. No publish.' }
                    "$($operation.GetAttribute('Name')) $($item.GetAttribute('Type')) $($item.GetAttribute('Value'))"
                }
            }
        )
        if ($actualReviewOperations.Count -ne 0 -and
            ($actualReviewOperations.Count -ne $allowedReviewOperations.Count -or
                (Compare-Object $actualReviewOperations $allowedReviewOperations -CaseSensitive))) {
            throw 'Nightly review deployment is partial or includes unrelated changes. No publish.'
        }
        $scriptHash = (Get-FileHash -LiteralPath $scriptPath -Algorithm SHA256).Hash
        Write-Host "Complete nightly review script SHA-256: $scriptHash"
        if ($ReportOnly) { return }
        if ($scriptHash -ine $ApprovedScriptHash) {
            throw 'Nightly review SQL differs from the reviewed script. No publish.'
        }
        & $sqlpackage /Action:Publish "/SourceFile:$DacpacPath" @target @publishOptions
        if ($LASTEXITCODE -ne 0) { throw 'Nightly review schema deployment failed.' }
        Write-Host 'Reviewed nightly watchlist schema deployed successfully.' -ForegroundColor Green
        return
    }
    if ($PortfolioAllocationOnly) {
        [xml]$allocationReport = Get-Content -LiteralPath $ReportPath -Raw
        if ($allocationReport.SelectNodes("//*[local-name()='Alert' or local-name()='Issue']").Count -ne 0) {
            throw 'Portfolio allocation preview contains alerts. No publish.'
        }
        $allowedAllocationOperations = @(
            'Alter SqlTable [portfolio].[Portfolios]',
            'Create SqlCheckConstraint [portfolio].[CK_Portfolios_MaxPositionAllocationPct]'
        )
        $actualAllocationOperations = @(
            foreach ($operation in $allocationReport.SelectNodes("//*[local-name()='Operations']/*")) {
                if ($operation.LocalName -ne 'Operation' -or $operation.ChildNodes.Count -eq 0) {
                    throw 'Unexpected portfolio allocation report structure. No publish.'
                }
                foreach ($item in $operation.ChildNodes) {
                    if ($item.LocalName -ne 'Item') { throw 'Unexpected portfolio allocation report item. No publish.' }
                    "$($operation.GetAttribute('Name')) $($item.GetAttribute('Type')) $($item.GetAttribute('Value'))"
                }
            }
        )
        if ($actualAllocationOperations.Count -ne 0 -and
            ($actualAllocationOperations.Count -ne $allowedAllocationOperations.Count -or
                (Compare-Object $actualAllocationOperations $allowedAllocationOperations -CaseSensitive))) {
            throw 'Portfolio allocation deployment is partial or includes unrelated changes. No publish.'
        }
        $scriptHash = (Get-FileHash -LiteralPath $scriptPath -Algorithm SHA256).Hash
        Write-Host "Complete portfolio allocation script SHA-256: $scriptHash"
        if ($ReportOnly) { return }
        if ($scriptHash -ine $ApprovedScriptHash) {
            throw 'Portfolio allocation SQL differs from the reviewed script. No publish.'
        }
        & $sqlpackage /Action:Publish "/SourceFile:$DacpacPath" @target @publishOptions
        if ($LASTEXITCODE -ne 0) { throw 'Portfolio allocation schema deployment failed.' }
        Write-Host 'Reviewed portfolio allocation schema deployed successfully.' -ForegroundColor Green
        return
    }
    $guard = if ($WatchlistLifecycleOnly) { 'Test-WatchlistLifecyclePlan.ps1' } elseif ($SwingThesesOnly) { 'Test-SwingThesesPlan.ps1' } else { 'Test-PaperPositionsPlan.ps1' }
    if ($PreviewTicketsOnly) { $guard = 'Test-PreviewTicketsPlan.ps1' }
    if ($TelegramSwingOnly) { $guard = 'Test-TelegramSwingPlan.ps1' }
    & (Join-Path $PSScriptRoot $guard) -ReportPath $ReportPath -ScriptPath $scriptPath -DatabaseName $DatabaseName
    return
}

if ($ReportPath) {
    Write-Host "`nPreviewing dacpac deployment to $SqlServer/$DatabaseName..." -ForegroundColor Cyan
    & $sqlpackage /Action:DeployReport "/SourceFile:$DacpacPath" @target "/OutputPath:$ReportPath" `
        @publishOptions
    if ($LASTEXITCODE -ne 0) { throw 'dacpac deployment preview failed.' }
    if ($RequireAdditive -or $SwingContextOnly) {
        [xml]$report = Get-Content -LiteralPath $ReportPath -Raw
        $operationList = $report.SelectSingleNode("/*[local-name()='DeploymentReport']/*[local-name()='Operations']")
        if ($null -eq $operationList) {
            throw "Deployment preview did not contain a DACPAC operations list. Review: $ReportPath"
        }
        $operations = $operationList.SelectNodes('*')
        $alerts = $report.SelectNodes("//*[local-name()='Alert' or local-name()='Issue']")
        if ($SwingContextOnly) {
            $allowed = @('Alter SqlView [dbo].[SwingPortfolioContextStage2]', 'Alter SqlProcedure [dbo].[SwingPortfolioContextCapture]',
                'Create SqlProcedure [dbo].[SwingPortfolioContextAvailable]', 'Alter SqlProcedure [dbo].[SwingPortfolioContextAvailable]')
            $unexpected = @($operations | Where-Object {
                $operation = $_
                $operation.LocalName -ne 'Operation' -or $operation.ChildNodes.Count -eq 0 -or
                @($operation.ChildNodes | Where-Object {
                    $_.LocalName -ne 'Item' -or
                    "$($operation.GetAttribute('Name')) $($_.GetAttribute('Type')) $($_.GetAttribute('Value'))" -cnotin $allowed
                }).Count -gt 0
            })
            if ($unexpected.Count -gt 0 -or $alerts.Count -gt 0) {
                throw "Deployment preview is not an isolated Swing context update or reports alerts. Review: $ReportPath"
            }
        } elseif (@($operations | Where-Object { $_.GetAttribute('Name') -ne 'Create' }).Count -gt 0 -or $alerts.Count -gt 0) {
            throw "Deployment preview is not create-only or reports alerts. Review: $ReportPath"
        }
    }
    if ($ReportOnly) { return }
}

# Run pre-deployment migration (data-preserving schema changes) if requested
if ($PreMigrationScript) {
    if (-not (Test-Path $PreMigrationScript)) {
        throw "PreMigrationScript not found: $PreMigrationScript"
    }
    Write-Host "`nRunning pre-deployment migration: $PreMigrationScript" -ForegroundColor Cyan

    $sqlcmdPre = Get-Command sqlcmd -ErrorAction SilentlyContinue
    if (-not $sqlcmdPre) {
        $sqlcmdPre = "C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\180\Tools\Binn\SQLCMD.EXE"
        if (-not (Test-Path $sqlcmdPre)) {
            throw "sqlcmd not found. Install SQL Server command line tools."
        }
    }

    & $sqlcmdPre -S $SqlServer -d $DatabaseName -U $SqlUser -P $PlainPassword -C -b -i $PreMigrationScript
    if ($LASTEXITCODE -ne 0) { throw "Pre-deployment migration failed" }
    Write-Host "Pre-deployment migration complete." -ForegroundColor Green
}

# Deploy dacpac
Write-Host "`nPublishing dacpac to $SqlServer/$DatabaseName..." -ForegroundColor Cyan
& $sqlpackage /Action:Publish `
    /SourceFile:$DacpacPath `
    @target `
    @publishOptions

if ($LASTEXITCODE -ne 0) { throw "dacpac deployment failed" }
Write-Host "Schema deployed successfully." -ForegroundColor Green

# Seed data
if ($SeedData) {
    Write-Host "`nSeeding data..." -ForegroundColor Cyan

    $sqlcmd = Get-Command sqlcmd -ErrorAction SilentlyContinue
    if (-not $sqlcmd) {
        $sqlcmd = "C:\Program Files\Microsoft SQL Server\Client SDK\ODBC\180\Tools\Binn\SQLCMD.EXE"
        if (-not (Test-Path $sqlcmd)) {
            throw "sqlcmd not found. Install SQL Server command line tools."
        }
    }

    & $sqlcmd -S $SqlServer -d $DatabaseName -U $SqlUser -P $PlainPassword -i $SeedScript -C
    if ($LASTEXITCODE -ne 0) { throw "Seed data failed" }
    Write-Host "Seed data loaded successfully." -ForegroundColor Green
}

Write-Host "`nDatabase deployment complete!" -ForegroundColor Green
