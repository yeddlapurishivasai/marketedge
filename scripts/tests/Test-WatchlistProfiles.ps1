#requires -Version 7.4
param([Parameter(Mandatory)][string]$PlannerImage,
      [string]$FixtureImage='marketedge-swing-gateway-bundle:force-preview-stage')
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
if ($env:DOCKER_HOST -or (docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)) -cnotlike 'npipe:////./pipe/*') {throw 'Expected local Docker Desktop'}
$repo=Split-Path (Split-Path $PSScriptRoot)
$work=New-Item -ItemType Directory -Force (Join-Path $repo ("artifacts\offline-watchlist-profiles-"+[guid]::NewGuid().ToString('N')))
$candidate=docker image inspect --format '{{.Id}}' $PlannerImage
$fixture=docker image inspect --format '{{.Id}}' $FixtureImage
$common=@('run','--rm','--pull','never','--network','none','--read-only','--cap-drop','ALL','--security-opt','no-new-privileges','--user','65534:65534')
try {
    $src=docker create --pull never --network none $candidate
    try { docker cp "${src}:/usr/local/bin/marketedge-swing-shadow" "$work\runner" }
    finally { docker rm -v $src | Out-Null }
    $mounts=@()
    foreach($pair in @(@("$work\runner",'runner'),@("$PSScriptRoot\native_watchlist_profile_probe.py",'probe.py'),
            @("$PSScriptRoot\native_approval_probe.py",'native_approval_probe.py'),@("$PSScriptRoot\..\local-claw-swing\pilot.py",'pilot.py'),
            @("$PSScriptRoot\..\local-claw-swing\watchlist_profile.py",'watchlist_profile.py'))){
        $p=(Resolve-Path -LiteralPath $pair[0]).Path
        $mounts+=@('--mount',"type=bind,source=$p,target=/fixture/$($pair[1]),readonly")
    }
    $version=docker @common --tmpfs /zeroclaw-data:rw,mode=1777 $fixture --version
    if ($version -notmatch '^zeroclaw 0\.9\.0 \(6c78ba5\)'){throw 'Expected pinned ZeroClaw v0.9.0 (6c78ba5)'}
    docker @common --tmpfs /zeroclaw-data:rw,mode=1777 @mounts --entrypoint /marketedge-swing/python $fixture -IB /fixture/probe.py
} finally {Remove-Item -LiteralPath $work -Recurse -Force}
