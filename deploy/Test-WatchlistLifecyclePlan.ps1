param([Parameter(Mandatory)][string]$ReportPath,
      [Parameter(Mandatory)][string]$ScriptPath,
      [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_]+$')][string]$DatabaseName)
$ErrorActionPreference = 'Stop'
$report = (Get-FileHash -LiteralPath $ReportPath -Algorithm SHA256).Hash
$upgrade = $report -ceq 'ED2051675A483267D4EAFB2B7A01AE2DE8CE35C8E25CA883C24F5AF51CD916FA'
if (!$upgrade -and $report -cne 'ED7FB903C9A72ACFC69017A4F9E9EC6C61623ECEEDAEF928CA38C68C7B315F37') {
    throw 'Report does not match the reviewed five operations with empty alerts or the exact no-op.'
}
$local = $DatabaseName -cmatch '^ME_WatchlistRehearsal_[a-f0-9]{32}$'
if (!$local -and $DatabaseName -cne 'MarketEdge') { throw 'Unexpected database name.' }
$sql = (Get-Content -LiteralPath $ScriptPath -Raw).Replace("`r`n","`n")
# Only the banner and the two database-specific sqlcmd settings vary by rehearsal name.
foreach ($prefix in @('Deployment script for ',':setvar DatabaseName "',':setvar DefaultFilePrefix "')) {
    $suffix = if ($prefix.StartsWith(':')) { '"' } else { '' }
    $line = $prefix + $DatabaseName + $suffix + "`n"
    if (!$sql.Contains($line)) { throw 'SQL target differs from the requested database.' }
    $sql = $sql.Replace($line, $prefix + 'TARGET' + $suffix + "`n")
}
$approved = if ($local) {
    if ($upgrade) { 'ACD2D93B12814F3F36127F2899A1633E4C99E636AEA2CCA102CE0850804CC8BF' }
    else { '852784D7C11D6F45E5CACFE369EACA98F356D19B43AB7C1B3BA06AE4FEBFFADE' }
} else {
    if ($upgrade) { 'B2255D256DA647AA6416A55C2F55AAC1DDE9D1510B8DA40F8403D028955B1166' }
    else { 'D644A49A1C57AB3A43C81E3BF78A68A349464AD4BDB0200623269EDB71BE3B61' }
}
$sha = [Security.Cryptography.SHA256]::Create()
try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($sql))).Replace('-','') }
finally { $sha.Dispose() }
if ($hash -cne $approved) { throw 'Complete generated SQL does not match the reviewed plan for this target.' }
Write-Host "Verified complete watchlist lifecycle SQL; five-operation upgrade: $upgrade."
