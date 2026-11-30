<#
.SYNOPSIS
Verifies the real local ZeroClaw to offline Rust MCP handoff.
.EXAMPLE
pwsh -NoProfile -File .\scripts\Test-LocalZeroClawHandoff.ps1
.EXAMPLE
pwsh -NoProfile -File .\scripts\Test-LocalZeroClawHandoff.ps1 -SqlPaperFlow

Runs the available-session Swing SQL regression with the selection returned by ZeroClaw.
Requires the two prebuilt local images, PowerShell 7, restored .NET 8 projects,
sqlcmd, SqlPackage, and a local default SQL Server instance with shared memory
and permission to create/drop a database. No restore, image pulls, published
ports, or real model providers. The script creates and drops its own database.
.EXAMPLE
pwsh -NoProfile -File .\scripts\Test-LocalZeroClawHandoff.ps1 -PositionActions

Tests the generic position action HTTP contract, grants, receipts, and accounting
on a disposable local database. No Docker images or Entra credentials needed.
#>
[CmdletBinding(DefaultParameterSetName = 'Prompt')]
param(
    [Parameter(ParameterSetName = 'Sql', Mandatory)]
    [switch]$SqlPaperFlow,
    [Parameter(ParameterSetName = 'Positions', Mandatory)]
    [switch]$PositionActions,
    [Parameter(ParameterSetName = 'SqlChild', Mandatory, DontShow)]
    [switch]$SqlFixtureContext,
    [string]$PlannerImage = 'marketedge-claw-planner:local',
    [string]$ExecutorImage = 'marketedge-claw-executor:local'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$claw = Join-Path $repo 'src\MarketEdge.Claw'
$testProject = Join-Path $repo 'tests\MarketEdge.Api.E2ETests\MarketEdge.Api.E2ETests.csproj'
$runId = [Guid]::NewGuid().ToString('N')
if ($SqlFixtureContext) {
    if ($env:MARKETEDGE_PORTFOLIO_TEST_DATABASE -cnotmatch '^MarketEdge_PortfolioSmoke_([0-9a-f]{32})$') {
        throw 'Run -SqlPaperFlow to provision the disposable local SQL fixture.'
    }
    $runId = $Matches[1]
    $PlannerImage = $env:MARKETEDGE_ZEROCLAW_FIXTURE_PLANNER
    $ExecutorImage = $env:MARKETEDGE_ZEROCLAW_FIXTURE_EXECUTOR
}
$modelContainer = "marketedge-claw-fixture-model-$runId"
$agentContainer = "marketedge-claw-fixture-agent-$runId"
$scratch = Join-Path (Split-Path $testProject) "obj\zeroclaw-$runId"

function Remove-FixtureContainers {
    $PSNativeCommandUseErrorActionPreference = $false
    $names = docker ps -a --filter "label=marketedge.fixture.run=$runId" --format '{{.Names}}'
    if ($LASTEXITCODE -ne 0) { throw 'Could not list the local fixture containers for cleanup.' }
    foreach ($name in @($agentContainer, $modelContainer)) {
        if ($name -in $names) {
            docker rm -f $name | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Could not remove fixture container $name." }
        }
    }
}

if ($SqlPaperFlow -or $PositionActions) {
    $handoffArgs = @()
    if ($SqlPaperFlow) {
        $plannerId = docker image inspect $PlannerImage --format '{{.Id}}'
        $executorId = docker image inspect $ExecutorImage --format '{{.Id}}'
        $version = docker run --rm --pull never --network none --cap-drop ALL `
            --security-opt no-new-privileges $plannerId --version
        if ($version -notmatch '\b0\.9\.0\b') { throw "Expected pinned ZeroClaw 0.9.0; got: $version" }
        Write-Host "Using $version, planner $plannerId, executor $executorId"
        $filter = 'FullyQualifiedName=MarketEdge.Api.E2ETests.SwingPortfolioPaperFlowSqlTests.AvailableSessionDataPublishesPlanAndScheduledTickFillsOnlyInBand'
        $handoffArgs = @('--environment', "MARKETEDGE_ZEROCLAW_SQL_HANDOFF=$PSCommandPath",
            '--environment', "MARKETEDGE_ZEROCLAW_FIXTURE_PLANNER=$plannerId",
            '--environment', "MARKETEDGE_ZEROCLAW_FIXTURE_EXECUTOR=$executorId")
    } else {
        $filter = 'FullyQualifiedName~SimulatedPositionSqlTests|FullyQualifiedName~PortfolioPositionAction|FullyQualifiedName~PortfolioPositionPolicyTests|FullyQualifiedName~PortfolioStrategySqlTests'
    }

    $database = "MarketEdge_PortfolioSmoke_$runId"
    $sqlProject = Join-Path $repo 'src\MarketEdge.Database\MarketEdge.Database.sqlproj'
    $dacpac = Join-Path (Split-Path $sqlProject) 'bin\Debug\MarketEdge.Database.dacpac'
    dotnet build $sqlProject --configuration Debug --no-restore -p:NuGetAudit=false --nologo -v:q
    $created = $false
    try {
        sqlcmd -S 'lpc:.' -E -C -b -d master -Q "CREATE DATABASE [$database];"
        $created = $true
        Write-Host "Publishing local dacpac to $database"
        sqlpackage /Action:Publish "/SourceFile:$dacpac" `
            "/TargetConnectionString:Server=lpc:.;Database=$database;Integrated Security=True;TrustServerCertificate=True;"

        dotnet test $testProject --no-restore -p:NuGetAudit=false --nologo `
            --filter $filter `
            --logger 'console;verbosity=normal' `
            --environment "MARKETEDGE_PORTFOLIO_TEST_DATABASE=$database" `
            @handoffArgs -- RunConfiguration.TreatNoTestsAsError=true
    }
    finally {
        try {
            # Also clean up if the test host had to terminate the handoff process.
            if ($SqlPaperFlow) { Remove-FixtureContainers }
            if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
        }
        finally {
            if ($created) {
                sqlcmd -S 'lpc:.' -E -C -b -d master -Q `
                    "ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$database];"
                Write-Host "Dropped disposable database $database"
            }
        }
    }
    return
}

$config = Join-Path $claw 'tests\container-shadow.toml'
$context = Join-Path $claw 'examples\india-context.json'
$mode = 'prompt'
docker image inspect $PlannerImage $ExecutorImage --format '{{.Id}}' | Out-Null
try {
    if ($SqlFixtureContext) {
        $config = Join-Path $claw 'tests\container-sql-paper-flow.toml'
        $mode = 'sql'
        New-Item -ItemType Directory -Path $scratch | Out-Null
        $context = Join-Path $scratch 'context.json'
        Set-Content -LiteralPath $context -Value ([Console]::In.ReadToEnd()) -Encoding utf8NoBOM -NoNewline
    }
    docker run -d --name $modelContainer --label "marketedge.fixture.run=$runId" `
        --pull never --network none --cap-drop ALL --security-opt no-new-privileges `
        --env HOME=/fixture-work `
        --mount "type=bind,source=$claw\tests\container-model-fixture.py,target=/fixture.py,readonly" `
        --entrypoint /opt/marketedge/python/bin/python $ExecutorImage -B /fixture.py $mode | Out-Null
    $probe = @'
import socket
import time
for _ in range(50):
    try:
        with socket.create_connection(("127.0.0.1", 18765), timeout=0.1):
            break
    except OSError:
        time.sleep(0.1)
else:
    raise SystemExit("Local model fixture did not start")
'@
    docker exec $modelContainer /opt/marketedge/python/bin/python -B -c $probe

    $message = if ($SqlFixtureContext) {
        'Use the offline prompt and validate the model selection, then return the validated selection.'
    } else {
        'Call the shadow prompt tool exactly once.'
    }
    $result = docker run --rm --name $agentContainer --label "marketedge.fixture.run=$runId" `
        --pull never --network "container:$modelContainer" --cap-drop ALL `
        --security-opt no-new-privileges --tmpfs /fixture-work:rw,mode=1777 `
        --env HOME=/fixture-work --env NO_COLOR=1 `
        --mount "type=bind,source=$config,target=/fixture-work/config.toml,readonly" `
        --mount "type=bind,source=$context,target=/fixtures/context.json,readonly" `
        $PlannerImage agent --config-dir /fixture-work -a fixture -m $message
    if ($SqlFixtureContext) {
        $selections = @($result | ForEach-Object {
            if ($_ -cmatch '^VERIFIED_ZEROCLAW_SQL_SELECTION (.+)$') { $Matches[1] }
        })
        if ($selections.Count -ne 1) {
            throw "Expected one Rust-validated selection from ZeroClaw. Output: $($result -join "`n")"
        }
        Write-Output $selections[0]
    } else {
        if ($result -notcontains 'VERIFIED_ZEROCLAW_STDIO_HANDOFF') {
            throw 'ZeroClaw did not return the MCP-specific success marker.'
        }
        Write-Output 'Verified ZeroClaw -> Rust stdio MCP -> synthetic prompt -> isolated model response.'
    }
}
catch {
    $PSNativeCommandUseErrorActionPreference = $false
    $modelLog = docker logs $modelContainer 2>&1
    [Console]::Error.WriteLine(($modelLog -join "`n"))
    throw
}
finally {
    Remove-FixtureContainers
    if ($SqlFixtureContext -and (Test-Path -LiteralPath $scratch)) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
