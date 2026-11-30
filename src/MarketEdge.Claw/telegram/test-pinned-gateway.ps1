#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$endpoint = docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)
if ($env:DOCKER_HOST -or $endpoint -notmatch '^(npipe:////\./pipe/|unix:///)') {
    throw 'A local Docker context is required.'
}
$pin = 'ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1'
$pythonImage = docker image inspect marketedge-claw-executor:local --format '{{.Id}}'
$base = Split-Path -Parent $PSScriptRoot
$fixture = Join-Path $base 'tests\force-approval'
$binary = New-Item -ItemType Directory -Force (Join-Path $base "target\telegram-pin-$([guid]::NewGuid().ToString('N'))")
try {
    $src = docker create --network none --pull never $pin
    try { docker cp "${src}:/usr/local/bin/zeroclaw" (Join-Path $binary.FullName 'zeroclaw') }
    finally { docker rm -v $src | Out-Null }
    docker run --rm --pull never --network none --cap-drop ALL --read-only --security-opt no-new-privileges `
        --user 65534:65534 -e TMPDIR=/isolated --tmpfs /isolated:rw,mode=1777 -w /isolated `
        --mount "type=bind,source=$($binary.FullName),target=/fixtures/bin,readonly" `
        --mount "type=bind,source=$fixture,target=/fixtures/approval,readonly" `
        --mount "type=bind,source=$PSScriptRoot,target=/fixtures/telegram,readonly" `
        --entrypoint /opt/marketedge/python/bin/python $pythonImage -IB /fixtures/telegram/verify_gateway.py
} finally {
    Remove-Item -LiteralPath $binary.FullName -Recurse -Force
}
