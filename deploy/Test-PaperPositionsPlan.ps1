param(
    [Parameter(Mandatory)][string]$ReportPath,
    [Parameter(Mandatory)][string]$ScriptPath,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_]+$')][string]$DatabaseName
)
$ErrorActionPreference = 'Stop'
$ns = 'http://schemas.microsoft.com/sqlserver/dac/DeployReport/2012/02'
[xml]$xml = Get-Content -LiteralPath $ReportPath -Raw
$root = $xml.DocumentElement
if ($root.LocalName -cne 'DeploymentReport' -or $root.NamespaceURI -cne $ns -or
    @($root.ChildNodes | Where-Object { $_.LocalName -cnotin @('Operations','Alerts') -or $_.NamespaceURI -cne $ns }).Count -or
    $root.Alerts -isnot [string] -or $root.Alerts -cne '' -or
    $root.SelectNodes("*[local-name()='Alerts']").Count -ne 1 -or $root.SelectNodes("*[local-name()='Operations']").Count -gt 1) {
    throw "Malformed deployment report or alerts. Stop: $ReportPath"
}
$items = @(foreach ($op in $root.SelectNodes("*[local-name()='Operations']/*")) {
    if ($op.LocalName -cne 'Operation' -or $op.NamespaceURI -cne $ns -or -not $op.HasChildNodes) { throw 'Malformed DAC operation.' }
    foreach ($item in $op.ChildNodes) {
        if ($item.LocalName -cne 'Item' -or $item.NamespaceURI -cne $ns -or $item.HasChildNodes) { throw 'Malformed DAC item.' }
        "$($op.GetAttribute('Name')) $($item.GetAttribute('Type')) $($item.GetAttribute('Value'))"
    }
})
$expected = @(
    'Drop SqlIndex [portfolio].[Positions].[UX_PortfolioPositions_Open]'
    'Drop SqlCheckConstraint [portfolio].[CK_PortfolioCashLedger_Amount]'
    'Drop SqlCheckConstraint [portfolio].[CK_PortfolioFills_Values]'
    'Drop SqlCheckConstraint [portfolio].[CK_PortfolioPositions_Values]'
    'Alter SqlTable [portfolio].[CashLedger]'
    'Alter SqlTable [portfolio].[Fills]'
    'Alter SqlTable [portfolio].[Grants]'
    'Alter SqlTable [portfolio].[Positions]'
    'Alter SqlTable [portfolio].[Ticks]'
    'Create SqlIndex [portfolio].[Fills].[UX_PortfolioFills_SimulatedRequest]'
    'Create SqlIndex [portfolio].[Positions].[UX_PortfolioPositions_Open]'
    'Create SqlIndex [portfolio].[Ticks].[UX_PortfolioTicks_Window]'
    'Create SqlTable [portfolio].[PositionMarks]'
    'Create SqlForeignKeyConstraint [portfolio].[FK_PortfolioPositionMarks_Position]'
    'Create SqlCheckConstraint [portfolio].[CK_PortfolioPositionMarks_Price]'
    'Create SqlCheckConstraint [portfolio].[CK_PortfolioCashLedger_Amount]'
    'Create SqlCheckConstraint [portfolio].[CK_PortfolioFills_Values]'
    'Create SqlCheckConstraint [portfolio].[CK_PortfolioPositions_Values]'
    'Create SqlCheckConstraint [portfolio].[CK_PortfolioTicks_Result]'
)
if ($items.Count -and (Compare-Object -ReferenceObject $expected -DifferenceObject $items -CaseSensitive)) {
    throw "Unexpected or partial paper positions deployment plan. Stop: $ReportPath"
}

# Report items such as "Alter SqlTable" do not identify the columns, defaults or data motion.
# Compare the entire SQLCMD script, including batch order. Normalize only generated target
# metadata, platform-specific USE and line ends; unexpected DacFx versions must be reviewed.
$sql = (Get-Content -LiteralPath $ScriptPath -Raw).Replace("`r`n","`n")
$db = [regex]::Escape($DatabaseName)
$sql = $sql -creplace "(?m)^Deployment script for $db$", 'Deployment script for TARGET'
$sql = $sql -creplace "(?m)^:setvar DatabaseName `"$db`"$", ':setvar DatabaseName "TARGET"'
$sql = $sql -creplace "(?m)^:setvar DefaultFilePrefix `"$db`"`n", ''
$sql = $sql -creplace '(?m)^:setvar Default(?:Data|Log)Path "[^"\r\n$]*"\n', ''
$sql = $sql.Replace('/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */' + "`n",'')
$sql = $sql.Replace("SET NOEXEC OFF; `n*/","SET NOEXEC OFF;`n*/")
$batches = @([regex]::Split($sql, '(?m)^GO[ \t]*$') | ForEach-Object { $_.Trim() } |
    Where-Object { $_ -and $_ -cne 'USE [$(DatabaseName)];' })
$actual = $batches -join "`nGO`n"
$template = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'paper-positions-plan.sql.txt') -Raw).Replace("`r`n","`n").Trim()
if (-not $items.Count) {
    # The same generator scaffolding, without any DDL.
    $start = $template.IndexOf("PRINT N'Dropping Index", [StringComparison]::Ordinal)
    if ($start -lt 0) { throw 'Invalid plan template.' }
    $template = $template.Substring(0,$start) + "PRINT N'Update complete.';"
}
if ($actual -cne $template) {
    throw "Generated SQL does not match the reviewed legacy upgrade (or exact no-op). Stop: $ScriptPath"
}
Write-Host "Verified $($items.Count) reported changes and the complete generated SQL. No changes applied."
