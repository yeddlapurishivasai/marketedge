#requires -Version 7.4
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$test='mec-test-'+[guid]::NewGuid().ToString('N')
$origin='https://mec.fixture.centralindia.azurecontainerapps.io'
$gateway=$null
$edge=$null
try {
    docker build --target gateway --quiet -t "${test}:gateway" $PSScriptRoot
    docker build --target edge --quiet -t "${test}:edge" $PSScriptRoot
    $gateway=docker run --rm -d --network none -e "MEC_ORIGIN=$origin" -e MEC_FOUNDRY_KEY=fixture `
        -e MEC_FOUNDRY_BASE_URL=http://127.0.0.1:19005/openai/v1 "${test}:gateway"
    $edge=docker run --rm -d --network "container:$gateway" -e "MEC_ORIGIN=$origin" `
        -e MEC_OWNER=11111111-1111-1111-1111-111111111111 -e MEC_TENANT=22222222-2222-2222-2222-222222222222 "${test}:edge"
    docker exec $gateway node openclaw.mjs config validate
    docker exec $gateway node --check /home/node/mec-probe
    Get-Content -LiteralPath "$PSScriptRoot\probe.test.cjs" -Raw | docker run --rm -i --network none --entrypoint node "${test}:gateway" -
    docker exec $gateway node openclaw.mjs secrets audit --check
    docker exec $gateway node -e "const wait=async()=>{for(let i=0;i<75;i++){if((await fetch('http://127.0.0.1:8081/readyz')).ok)return;await new Promise(r=>setTimeout(r,1000))}throw Error('Gateway not ready')};wait()"
    $model=docker exec $gateway node openclaw.mjs models status --json | ConvertFrom-Json
    if ($model.resolvedDefault -cne 'microsoft-foundry/gpt-6-sol' -or $model.fallbacks.Count -or
        ($model.allowed -join ',') -cne 'microsoft-foundry/gpt-6-sol,microsoft-foundry/gpt-6.3-astra') { throw 'Unexpected model policy' }
    $mcp=docker exec $gateway node openclaw.mjs mcp status --json | ConvertFrom-Json
    if ($mcp.servers.Count -ne 1 -or $mcp.servers[0].name -ne 'thewrap' -or $mcp.servers[0].auth -ne 'oauth' -or
        $mcp.servers[0].transport -ne 'streamable-http') { throw 'Unexpected MCP configuration' }
    Get-Content -LiteralPath "$PSScriptRoot\gateway.test.cjs" -Raw | docker exec -i $gateway node -
} finally {
    if ($edge) { docker stop $edge | Out-Null }
    if ($gateway) { docker stop $gateway | Out-Null }
    $tags=@(docker image ls --format '{{.Repository}}:{{.Tag}}' | Where-Object { $_ -in "${test}:edge","${test}:gateway" })
    if ($tags) { docker image rm @tags | Out-Null }
}
