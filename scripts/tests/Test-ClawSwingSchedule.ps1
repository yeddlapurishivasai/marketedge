#requires -Version 7.5
$ErrorActionPreference = 'Stop'
$preview = Join-Path $PSScriptRoot '..\Get-ClawSwingSchedule.ps1'
$file = Join-Path ([IO.Path]::GetTempPath()) "claw-calendar-$([guid]::NewGuid().ToString('N')).json"
$id = [guid]::NewGuid()
$argsForPreview = @{ CalendarPath = $file; BoundPortfolioId = $id; Agent = 'us_swing'; AsOf = [DateTimeOffset]'2026-10-28T00:00:00Z' }
function Write-Calendar($market, $sessions) {
    @{portfolioId=$id; market=$market; sessions=$sessions} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $file
}
function Assert($condition, $message) { if (!$condition) { throw $message } }
try {
    Write-Calendar 'us' @(
        @{date='2026-10-30';open='2026-10-30T13:30:00Z';close='2026-10-30T20:00:00Z'},
        @{date='2026-11-02';open='2026-11-02T14:30:00Z';close='2026-11-02T21:00:00Z'},
        @{date='2026-11-27';open='2026-11-27T14:30:00Z';close='2026-11-27T18:00:00Z'}
    )
    $jobs = @(& $preview @argsForPreview)
    $forbidden=@{}+$argsForPreview
    $forbidden.Agent='us_swing_paired_interactive'
    $refused=$false
    try { & $preview @forbidden | Out-Null } catch { $refused=$_.Exception.Message -like '*not a scheduled agent*' }
    Assert $refused 'The paired-interactive agent must never be scheduled.'
    Assert ($jobs.Count -eq 9) 'Expected three jobs per supplied session and none on holidays or weekends.'
    $expectedUtc = @('2026-10-30T14:00:00Z','2026-10-30T19:30:00Z','2026-10-30T21:00:00Z',
        '2026-11-02T15:00:00Z','2026-11-02T20:30:00Z','2026-11-02T22:00:00Z',
        '2026-11-27T15:00:00Z','2026-11-27T17:30:00Z','2026-11-27T19:00:00Z')
    Assert (($jobs.AtUtc -join ',') -ceq ($expectedUtc -join ',')) 'US DST or half-day schedule is incorrect.'
    Assert ($jobs[7].LocalTime -ceq '2026-11-27 12:30 -05:00') 'Expected 12:30 ET before the US early close.'
    Assert ($jobs[7].WorkerLane -ceq 'executor' -and $jobs[8].WorkerLane -ceq 'planner') 'Expected distinct direct worker lanes.'
    Assert ($jobs[7].ExpiresAtUtc -ceq '2026-11-27T17:35:00Z' -and $jobs[8].Slot -ceq 'watchlist') 'Unexpected execution window.'
    Assert ($null -eq $jobs[7].ZeroClawArgs -and $null -eq $jobs[8].WatchlistLauncherArgs) 'No direct chat or bypass launcher may be generated.'
    $launcher = Get-Command (Join-Path $PSScriptRoot '..\Invoke-ClawWatchlist.ps1')
    $forceSet = @($launcher.ParameterSets | Where-Object { $_.Parameters.Name -contains 'Force' })
    Assert ($forceSet.Count -eq 1 -and $forceSet[0].Parameters.Name -notcontains 'ScheduledSession') 'Force must be a manual preview only.'
    try {
        & $launcher -Market us -Force -ScheduledSession '2026-11-27'
        throw 'Forced scheduled run was accepted.'
    } catch [System.Management.Automation.ParameterBindingException] {
        Assert ($_.FullyQualifiedErrorId -like 'AmbiguousParameterSet,*') 'Expected incompatible launcher parameter sets.'
    }
    Assert (!(Compare-Object ($jobs | ConvertTo-Json -Depth 5) ((& $preview @argsForPreview) | ConvertTo-Json -Depth 5))) 'Repeating preview changed the schedule.'
    $argsForPreview.AsOf = [DateTimeOffset]'2026-11-27T17:30:00Z'
    Assert (@(& $preview @argsForPreview).Count -eq 1) 'Missed slots must not be replayed as scheduled jobs.'
    $india = @{date='2026-11-30';open='2026-11-30T09:15:00+05:30';close='2026-11-30T15:30:00+05:30'}
    Write-Calendar 'india' @($india)
    $argsForPreview.Agent = 'india_swing'
    $jobs = @(& $preview @argsForPreview -WatchlistMinutesAfterClose 90)
    Assert (($jobs.LocalTime -join ',') -ceq '2026-11-30 09:45 +05:30,2026-11-30 15:00 +05:30,2026-11-30 17:00 +05:30') 'Incorrect India schedule.'
    Assert (($jobs.JobKey | Select-Object -Unique).Count -eq 3) 'Expected distinct slot keys.'
    $argsForPreview.BoundPortfolioId = [guid]::NewGuid()
    $mismatch = $false
    try { & $preview @argsForPreview | Out-Null } catch { $mismatch = $true }
    Assert $mismatch 'Accepted a mismatched portfolio binding.'
    $argsForPreview.BoundPortfolioId = $id
    Write-Calendar 'india' @($india, $india)
    $duplicate = $false
    try { & $preview @argsForPreview | Out-Null } catch { $duplicate = $true }
    Assert $duplicate 'Accepted a duplicate session.'
    Write-Calendar 'us' @()
    Assert (@(& $preview @argsForPreview).Count -eq 0) 'Invented jobs for a missing session.'
    'PASS: verified-session schedule, US DST and early close, India slots, stable keys, tool scope, no catch-up.'
} finally {
    Remove-Item -LiteralPath $file -ErrorAction SilentlyContinue
}
