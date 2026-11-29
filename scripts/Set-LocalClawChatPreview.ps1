#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Preflight','Release','Rollback')][string]$Mode='Preflight',
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$ManifestSha256,
    [switch]$ParentVerifiedGo
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
Set-StrictMode -Version Latest
if ($Mode -ne 'Preflight' -and !$ParentVerifiedGo) {throw 'Explicit parent GO for chat-preview is required.'}
$root=(Split-Path $PSScriptRoot)
$manifest="$root\artifacts\claw-chat-preview\release.json"
if ((Get-FileHash $manifest).Hash -ne $ManifestSha256) {throw 'Unreviewed chat-preview manifest.'}
$r=Get-Content $manifest -Raw | ConvertFrom-Json -AsHashtable
if ((Get-FileHash $PSCommandPath).Hash -ne $r.switch) {throw 'Cutover script changed; re-stage.'}
if ($Mode -ne 'Rollback') {
    foreach ($skill in 'india-swing-watchlist','us-swing-watchlist','long-swing-planner') {
        if ((Get-FileHash "$root\src\MarketEdge.Claw\skills\$skill\SKILL.md").Hash -ne $r.frozenSkills[$skill].sha256) {throw "Frozen skill changed: $skill."}
    }
}
$pilot=(Resolve-Path "$root\artifacts\claw-chat-preview\pilot.py").Path
if ((Get-FileHash $pilot).Hash -ne $r.pilot -or $r.image -cnotmatch '^sha256:[0-9a-f]{64}$') {throw 'Unexpected staged helper.'}
if ($env:DOCKER_HOST -or (docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)) -cnotlike 'npipe:////./pipe/*') {throw 'Select local Docker Desktop.'}
if ((docker image inspect --format '{{.Id}}' $r.image) -cne $r.image) {throw 'Missing pinned payload image.'}
$id=$r.gateway
$v='marketedge-zeroclaw-gateway-data'
$z='/zeroclaw-data/.zeroclaw'
$py='python@sha256:191083cdf6c7bda8c76158983163ead5d5cf7b77cf3033e805bb0f5296f51b4b'
$safe=@('run','--rm','--pull','never','--network','none','--read-only','--cap-drop','ALL','--security-opt','no-new-privileges')
$shared="type=volume,source=$v,volume-subpath=.zeroclaw/shared,target=/dest,volume-nocopy"
function Running {
    $c=@(docker inspect --type container marketedge-zeroclaw-gateway | ConvertFrom-Json)[0]
    $b=$c.HostConfig.PortBindings
    if ($c.Id -cne $id -or $c.Image -cne 'sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1' -or
        ($c.Config.Cmd -join ' ') -cne 'gateway start' -or $c.Config.User -cne '65534:65534' -or $c.HostConfig.Privileged -or
        @($b.PSObject.Properties).Count -ne 1 -or @($b.'42617/tcp').Count -ne 1 -or $b.'42617/tcp'[0].HostIp -cne '127.0.0.1' -or
        $b.'42617/tcp'[0].HostPort -cne '42617' -or $c.Mounts.Count -ne 1 -or $c.Mounts[0].Type -cne 'volume' -or
        $c.Mounts[0].Name -cne $v -or $c.Mounts[0].Destination -cne '/zeroclaw-data' -or
        $c.Config.Env -cnotcontains 'ZEROCLAW_gateway__require_pairing=true' -or $c.Config.Env -cnotcontains 'ZEROCLAW_scheduler__enabled=false') {throw 'Unexpected pilot.'}
    $c.State.Running
}
function CheckFiles($side) {
    $code=@'
import hashlib,json,pathlib,stat,sys
m=json.loads(pathlib.Path('/cutover/manifest.json').read_text());r=pathlib.Path('/dest')
for k,v in m.items():
 p=r/k;a=p.lstat();assert p.resolve(strict=True)==p and a.st_nlink==1 and stat.S_ISREG(a.st_mode) and a.st_uid==a.st_gid==0
 assert stat.S_IMODE(a.st_mode)==(0o644 if '/' in k else 0o755)
 h=hashlib.sha256(p.read_bytes()).hexdigest();assert h in (v.values() if sys.argv[1]=='known' else [v[sys.argv[1]]])
'@
    $code | docker @safe -i --mount "$shared,readonly" --entrypoint python $r.image -IB - $side
}
function Config($op) {
    $mutating=$op -in 'preview-apply','preview-rollback'
    if ($mutating -and (Running)) {throw 'Refusing running-gateway config write.'}
    $mount="type=volume,source=$v,volume-subpath=.zeroclaw,target=$z,volume-nocopy"
    if (!$mutating) {$mount+=',readonly'}
    $out=@(docker @safe --user 65534:65534 --mount $mount --mount "type=bind,source=$pilot,target=/inspect.py,readonly" $py python -IB /inspect.py $op)
    if ($op -eq 'verify') {
        $state=$out -join '' | ConvertFrom-Json -AsHashtable
        foreach($m in 'india','us') {if ($state[$m].bound -or $state[$m].chat_preview -ne ($script:side -eq 'release')) {throw 'Unexpected child scope.'}}
    }
}
function History {
    $code=@'
import hashlib,json,pathlib,sqlite3
p=pathlib.Path('/history');uri='file:/history/sessions.db?mode=ro'
if not (p/'sessions.db-wal').exists() and not (p/'sessions.db-shm').exists():uri+='&immutable=1'
c=sqlite3.connect(uri,uri=True);c.execute('begin');h=hashlib.sha256()
assert {r[0] for r in c.execute("select distinct agent_alias from session_metadata")} >= {'india_swing','us_swing'}
for sql in ('select id,session_key,role,content,created_at from sessions order by id','select session_key,agent_alias,message_count from session_metadata order by session_key'):
 for row in c.execute(sql):h.update((json.dumps(row)+'\n').encode())
print(h.hexdigest())
'@
    $code | docker @safe -i --user 65534:65534 --mount "type=volume,source=$v,volume-subpath=.zeroclaw/data/sessions,target=/history,volume-nocopy,readonly" $py python -IB -
}
function Health($side) {
    for ($i=0;$i -lt 20;$i++) {try {$h=Invoke-RestMethod 'http://127.0.0.1:42617/health' -NoProxy -MaximumRedirection 0 -TimeoutSec 2;break}
        catch {if($i -eq 19){throw 'Gateway unavailable.'}; Start-Sleep 1}}
    if($h.status -cne 'ok' -or $h.paired -ne $true -or $h.require_pairing -ne $true -or (docker exec $id zeroclaw config get scheduler.enabled) -cne 'false'){throw 'Gateway health/pairing/scheduler changed.'}
    foreach($m in 'india','us'){
        $list=@(docker exec $id zeroclaw skills list --agent "${m}_swing")
        $version=if ($side -eq 'release'){'0\.5\.0'}else{'0\.4\.1'}
        if(!($list -cmatch "^\s+$m-swing-watchlist\s+v$version\s")){throw 'Wrong loaded market skill.'}
        if($side -eq 'release'){
            $asked=@(docker exec $id zeroclaw config get "risk_profiles.marketedge_${m}_paper.always_ask" | ConvertFrom-Json)
            $tool="marketedge_${m}_paper__paper_force_watchlist_preview"
            $auto=@(docker exec $id zeroclaw config get "risk_profiles.marketedge_${m}_paper.auto_approve" | ConvertFrom-Json)
            if (@($asked | Where-Object {$_ -ceq $tool}).Count -ne 1 -or $auto -ccontains $tool -or $auto -ccontains '*'){throw 'Native approval policy mismatch.'}
        }
    }
}
function Change($target) {
    if (Running) {throw 'Refusing running-gateway payload write.'}
    if ($target -eq 'rollback'){Config 'preview-rollback'}
    docker @safe --cap-add DAC_OVERRIDE --mount $shared $r.image $target | Out-Host
    if ($target -eq 'release'){Config 'preview-apply'}
    CheckFiles $target
    $script:side=$target
    Config 'verify' # Synthetic catalog only, no credential load and no tools/call.
}
$lock=[Threading.Mutex]::new($false,"Local\MarketEdge-Claw-Budget-Switch-$($id.Substring(0,12))")
$held=$false
try {
    try {$held=$lock.WaitOne(0)}catch [Threading.AbandonedMutexException]{$held=$true}
    if(!$held){throw 'Another pilot cutover is in progress.'}
    $running=Running
    if(!$running -and $Mode -ne 'Rollback'){throw 'Expected running gateway.'}
    $before=History
    if ($Mode -ne 'Rollback') {
        Health 'rollback'; CheckFiles 'rollback'; Config 'preview-preflight'
        if ((Get-FileHash "$PSScriptRoot\local-claw-swing\pilot.py").Hash -ne $r.pilot){throw 'Policy helper source changed; re-stage.'}
    } else {CheckFiles 'known'}
    if($Mode -eq 'Preflight'){
        docker run --rm --pull never --network none --cap-drop ALL --security-opt no-new-privileges $r.image rehearse | Out-Host
        if ((History) -cne $before){throw 'History changed during preflight.'}
        Write-Host 'Preflight OK: both planner-only, scheduler off, paired; no live writes.'
        return
    }
    if($running){docker stop $id | Out-Null}
    try {
        if ((History) -cne $before){throw 'Pilot was not quiescent.'}
        $target=$Mode.ToLowerInvariant()
        Change $target
        docker start $id | Out-Null
        Health $target
        if ((History) -cne $before){throw 'History changed during cutover.'}
    } catch {
        if($Mode -eq 'Release'){
            if(Running){docker stop $id | Out-Null}
            Change 'rollback'; docker start $id | Out-Null; Health 'rollback'
        }
        throw
    }
    Write-Host "$Mode verified; pairing/history intact, scheduler off, no preview run."
} finally {if($held){$lock.ReleaseMutex()};$lock.Dispose()}
