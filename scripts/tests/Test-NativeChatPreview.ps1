#requires -Version 7.4
param([Parameter(Mandatory)][string]$CandidateBinary)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
if ($env:DOCKER_HOST -or (docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)) -cnotlike 'npipe:////./pipe/*') {throw 'Expected local Docker Desktop'}
$v='marketedge-chat-preview-test-'+[guid]::NewGuid().ToString('N')
$img='sha256:c11ecab7081dc8d9e6e94de93d67a476aadda92cd2155b450631e286829a2c39'
$safe=@('run','--rm','--pull','never','--network','none','--cap-drop','ALL','--security-opt','no-new-privileges')
$mount="type=volume,source=$v,target=/zeroclaw-data,volume-nocopy"
$p=(Resolve-Path "$PSScriptRoot\..\local-claw-swing\pilot.py").Path
$t=(Resolve-Path "$PSScriptRoot\test_native_chat_preview.py").Path
$a=(Resolve-Path "$PSScriptRoot\native_approval_probe.py").Path
$bin=(Resolve-Path -LiteralPath $CandidateBinary).Path
docker volume create $v | Out-Null
try {
    docker @safe --user 0:0 --cap-add CHOWN --mount $mount --entrypoint /marketedge-swing/python $img -IB -c 'import os;os.chown("/zeroclaw-data",65534,65534)'
    docker @safe --user 65534:65534 --mount $mount --mount "type=bind,source=$bin,target=/fixture/runner,readonly" `
        --mount "type=bind,source=$p,target=/fixture/pilot.py,readonly" --mount "type=bind,source=$t,target=/fixture/test.py,readonly" `
        --mount "type=bind,source=$a,target=/fixture/approval.py,readonly" --entrypoint /marketedge-swing/python $img -IB /fixture/test.py
} finally {docker volume rm $v | Out-Null}
