param([Parameter(Mandatory)][string]$ReportPath,
      [Parameter(Mandatory)][string]$ScriptPath,
      [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_]+$')][string]$DatabaseName)
$ErrorActionPreference='Stop'
[xml]$xml=Get-Content -LiteralPath $ReportPath -Raw
$ns='http://schemas.microsoft.com/sqlserver/dac/DeployReport/2012/02'
$root=$xml.DocumentElement
if($root.Name -cne 'DeploymentReport' -or $root.NamespaceURI -cne $ns -or
   $root.SelectNodes("*[local-name()='Alerts']").Count -ne 1 -or $root.Alerts -isnot [string] -or $root.Alerts -cne '' -or
   $root.SelectNodes("*[local-name()='Operations']").Count -gt 1 -or
   @($root.ChildNodes | Where-Object {$_.LocalName -cnotin @('Operations','Alerts') -or $_.NamespaceURI -cne $ns}).Count){
    throw 'Unexpected report structure or nonempty alerts.'
}
$items=@(foreach($op in $root.SelectNodes("*[local-name()='Operations']/*")){
    if($op.LocalName -cne 'Operation' -or $op.NamespaceURI -cne $ns -or !$op.HasChildNodes){throw 'Malformed operation.'}
    foreach($i in $op.ChildNodes){
        if($i.Name -cne 'Item' -or $i.NamespaceURI -cne $ns -or $i.HasChildNodes){throw 'Malformed report item.'}
        "$($op.GetAttribute('Name')) $($i.GetAttribute('Type')) $($i.GetAttribute('Value'))"
    }
})
$expected=@('Create SqlTable [portfolio].[SwingEntryTheses]', 'Create SqlIndex [portfolio].[SwingEntryTheses].[UX_SwingEntryTheses_Fill]',
    'Alter SqlView [dbo].[SwingPortfolioContextStage2]', 'Alter SqlProcedure [dbo].[SwingPortfolioContextCapture]')
$expected+=@('Selection','WatchItem','Replacement','Fill') | ForEach-Object {"Create SqlForeignKeyConstraint [portfolio].[FK_SwingEntryTheses_$_]"}
$expected+=@('Text','Replacement') | ForEach-Object {"Create SqlCheckConstraint [portfolio].[CK_SwingEntryTheses_$_]"}
if($items.Count -and (Compare-Object $expected $items -CaseSensitive)){throw "Not the complete reviewed ten-item upgrade: $ReportPath"}

# Pin every batch; DacFx can emit the six independent constraint definitions and trust checks in different orders.
$sql=(Get-Content -LiteralPath $ScriptPath -Raw).Replace("`r`n","`n")
$db=[regex]::Escape($DatabaseName)
$sql=$sql -creplace "(?m)^Deployment script for $db$",'Deployment script for TARGET'
$sql=$sql -creplace "(?m)^:setvar DatabaseName `"$db`"$",':setvar DatabaseName "TARGET"'
$sql=$sql -creplace "(?m)^:setvar DefaultFilePrefix `"$db`"`n",''
$sql=$sql -creplace '(?m)^:setvar Default(?:Data|Log)Path "[^"\r\n$]*"\n',''
$sql=$sql.Replace('/* Please run the below section of statements against the database name that the above [$(DatabaseName)] variable is assigned to. */'+"`n",'')
$pieces=@([regex]::Split($sql,'(?m)^GO[ \t]*$')|ForEach-Object {$_.Trim()}|Where-Object {$_ -and $_ -cne 'USE [$(DatabaseName)];'})
$canonical=@(for($j=0;$j -lt $pieces.Count;$j++){
    if($pieces[$j] -cmatch "^PRINT N'Creating (Foreign Key|Check Constraint) "){
        $pairs=@(while($j -lt $pieces.Count -and $pieces[$j] -cmatch "^PRINT N'Creating (Foreign Key|Check Constraint) "){
            "$($pieces[$j])`nGO`n$($pieces[$j+1])"
            $j+=2
        })
        [array]::Sort($pairs,[StringComparer]::Ordinal);$pairs;$j--
    } elseif($pieces[$j].StartsWith('ALTER TABLE [portfolio].[SwingEntryTheses] WITH CHECK CHECK CONSTRAINT ')){
        $lines=@($pieces[$j] -split "`n"|Where-Object {$_})
        [array]::Sort($lines,[StringComparer]::Ordinal); $lines -join "`n"
    } else {$pieces[$j]}
})
$sha=[Security.Cryptography.SHA256]::Create()
try {$hash=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($canonical -join "`nGO`n")))).Replace('-','')}
finally {$sha.Dispose()}
$approved=if($items.Count){'F71537B91B15DA222425244B56B4700E227F764E6E99657E4F8997FFD57D93AF'}else{'0C0D83E9E1E80F263A1579931933F762F6A7728EC311E3158C4E45F09E86E32B'}
if($hash -cne $approved){throw "Generated SQL differs from the reviewed DDL or no-op ($hash): $ScriptPath"}
Write-Host "Verified $($items.Count) operations, empty alerts and complete Swing thesis SQL."
