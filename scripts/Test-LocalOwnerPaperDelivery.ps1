<#
.SYNOPSIS
Runs the owner-paper delivery smoke against a disposable local SQL database.
.EXAMPLE
pwsh -NoProfile -File .\scripts\Test-LocalOwnerPaperDelivery.ps1

Requires PowerShell 7.4+, Python 3, sqlcmd, the global dotnet SqlPackage tool, restored .NET 8 projects,
and shared-memory access to a local default SQL Server instance. The fixture
uses synthetic planner/executor IDs and calls the real MarketEdge services
at the native tool boundary. The real listener, control client and Bot sender
use a loopback SQL service bridge and mock Telegram endpoint. The fixture
does not launch the gateway or settings MCP, or call Entra, a model or a feed.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$sqlDir = Join-Path $repo 'src\MarketEdge.Database'
$test = Join-Path $repo 'tests\MarketEdge.Api.E2ETests\MarketEdge.Api.E2ETests.csproj'
$db = "MarketEdge_PortfolioSmoke_$([Guid]::NewGuid().ToString('N'))"
$scratch = Join-Path (Split-Path $test) "obj\$db"
$create = Join-Path $scratch 'create.sql'
python --version
$tools = Split-Path (Get-Command sqlpackage -CommandType Application).Source
$dac = Get-ChildItem (Join-Path $tools '.store\microsoft.sqlpackage') -Filter 'Microsoft.SqlServer.Dac.dll' -File -Recurse |
    Where-Object FullName -like '*\tools\net8.0\any\*' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $dac) { throw 'The global SqlPackage tool must include its .NET 8 DacFx assembly.' }
[void][System.Reflection.Assembly]::LoadFrom($dac.FullName)
try {
    dotnet build (Join-Path $sqlDir 'MarketEdge.Database.sqlproj') --configuration Debug --output $scratch `
        --no-restore -p:NuGetAudit=false --nologo -v:q
    $package = [Microsoft.SqlServer.Dac.DacPackage]::Load((Join-Path $scratch 'MarketEdge.Database.dacpac'))
    # Generate the DAC's fresh-create script offline; no catalog diff against a shared SQL instance.
    $options = [Microsoft.SqlServer.Dac.DacDeployOptions]::new()
    $sql = [Microsoft.SqlServer.Dac.DacServices]::GenerateCreateScript($package, $db, $options)
    Set-Content -LiteralPath $create -Value $sql -Encoding Unicode
    sqlcmd -S 'lpc:.' -E -C -b -d master -Q "CREATE DATABASE [$db];"
    $cleanup = $true
    Write-Host "Applying local dacpac to $db"
    sqlcmd -S 'lpc:.' -E -C -b -d master -i $create
    # Preserve the compiler/test output for callers that buffer the pipeline, then return the test exit code.
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        dotnet test $test --no-restore -p:NuGetAudit=false --nologo `
            --filter 'FullyQualifiedName~OwnerPaperDeliverySqlTests' --logger 'console;verbosity=normal' `
            --environment "MARKETEDGE_PORTFOLIO_TEST_DATABASE=$db" `
            --environment "MARKETEDGE_OWNER_PAPER_DELIVERY_REPO=$repo" `
            -- RunConfiguration.TreatNoTestsAsError=true
        $testExitCode = $LASTEXITCODE
    }
    finally {
        $PSNativeCommandUseErrorActionPreference = $true
    }
}
finally {
    if ($package) { $package.Dispose() }
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
    if ($cleanup) {
        sqlcmd -S 'lpc:.' -E -C -b -d master -Q "IF DB_ID(N'$db') IS NOT NULL BEGIN ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db]; END;"
        Write-Host "Removed disposable database $db"
    }
}
if ($testExitCode -ne 0) { exit $testExitCode }
