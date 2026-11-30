#requires -Version 7.2
# Offline contract tests. Shadow BOTH external boundaries and copy the SUT beside a fake
# verifier: not even a broken/misconfigured verifier can reach a real worker from this test.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$fixture = Join-Path $PSScriptRoot ('.owner-fixture-' + [guid]::NewGuid())
$null = New-Item -ItemType Directory -Path $fixture
$sut = Join-Path $fixture 'Set-ClawPaperOwner.ps1'
$verifier = Join-Path $fixture 'Set-ClawPaperWorkers.ps1'
$reviewPath = Join-Path $fixture 'review.json'
$configFile = Join-Path $fixture 'config.json'
$india = '0cc8d4e0-b32f-4008-a30c-49e0920f3e62'
$us = 'e415ea48-a5ab-4759-a004-95be7bfe63c8'
$execOid = '432a1a10-971b-45eb-80a4-f7988894bc85'
$base = 'https://market-edge-dr-api-01.azurewebsites.net/api/portfolios'
$flags = @{canPlan=$false;canExecute=$true;canReadPositions=$false;canOpenPositions=$false;canClosePositions=$false;canUpdatePositions=$false}
$tests = 0

function Assert($Condition, [string]$Message) { if (!$Condition) { throw "TEST: $Message" } }
function Reset-Fixture([string]$Target = 'india') {
    $script:f = @{
        Target=$Target; Id=(@{india=$india;us=$us}[$Target]); AuthCalls=0
        Calls=[System.Collections.Generic.List[string]]::new(); Bodies=@(); VerifyError=$false
        Claims=@{tid='d526fa6e-1799-4b62-b774-984a64102a2d';oid='6d3713e2-24d1-4bca-bc0b-2b1b544383a9'
            aud='46dd4800-5daf-4625-a493-94607daeba42';scp='access_as_user';exp=([DateTimeOffset]::UtcNow.AddHours(1).ToUnixTimeSeconds())}
        Portfolio=@{id=(@{india=$india;us=$us}[$Target]);market=$Target;strategy='long_swing';archived=$false;revision=9}
        Schedule=@{enabled=$false;postCloseDelayMinutes=87;version=4;status='disabled';blockers=@()}
        Review=@{portfolioId=(@{india=$india;us=$us}[$Target]);principalId=$execOid;clientId='dae427e9-0df0-4733-ae6e-54e9bd5a1d16'
            portfolioRevision=9;rows=@();observedAt=[DateTimeOffset]::UtcNow.ToString('o')}
        SReads=0; PReads=0; ChangeOnRead=''; PutStatus=200; CliExit=0
    }
}
function az {
    Assert (($args -join ' ') -ceq 'account get-access-token --tenant d526fa6e-1799-4b62-b774-984a64102a2d --scope api://46dd4800-5daf-4625-a493-94607daeba42/access_as_user --query accessToken -o tsv --only-show-errors') 'Unexpected Azure CLI call'
    $f.AuthCalls++
    $global:LASTEXITCODE=$f.CliExit
    $b64=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($f.Claims|ConvertTo-Json -Compress))).TrimEnd('=').Replace('+','-').Replace('/','_')
    return "offline.$b64.fixture"
}
function Invoke-RestMethod {
    param($Uri,$Method,$Authentication,$Token,$Headers,$MaximumRedirection,$MaximumRetryCount,$TimeoutSec,$SkipHttpErrorCheck,$StatusCodeVariable,$ContentType,$Body)
    Assert ($Authentication -ceq 'Bearer' -and $Token -is [securestring] -and $MaximumRedirection -eq 0 -and $MaximumRetryCount -eq 0) 'Unsafe HTTP options'
    $url="$base/$($f.Id)"
    $f.Calls.Add("$Method $Uri")
    $status = 200
    $result = switch ("$Method $Uri") {
        "GET $url" {
            $f.PReads++
            if ($f.PReads -eq 2 -and $f.ChangeOnRead -eq 'portfolio') { $f.Portfolio.revision++ }
            @{portfolio=$f.Portfolio.Clone()}
        }
        "GET $url/schedule" {
            $f.SReads++
            if ($f.SReads -eq 2 -and $f.ChangeOnRead -eq 'version') { $f.Schedule.version++ }
            if ($f.SReads -eq 2 -and $f.ChangeOnRead -eq 'enabled') { $f.Schedule.enabled=$true }
            $f.Schedule.Clone()
        }
        "PUT $url/grants/$execOid" {
            Assert ($ContentType -eq 'application/json') 'Expected JSON grant'
            $f.Bodies+=@(($Body|ConvertFrom-Json -AsHashtable)); $status=204
        }
        "PUT $url/schedule" {
            Assert ($ContentType -eq 'application/json') 'Expected JSON schedule'
            $bodyMap=$Body|ConvertFrom-Json -AsHashtable
            $f.Bodies+=@($bodyMap); $status=$f.PutStatus
            if ($status -eq 200) { @{enabled=$bodyMap.enabled;postCloseDelayMinutes=$bodyMap.postCloseDelayMinutes;version=($bodyMap.version+1)} }
        }
        default { throw "TEST: Unexpected request: $Method $Uri" }
    }
    Set-Variable -Scope 1 -Name $StatusCodeVariable -Value $status -WhatIf:$false
    return $result
}
function Run-Owner([string]$Act, [hashtable]$Overrides=@{}) {
    $params=@{Action=$Act; Market=$f.Target; ConfirmPortfolioId=$f.Id; Confirm=$false}
    if ($Act -eq 'GrantExecutor') {
        $params.GrantReviewPath=$reviewPath; $params.ExclusiveGrantWindow=$true
        $f.Review | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $reviewPath
    } elseif ($Act -eq 'EnableSchedule') {
        $params.ConfigPath=$configFile; $params.OwnerChecksComplete=$true; $params.ControlPlaneChecksComplete=$true
    }
    foreach ($key in $Overrides.Keys) { $params[$key]=$Overrides[$key] }
    & $sut @params
}
function Reject([scriptblock]$Run, [string]$Pattern, [int]$Writes=0) {
    $errorText=$null
    try { $null = & $Run } catch { $errorText=$_.Exception.Message }
    Assert ($errorText -and $errorText -like "*$Pattern*") "Expected '$Pattern'; got '$errorText'"
    Assert (@($f.Calls | Where-Object { $_ -like 'PUT *' }).Count -eq $Writes) 'Unexpected number of writes'
    $script:tests++
}

try {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '..\Set-ClawPaperOwner.ps1') -Destination $sut
    '{}' | Set-Content -LiteralPath $configFile
    @'
param($Action,$Market,$ConfigPath)
if ($Action -cne 'Verify' -or $Market -cne $f.Target -or $ConfigPath -cne $configFile) { throw 'Incorrect verifier invocation' }
$f.Calls.Add('Verify both')
if ($f.VerifyError) { throw 'Missing/stale/failed lane smoke' }
'@ | Set-Content -LiteralPath $verifier

    Reset-Fixture
    $inspect=& $sut
    Assert (!$inspect.Enabled -and $inspect.PortfolioId -eq $india -and $f.Calls.Count -eq 2 -and !$f.Bodies.Count) 'Default not read-only India inspect'
    $tests++
    Reset-Fixture us
    $manual=& $sut -Action BrowserSteps -Market us
    Assert ($manual.Contains("$base/$us/grants/$execOid") -and $manual.Contains("PUT $base/$us/schedule") -and $manual.Contains('-Action Verify -Market us') -and !$f.AuthCalls -and !$f.Calls.Count) 'Offline browser contract'
    $tests++
    Reject { Run-Owner GrantExecutor @{Market='all'} } 'ValidateSet'
    Reject { Run-Owner GrantExecutor @{ConfirmPortfolioId=$india} } 'repeat its pinned ID'
    Reject { Run-Owner GrantExecutor @{ExclusiveGrantWindow=$false} } 'upsert'
    Reject { Run-Owner GrantExecutor @{GrantReviewPath=''} } 'upsert'
    Reject { Run-Owner EnableSchedule @{OwnerChecksComplete=$false} } 'Enable requires'
    Reject { Run-Owner EnableSchedule @{ControlPlaneChecksComplete=$false} } 'Enable requires'
    Reject { Run-Owner EnableSchedule @{ConfigPath=''} } 'Enable requires'
    Assert (!$f.AuthCalls) 'Unconfirmed action reached authentication'

    foreach ($bad in @(@('tid',$india),@('oid',$execOid),@('aud','other'),@('scp','other_access_as_user'),@('idtyp','app'),@('exp',0))) {
        Reset-Fixture; $f.Claims[$bad[0]]=$bad[1]
        Reject { Run-Owner GrantExecutor } 'delegated MarketEdge owner'
        Assert (!$f.Calls.Count) 'Sent wrong token'
    }
    Reset-Fixture; $f.CliExit=1
    Reject { Run-Owner GrantExecutor } 'BrowserSteps'
    foreach ($bad in @(@('id',$us),@('market','us'),@('strategy','long_intraday'),@('archived',$true),@('archived','false'),@('revision',0))) {
        Reset-Fixture; $f.Portfolio[$bad[0]]=$bad[1]
        Reject { Run-Owner GrantExecutor } 'pinned active owner portfolio'
    }
    foreach ($key in $flags.Keys) {
        Reset-Fixture; $row=$flags.Clone(); $row[$key]=!$row[$key]; $f.Review.rows=@($row)
        Reject { Run-Owner GrantExecutor } 'Conflicting executor grant'
    }
    Reset-Fixture; $f.Review.principalId='dae427e9-0df0-4733-ae6e-54e9bd5a1d16'
    Reject { Run-Owner GrantExecutor } 'mismatched grant review'
    Reset-Fixture; $f.Review.portfolioId=$us
    Reject { Run-Owner GrantExecutor } 'mismatched grant review'
    Reset-Fixture; $f.Review.portfolioRevision=8
    Reject { Run-Owner GrantExecutor } 'stale'
    Reset-Fixture; $f.Review.observedAt=[DateTimeOffset]::UtcNow.AddMinutes(-6).ToString('o')
    Reject { Run-Owner GrantExecutor } 'stale'
    Reset-Fixture; $f.Review.clientId='31a501e5-2ddd-4fba-ad6c-6ca63d5587cc'
    Reject { Run-Owner GrantExecutor } 'mismatched grant review'
    Reset-Fixture; $f.Review.rows=$null
    Reject { Run-Owner GrantExecutor } 'Ambiguous'
    Reset-Fixture; $f.ChangeOnRead='portfolio'
    Reject { Run-Owner GrantExecutor } 'preconditions changed'
    Reset-Fixture; $f.Schedule.enabled=$true
    Reject { Run-Owner GrantExecutor } 'must be off'
    Reset-Fixture; $f.ChangeOnRead='enabled'
    Reject { Run-Owner GrantExecutor } 'preconditions changed'
    Reset-Fixture; $f.Review.rows=@($flags)
    $null=Run-Owner GrantExecutor
    Assert (!$f.Bodies.Count) 'Replaced existing exact grant'
    $tests++
    foreach ($target in 'india','us') {
        Reset-Fixture $target
        $null=Run-Owner GrantExecutor
        Assert ($f.Bodies.Count -eq 1 -and $f.Calls[-1] -ceq "PUT $base/$($f.Id)/grants/$execOid" -and $f.Bodies[0].Count -eq 6) 'Expected one scoped grant only'
        foreach ($key in $flags.Keys) { Assert ($f.Bodies[0][$key] -is [bool] -and $f.Bodies[0][$key] -eq $flags[$key]) "Wrong $key" }
        $tests++
    }
    Reset-Fixture; $null=Run-Owner EnableSchedule @{WhatIf=$true}
    Assert (!$f.Bodies.Count -and $f.Calls -notcontains 'Verify both') 'WhatIf acted'
    $tests++
    Reset-Fixture; $f.VerifyError=$true
    Reject { Run-Owner EnableSchedule } 'Missing/stale/failed lane smoke'
    Reset-Fixture
    Reject { Run-Owner EnableSchedule @{ConfigPath=(Join-Path $fixture 'missing')} } 'verifier and reviewed worker config'
    Reset-Fixture; $f.Schedule.enabled='false'
    Reject { Run-Owner EnableSchedule } 'Invalid owner schedule'
    Reset-Fixture; $f.ChangeOnRead='version'
    Reject { Run-Owner EnableSchedule } 'changed since review'
    Reset-Fixture; $f.PutStatus=409
    Reject { Run-Owner EnableSchedule } 'HTTP 409' 1
    foreach ($act in 'EnableSchedule','DisableSchedule') {
        Reset-Fixture us; $enabled=$act -eq 'EnableSchedule'; $f.Schedule.enabled=!$enabled
        $saved=Run-Owner $act
        $path="$base/$us"
        $calls=@("GET $path","GET $path/schedule")
        if ($enabled) { $calls+='Verify both' }
        $calls+=@("GET $path","GET $path/schedule","PUT $path/schedule")
        Assert (($f.Calls -join ';') -ceq ($calls -join ';')) "Incorrect $act workflow"
        $body=$f.Bodies[0]
        Assert ($body.Count -eq 3 -and $body.enabled -is [bool] -and $body.enabled -eq $enabled -and $body.version -eq 4 -and $body.postCloseDelayMinutes -eq 87 -and $saved.Version -eq 5) 'Not exact schedule CAS'
        $tests++
        Reset-Fixture; $f.Schedule.enabled=$enabled; $null=Run-Owner $act
        Assert (!$f.Bodies.Count) 'Needless schedule PUT'
        $tests++
    }
    Remove-Item -LiteralPath $verifier
    Reset-Fixture
    Reject { Run-Owner EnableSchedule } 'verifier and reviewed worker config'
    "PASS: $tests offline owner contract cases; no cloud requests."
} finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
