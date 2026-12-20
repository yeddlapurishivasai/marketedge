param(
    [string]$AppName = 'market-edge-dr-portfolio-worker-01',
    [string]$ResourceGroup = 'market-edge-dr-rg-01',
    [string]$Configuration = 'Release',
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\MarketEdge.Portfolios.Worker'
$folder = Join-Path $project ('bin\package-' + [Guid]::NewGuid().ToString('N'))
$zip = "$folder.zip"
try {
    # New Linux Web Apps no longer offer the worker's .NET 8 shared runtime.
    dotnet publish $project -c $Configuration -r linux-x64 --self-contained true -o $folder
    if ($LASTEXITCODE) { throw 'Portfolio worker publish failed.' }
    if ((Test-Path "$folder\wwwroot") -or (Test-Path "$folder\appsettings*.json") -or
        !(Test-Path "$folder\libcoreclr.so") -or !(Test-Path "$folder\MarketEdge.Portfolios.Worker.dll")) {
        throw 'Unexpected portfolio worker package.'
    }
    Compress-Archive -Path "$folder\*" -DestinationPath $zip
    if ($BuildOnly) {
        Write-Host "Portfolio worker package: $zip"
        return
    }
    az webapp config set --resource-group $ResourceGroup --name $AppName `
        --startup-file 'dotnet MarketEdge.Portfolios.Worker.dll' `
        --always-on true --http20-enabled true --ftps-state Disabled --min-tls-version 1.2 --output none
    if ($LASTEXITCODE) { throw 'Portfolio worker startup configuration failed.' }
    az webapp deploy --resource-group $ResourceGroup --name $AppName --src-path $zip --type zip `
        --track-status false --timeout 240000 --output none
    if ($LASTEXITCODE) { throw 'Portfolio worker deployment failed.' }
    $hostname = az webapp show --resource-group $ResourceGroup --name $AppName --query defaultHostName -o tsv
    if ($LASTEXITCODE -or !$hostname) { throw 'Could not resolve the deployed worker hostname.' }
    # ZIP deployment can succeed even when the process fails before Kestrel starts.
    $probe = @{ TimeoutSec = 120; MaximumRetryCount = 12; RetryIntervalSec = 5 }
    $status = Invoke-RestMethod "https://$hostname/" @probe
    if ($status.service -ne 'MarketEdge.Portfolios.Worker' -or $status.enabled -isnot [bool]) {
        throw "Unexpected response from the portfolio worker at $hostname."
    }
    if ($status.enabled) {
        Invoke-WebRequest "https://$hostname/health" @probe | Out-Null
        Write-Host "Portfolio worker ready at https://$hostname"
    } else {
        Write-Host "Portfolio worker deployed to https://$hostname (standby; processing disabled)."
    }
} finally {
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse }
    if (!$BuildOnly -and (Test-Path -LiteralPath $zip)) { Remove-Item -LiteralPath $zip }
}
