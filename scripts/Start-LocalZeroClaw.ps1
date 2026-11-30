[CmdletBinding()]
param([switch]$Gateway)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$image = 'ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1'

if ($Gateway) {
    $name = 'marketedge-zeroclaw-gateway'
    $address = 'http://127.0.0.1:42617'
    $settings = [ordered]@{
        ZEROCLAW_gateway__host              = '0.0.0.0'
        ZEROCLAW_gateway__port              = '42617'
        ZEROCLAW_gateway__allow_public_bind = 'true'
        ZEROCLAW_gateway__require_pairing   = 'true'
        ZEROCLAW_gateway__allow_remote_admin = 'false'
        ZEROCLAW_gateway__allow_self_upgrade = 'false'
        ZEROCLAW_gateway__check_updates     = 'false'
        ZEROCLAW_scheduler__enabled         = 'false'
    }
    if (@(docker ps -a --filter "name=^/$name$" --format '{{.Names}}') -contains $name) {
        $container = docker inspect $name | ConvertFrom-Json
        $bindings = $container.HostConfig.PortBindings.PSObject.Properties
        $port = $container.HostConfig.PortBindings.'42617/tcp'
        if ($container.Config.Image -ne $image -or @($bindings).Count -ne 1 -or @($port).Count -ne 1 `
            -or $port.HostIp -ne '127.0.0.1' -or $port.HostPort -ne '42617' `
            -or ($container.Config.Cmd -join ' ') -ne 'gateway start') {
            throw "Existing $name does not match the pinned, loopback-only gateway. It was left unchanged."
        }
        foreach ($setting in $settings.GetEnumerator()) {
            if ($container.Config.Env -cnotcontains "$($setting.Key)=$($setting.Value)") {
                throw "Existing $name has different gateway settings. It was left unchanged."
            }
        }
        if (-not $container.State.Running) { docker start $name | Out-Null }
    } else {
        $envArgs = foreach ($setting in $settings.GetEnumerator()) { '--env'; "$($setting.Key)=$($setting.Value)" }
        docker run -d --name $name --restart unless-stopped --network bridge --cap-drop ALL `
            --security-opt no-new-privileges --publish '127.0.0.1:42617:42617' `
            --mount type=volume,source=marketedge-zeroclaw-gateway-data,target=/zeroclaw-data `
            @envArgs $image gateway start | Out-Null
    }

    $healthy = $false
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        try {
            $health = Invoke-WebRequest "$address/health" -TimeoutSec 2 -SkipHttpErrorCheck
            if ($health.StatusCode -eq 200) { $healthy = $true; break }
        } catch [System.Net.Http.HttpRequestException], [System.Threading.Tasks.TaskCanceledException] {
            if ($attempt -eq 11) { throw }
        }
        Start-Sleep -Seconds 1
    }
    if (-not $healthy) { throw "Gateway did not respond at $address." }
    Write-Host "Local ZeroClaw gateway: $address (pairing required; scheduler disabled)."
    return
}

$name = 'marketedge-zeroclaw'
$instances = @(docker ps -a --filter "name=^/$name$" --format '{{.Names}}')
if ($instances -contains $name) {
    $current = docker inspect $name --format '{{.Config.Image}} {{.HostConfig.NetworkMode}}'
    if ($current -ne "$image none") {
        throw "The existing $name container is not the expected pinned, network-isolated instance. It was left unchanged."
    }
    if ((docker inspect $name --format '{{.State.Running}}') -ne 'true') {
        docker start $name | Out-Null
    }
}
else {
    docker run -d --name $name --restart unless-stopped --network none --cap-drop ALL `
        --security-opt no-new-privileges `
        --mount type=volume,source=marketedge-zeroclaw-data,target=/zeroclaw-data $image | Out-Null
}

docker exec $name zeroclaw --version
docker exec $name zeroclaw status --format=exit-code
Write-Host "$name is running in standby without network access or published ports."
