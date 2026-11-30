param([Parameter(Mandatory)][string]$ReportPath,[Parameter(Mandatory)][string]$ScriptPath,
      [Parameter(Mandatory)][string]$DatabaseName)
$ErrorActionPreference='Stop'
if ($DatabaseName -cne 'MarketEdge' -and $DatabaseName -cnotmatch '^ME_TicketRehearsal_[a-f0-9]{32}$') { throw 'Unexpected target.' }
$text=(Get-Content -LiteralPath $ReportPath -Raw).Trim()
$header='<?xml version="1.0" encoding="utf-8"?><DeploymentReport xmlns="http://schemas.microsoft.com/sqlserver/dac/DeployReport/2012/02"><Alerts />'
if ($text -ceq ($header+'</DeploymentReport>')) {
    & (Join-Path $PSScriptRoot 'Test-SwingThesesPlan.ps1') -ReportPath $ReportPath -ScriptPath $ScriptPath -DatabaseName $DatabaseName
    return
}
$items=@(
    '<Item Value="[portfolio].[WatchlistPreviewTestTickets]" Type="SqlTable" />',
    '<Item Value="[portfolio].[FK_WatchlistPreviewTestTickets_Plan]" Type="SqlForeignKeyConstraint" />'
)
$items+=@('Slot','Consumption','Issued') | ForEach-Object {'<Item Value="[portfolio].[CK_WatchlistPreviewTestTickets_'+$_+']" Type="SqlCheckConstraint" />'}
$remaining=$text
foreach($item in $items){
    if([regex]::Matches($remaining,[regex]::Escape($item)).Count -ne 1){throw 'Missing, duplicate or unreviewed ticket operation.'}
    $remaining=$remaining.Replace($item,'')
}
if($remaining -cne ($header+'<Operations><Operation Name="Create"></Operation></Operations></DeploymentReport>')){throw 'Unexpected report structure or additional operations.'}
$sql=(Get-Content -LiteralPath $ScriptPath -Raw).Replace("`r`n","`n")
foreach($prefix in @('Deployment script for ',':setvar DatabaseName "',':setvar DefaultFilePrefix "')){
    $suffix=if($prefix.StartsWith(':')){'"'}else{''}
    $line=$prefix+$DatabaseName+$suffix+"`n"
    if(!$sql.Contains($line)){throw 'Script target mismatch'}
    $sql=$sql.Replace($line,$prefix+'TARGET'+$suffix+"`n")
}
# The three independent CHECKs and their trust statements can be emitted in any
# order. Hash every complete batch (including sqlcmd directives), not just DDL names.
$batches=@([regex]::Split($sql,'(?m)^GO[ \t]*$')|ForEach-Object {$_.Trim()}|Where-Object {$_})
$canonical=@(for($i=0;$i -lt $batches.Count;$i++){
    if($batches[$i].StartsWith("PRINT N'Creating Check Constraint ")){
        $pairs=@(while($i -lt $batches.Count -and $batches[$i].StartsWith("PRINT N'Creating Check Constraint ")){
            "$($batches[$i])`nGO`n$($batches[$i+1])";$i+=2
        })
        [array]::Sort($pairs,[StringComparer]::Ordinal);$pairs;$i--
    }elseif($batches[$i].StartsWith('ALTER TABLE [portfolio].[WatchlistPreviewTestTickets] WITH CHECK CHECK CONSTRAINT ')){
        $lines=@($batches[$i] -split "`n"|Where-Object {$_})
        if($lines.Count -ne 4 -or @($lines|Where-Object {$_ -cnotmatch '^ALTER TABLE \[portfolio\]\.\[WatchlistPreviewTestTickets\] WITH CHECK CHECK CONSTRAINT \[(?:FK|CK)_WatchlistPreviewTestTickets_\w+\];$'}).Count){throw 'Unexpected validation batch'}
        [array]::Sort($lines,[StringComparer]::Ordinal);$lines -join "`n"
    }else{$batches[$i]}
})
$sha=[Security.Cryptography.SHA256]::Create()
try{$hash=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($canonical -join "`nGO`n")))).Replace('-','')}
finally{$sha.Dispose()}
$approved=if($DatabaseName -ceq 'MarketEdge'){'368D51747A3E815103D7A1AAFC7685CB2D8BE33523A84A874E2DA8DC73ED16CE'}else{'FF3A96D9A201113CA65A1254348B4D99E875603D5F2797460D40FA28FA4A01C6'}
if($hash -cne $approved){throw "Complete ticket SQL differs from reviewed batches ($hash)."}
Write-Host 'Verified five additive operations, no alerts and complete ticket SQL.'
