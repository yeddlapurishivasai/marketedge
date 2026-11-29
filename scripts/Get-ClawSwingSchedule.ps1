#requires -Version 7.5
<#
.SYNOPSIS
Preview one-shot Claw jobs from a portfolio's verified MarketEdge calendar. Does not install or run jobs.
.EXAMPLE
.\scripts\Get-ClawSwingSchedule.ps1 -CalendarPath .\verified-india.json -BoundPortfolioId $id -Agent india_swing |
    Format-Table Session,Skill,Slot,LocalTime
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CalendarPath,
    [Parameter(Mandatory)][guid]$BoundPortfolioId,
    [Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9_]{0,63}$')][string]$Agent,
    [ValidatePattern('^[a-z][a-z0-9_]{0,63}$')][string]$PlannerServer,
    [ValidatePattern('^[a-z][a-z0-9_]{0,63}$')][string]$SwingServer,
    [ValidateRange(1, 360)][int]$WatchlistMinutesAfterClose = 60,
    [DateTimeOffset]$AsOf = [DateTimeOffset]::UtcNow
)
$ErrorActionPreference = 'Stop'
$calendar = Get-Content -LiteralPath $CalendarPath -Raw | ConvertFrom-Json -AsHashtable -DateKind String
$portfolioId = [guid]$calendar.portfolioId
if ($portfolioId -eq [guid]::Empty -or $portfolioId -ne $BoundPortfolioId -or $calendar.market -cnotin @('india', 'us') -or
    $calendar.sessions -isnot [array] -or $calendar.sessions.Count -gt 62) {
    throw 'Expected a portfolio-bound India or US calendar from GET /agent/calendar.'
}
$market = $calendar.market
if (!$PlannerServer) { $PlannerServer = "marketedge_${market}_paper" }
if (!$SwingServer) { $SwingServer = "marketedge_${market}_swing" }
$tz = [TimeZoneInfo]::FindSystemTimeZoneById($(if ($market -ceq 'india') { 'Asia/Kolkata' } else { 'America/New_York' }))
$seen = [Collections.Generic.HashSet[string]]::new()
$jobs = foreach ($session in $calendar.sessions) {
    $date = [DateOnly]::ParseExact($session.date, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    if (!$seen.Add($session.date)) { throw "Duplicate $market session: $date." }
    if ($session.open -notmatch '(Z|[+-]\d\d:\d\d)$' -or $session.close -notmatch '(Z|[+-]\d\d:\d\d)$') {
        throw "Expected explicit UTC offsets for $market $date."
    }
    $open = [DateTimeOffset]::Parse($session.open, [Globalization.CultureInfo]::InvariantCulture)
    $close = [DateTimeOffset]::Parse($session.close, [Globalization.CultureInfo]::InvariantCulture)
    if (($close - $open).TotalMinutes -lt 65 -or ($close - $open).TotalHours -gt 12 -or
        [DateOnly]::FromDateTime([TimeZoneInfo]::ConvertTime($open, $tz).DateTime) -ne $date -or
        [DateOnly]::FromDateTime([TimeZoneInfo]::ConvertTime($close, $tz).DateTime) -ne $date) {
        throw "Invalid verified session bounds for $market $date."
    }
    foreach ($slot in @('morning', 'afternoon', 'postclose')) {
        $at = switch ($slot) {
            morning   { $open.AddMinutes(30) }
            afternoon { $close.AddMinutes(-30) }
            postclose { $close.AddMinutes($WatchlistMinutesAfterClose) }
        }
        if ($at -le $AsOf) { continue } # Never catch up a missed trading slot.
        if ($slot -ceq 'postclose') {
            if ([DateOnly]::FromDateTime([TimeZoneInfo]::ConvertTime($at, $tz).DateTime) -ne $date) {
                throw "Watchlist delay would run after midnight for $market $date; choose a shorter post-close delay."
            }
            $skill = 'watchlist'
            $tools = @("${PlannerServer}__paper_get_context", "${PlannerServer}__paper_submit_plan")
            $guard = [ordered]@{mode='scheduled'; expectedSession=$session.date}
            $prompt = "Run the $market watchlist skill. Call $($tools[0]) with $($guard | ConvertTo-Json -Compress). Return an accepted plan immediately if present; otherwise submit only the validated selection. Stop if the session guard fails; never retry as manual."
        } else {
            $skill = 'swing'
            $tools = @("${SwingServer}__paper_run_swing")
            $guard = [ordered]@{mode='scheduled'; expectedSession=$session.date; expectedSlot=$slot}
            $prompt = "Run the $market Swing action skill. Call $($tools[0]) with $($guard | ConvertTo-Json -Compress). Return its action receipt. Stop if the session or slot guard fails; never retry as manual."
        }
        $utc = $at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        $arguments = @('cron', 'add-at', '--agent', $Agent, '--prompt', '--uses-memory', 'false')
        foreach ($tool in $tools) { $arguments += @('--allowed-tool', $tool) }
        [pscustomobject]@{
            JobKey = "$($portfolioId.ToString('D'))/$($session.date)/$slot"
            Session = $session.date; Skill = $skill; Slot = $slot
            LocalTime = [TimeZoneInfo]::ConvertTime($at, $tz).ToString('yyyy-MM-dd HH:mm zzz')
            AtUtc = $utc; Agent = $Agent; AllowedTools = $tools
            ZeroClawArgs = $arguments + @($utc, $prompt)
        }
    }
}
$jobs | Where-Object { $null -ne $_ } | Sort-Object AtUtc
