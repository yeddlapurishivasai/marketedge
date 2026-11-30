param([Parameter(Mandatory)][string]$ReportPath,[Parameter(Mandatory)][string]$ScriptPath,
      [Parameter(Mandatory)][string]$DatabaseName)
$ErrorActionPreference='Stop'
if ($DatabaseName -cne 'MarketEdge' -and $DatabaseName -cnotmatch '^ME_TelegramRehearsal_[a-f0-9]{32}$') {throw 'Unexpected target'}
$raw=(Get-Content $ReportPath -Raw).Trim()
$header='<?xml version="1.0" encoding="utf-8"?><DeploymentReport xmlns="http://schemas.microsoft.com/sqlserver/dac/DeployReport/2012/02"><Alerts />'
if($raw -ceq ($header+'</DeploymentReport>')){
    & (Join-Path $PSScriptRoot 'Test-SwingThesesPlan.ps1') $ReportPath $ScriptPath $DatabaseName
    return
}
$items=@()
foreach($name in 'SwingSchedules','SwingScheduleJobs','TelegramLinkChallenges','TelegramOutbox','TelegramOwnerBots','TelegramPortfolioTopics','WatchlistPromotionItems','WatchlistPromotions','WatchlistProposals'){
    $items+='<Item Value="[portfolio].['+$name+']" Type="SqlTable" />'
}
foreach($index in 'SwingScheduleJobs].[IX_SwingScheduleJobs_Latest','TelegramOutbox].[IX_TelegramOutbox_Claim','TelegramOutbox].[IX_TelegramOutbox_Summary','TelegramPortfolioTopics].[UX_TelegramPortfolioTopics_Destination','Portfolios].[UX_Portfolios_TelegramOwnerScope'){
    $items+='<Item Value="[portfolio].['+$index+']" Type="SqlIndex" />'
}
foreach($name in 'SwingSchedules_Portfolio','SwingScheduleJobs_Schedule','TelegramLinkChallenges_Portfolio','TelegramLinkChallenges_Bot','TelegramOutbox_Portfolio','TelegramOutbox_Bot','TelegramPortfolioTopics_Portfolio','TelegramPortfolioTopics_Bot','WatchlistPromotionItems_Promotion','WatchlistPromotionItems_Selection','WatchlistPromotions_Proposal','WatchlistProposals_Plan'){
    $items+='<Item Value="[portfolio].[FK_'+$name+']" Type="SqlForeignKeyConstraint" />'
}
foreach($name in 'SwingScheduleJobs_Slot','SwingScheduleJobs_Status','SwingSchedules_Delay','SwingSchedules_Version','TelegramLinkChallenges_Kind','TelegramOutbox_Destination','TelegramOutbox_Kind','TelegramOutbox_Sent','TelegramOutbox_Lease','TelegramOutbox_Status','TelegramOutbox_Message','TelegramOwnerBots_Values','TelegramPortfolioTopics_Route','WatchlistPromotions_Receipt','WatchlistProposals_Values'){
    $items+='<Item Value="[portfolio].[CK_'+$name+']" Type="SqlCheckConstraint" />'
}
foreach($item in $items){
    if([regex]::Matches($raw,[regex]::Escape($item)).Count -ne 1){throw "Missing or duplicate create: $item"}
    $raw=$raw.Replace($item,'')
}
if($raw -cne ($header+'<Operations><Operation Name="Create"></Operation></Operations></DeploymentReport>')){throw 'Unexpected alert, operation or report structure'}
$sql=(Get-Content $ScriptPath -Raw).Replace("`r`n","`n")
foreach($prefix in @('Deployment script for ',':setvar DatabaseName "',':setvar DefaultFilePrefix "')){
    $suffix=if($prefix.StartsWith(':')){'"'}else{''}
    $line=$prefix+$DatabaseName+$suffix+"`n"
    if(!$sql.Contains($line)){throw 'Script target mismatch'}
    $sql=$sql.Replace($line,$prefix+'TARGET'+$suffix+"`n")
}
# Independent FK/CHECK definitions and their trust checks may be ordered differently.
$pieces=@([regex]::Split($sql,'(?m)^GO[ \t]*$')|ForEach-Object {$_.Trim()}|Where-Object {$_})
$batches=@(for($i=0;$i -lt $pieces.Count;$i++){
    if($pieces[$i] -cmatch "^PRINT N'Creating (Foreign Key|Check Constraint) "){
        $pairs=@(while($i -lt $pieces.Count -and $pieces[$i] -cmatch "^PRINT N'Creating (Foreign Key|Check Constraint) "){
            "$($pieces[$i])`nGO`n$($pieces[$i+1])";$i+=2
        })
        [array]::Sort($pairs,[StringComparer]::Ordinal);$pairs;$i--
    }elseif($pieces[$i] -cmatch '^ALTER TABLE .* WITH CHECK CHECK CONSTRAINT '){
        $lines=@($pieces[$i] -split "`n"|Where-Object {$_})
        if($lines.Count -ne 27 -or @($lines|Where-Object {$_ -cnotmatch '^ALTER TABLE \[portfolio\]\.\[\w+\] WITH CHECK CHECK CONSTRAINT \[(?:FK|CK)_\w+\];$'}).Count){throw 'Unexpected validation batch'}
        [array]::Sort($lines,[StringComparer]::Ordinal);$lines -join "`n"
    }else{$pieces[$i]}
})
$sha=[Security.Cryptography.SHA256]::Create()
try{$hash=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($batches -join "`nGO`n")))).Replace('-','')}
finally{$sha.Dispose()}
$approved=if($DatabaseName -ceq 'MarketEdge'){'8BA357E7E58577C9C4C467A883D4C559BA614E076172D6899B586CD42196F551'}else{'08674F053FCB59D4C1657508B468BDFADB6D5087C53503C23AAF9FFC5792799C'}
if($hash -cne $approved){throw "Complete SQL differs from reviewed batches ($hash)."}
Write-Host 'Verified 41 additive report items, empty alerts and complete SQL.'
