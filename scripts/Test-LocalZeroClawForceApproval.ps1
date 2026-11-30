#requires -Version 7.4
<#
.SYNOPSIS
Exercises the pinned ZeroClaw dashboard's paired WebSocket approval flow offline.
.DESCRIPTION
Requires local pinned ZeroClaw and existing executor fixture images (Python + websockets).
Uses fake MCP and model endpoints, the repository's India skill, and disposable tmpfs;
never pulls an image, publishes a port, mounts a live volume, or needs model credentials.
#>
[CmdletBinding()]
param([string]$ExecutorImage = 'marketedge-claw-executor:local')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$endpoint = docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)
if ($env:DOCKER_HOST -or $endpoint -notmatch '^(npipe:////\./pipe/|unix:///)') { throw 'A local Docker context is required.' }
$pin = 'ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1'
$pythonImage = docker image inspect $ExecutorImage --format '{{.Id}}'
$tests = (Resolve-Path (Join-Path $PSScriptRoot '..\src\MarketEdge.Claw\tests\force-approval')).Path
$skill = (Resolve-Path (Join-Path $PSScriptRoot '..\src\MarketEdge.Claw\skills\india-swing-watchlist')).Path
$temp = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "zeroclaw-approval-$([Guid]::NewGuid().ToString('N'))")
try {
    $src = docker create --network none --pull never $pin
    try { docker cp "${src}:/usr/local/bin/zeroclaw" (Join-Path $temp.FullName 'zeroclaw') }
    finally { docker rm -v $src | Out-Null }
    docker run --rm --pull never --network none --cap-drop ALL --read-only --security-opt no-new-privileges `
        --user 65534:65534 -e HOME=/tmp -e ZEROCLAW_DATA_DIR=/tmp/data --tmpfs /tmp:rw,mode=1777 `
        --mount "type=bind,source=$($temp.FullName),target=/fixtures/bin,readonly" `
        --mount "type=bind,source=$tests,target=/fixtures/approval,readonly" `
        --mount "type=bind,source=$skill,target=/fixtures/skills/india-swing-watchlist,readonly" `
        --entrypoint /opt/marketedge/python/bin/python $pythonImage -IB /fixtures/approval/verify.py
} finally {
    Remove-Item -LiteralPath $temp.FullName -Recurse -Force
}
