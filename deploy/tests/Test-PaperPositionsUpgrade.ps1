<#
.SYNOPSIS
    Rehearses the exact reviewed DacFx script on a fresh localhost database. Supply a
    trusted pre-feature DACPAC containing the complete legacy portfolio schema.
#>
param([Parameter(Mandatory)][string]$LegacyDacpac, [Parameter(Mandatory)][string]$EvidenceDirectory)
$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $LegacyDacpac).Path
$dir = (New-Item -ItemType Directory -Path $EvidenceDirectory -ErrorAction Stop).FullName
$db = 'ME_PositionsRehearsal_' + [guid]::NewGuid().ToString('N')
$repoDeploy = Split-Path -Parent $PSScriptRoot
$local = @('-S','localhost','-E','-C','-I','-b','-l','10')
function Invoke-LocalSql([string[]]$SqlArgs) {
    & sqlcmd @local @SqlArgs
    if ($LASTEXITCODE) { throw 'Local sqlcmd failed.' }
}
Invoke-LocalSql @('-d','master','-Q',"CREATE DATABASE [$db]")
try {
    Get-FileHash -LiteralPath $package | Format-List | Out-File (Join-Path $dir 'legacy-package.txt')
    & sqlpackage /Action:Publish "/SourceFile:$package" `
        "/TargetConnectionString:Server=localhost;Initial Catalog=$db;Integrated Security=True;TrustServerCertificate=True" `
        /p:IgnorePostDeployScript=True /p:IgnorePreDeployScript=True /p:ScriptDatabaseOptions=False /p:AllowIncompatiblePlatform=True
    if ($LASTEXITCODE) { throw 'Local legacy fixture installation failed.' }
    foreach ($fixture in @('positions-legacy-data.sql','positions-snapshot.sql')) {
        Invoke-LocalSql @('-d',$db,'-i',(Join-Path $PSScriptRoot $fixture))
    }
    $argsPreview = @{SqlServer='localhost'; DatabaseName=$db; PaperPositionsOnly=$true; ReportOnly=$true}
    $report = Join-Path $dir 'before.xml'
    & (Join-Path $repoDeploy 'deploy-database.ps1') @argsPreview -ReportPath $report
    $script = [IO.Path]::ChangeExtension($report,'.sql')
    $ddl = Get-Content -LiteralPath $script -Raw
    if ($ddl -notmatch 'ALTER TABLE') { throw 'Expected an upgrade of a populated legacy fixture.' }
    # The XML still says just "Alter Grants" if a new permission defaults to true.
    $wrongDefault = $ddl.Replace('[DF_PortfolioGrants_OpenPositions] DEFAULT (0)', '[DF_PortfolioGrants_OpenPositions] DEFAULT (1)')
    $negative = Join-Path $dir 'negative-default.txt'
    Set-Content -LiteralPath $negative -Value $wrongDefault
    $rejected = $false
    try {
        & (Join-Path $repoDeploy 'Test-PaperPositionsPlan.ps1') -ReportPath $report -ScriptPath $negative -DatabaseName $db
    } catch {
        if ($_.Exception.Message -notlike 'Generated SQL does not match*') { throw }
        $rejected = $true
    } finally { Remove-Item -LiteralPath $negative }
    if (-not $rejected) { throw 'SQL guard accepted a grant-default change.' }
    # One connection/transaction, exact verified bytes; do not ask DacFx to compute another plan.
    "SET XACT_ABORT ON; BEGIN TRANSACTION;`nGO`n$ddl`nGO`nCOMMIT;`nGO" | & sqlcmd @local -d $db
    if ($LASTEXITCODE) { throw 'Local upgrade failed.' }
    Invoke-LocalSql @('-d',$db,'-i',(Join-Path $PSScriptRoot 'positions-verify.sql'))
    $after = Join-Path $dir 'after.xml'
    & (Join-Path $repoDeploy 'deploy-database.ps1') @argsPreview -ReportPath $after
    if (([xml](Get-Content -LiteralPath $after -Raw)).SelectNodes("//*[local-name()='Operation']").Count) {
        throw 'Second preview was not empty.'
    }
    Write-Host "PASS: preserved legacy rows, defaults and trusted constraints; no second-pass operations. Evidence: $dir"
} finally {
    Invoke-LocalSql @('-d','master','-Q',"ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db];")
}
