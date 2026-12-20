param([switch]$Azure)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\MarketEdge.Database'
$platform = if ($Azure) { 'Azure' } else { 'Local' }
$build = @('-c', 'Release', '/p:NetCoreBuild=true')
if ($Azure) { $build += '/p:DSP=Microsoft.Data.Tools.Schema.Sql.SqlAzureV12DatabaseSchemaProvider' }
Push-Location $project
try {
    $baselineFolder = Join-Path $PWD "bin\Release\AutomationBaseline$platform"
    $folder = Join-Path $PWD "bin\Release\AutomationOnly$platform"
    dotnet build @build /p:PortfolioSchemaScope=WatchlistLifecycleBaseline `
        "/p:IntermediateOutputPath=obj\Release\AutomationBaseline$platform\" -o $baselineFolder
    if ($LASTEXITCODE) { throw 'Portfolio baseline build failed.' }
    $baseline = Join-Path $baselineFolder 'MarketEdge.AutomationBaseline.dacpac'
    Copy-Item (Join-Path $baselineFolder 'MarketEdge.Database.dacpac') -Destination $baseline -Force
    dotnet build @build /p:PortfolioSchemaScope=AutomationOnly "/p:PortfolioBaselineDacpac=$baseline" `
        "/p:IntermediateOutputPath=obj\Release\AutomationOnly$platform\" -o $folder
    if ($LASTEXITCODE) { throw 'Automation DACPAC build failed.' }
    Write-Host "Review the deployment report before publishing: $folder\MarketEdge.Database.dacpac"
} finally {
    Pop-Location
}
