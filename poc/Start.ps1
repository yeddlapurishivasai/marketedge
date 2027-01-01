#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$settings = (Get-Content -Raw -LiteralPath "$PSScriptRoot\..\src\MarketEdge.Api\appsettings.json" | ConvertFrom-Json).AzureAiFoundry
if ($settings.Model -cne 'gpt-6-sol' -or
    $settings.Endpoint -cnotmatch '\Ahttps://[a-z0-9-]+\.(openai|services\.ai|cognitiveservices)\.azure\.com/openai/v1/responses\z') {
    throw 'Expected the MarketEdge gpt-6-sol Azure Foundry Responses endpoint. Check AzureAiFoundry settings.'
}

$previousUrl = $env:MARKETEDGE_FOUNDRY_BASE_URL
$previousKey = $env:MARKETEDGE_FOUNDRY_API_KEY
$previousToken = $env:OPENCLAW_GATEWAY_TOKEN
try {
    $env:MARKETEDGE_FOUNDRY_BASE_URL = $settings.Endpoint -creplace '/responses\z', ''
    if (!$previousKey) { $env:MARKETEDGE_FOUNDRY_API_KEY = Read-Host 'Foundry API key' -MaskInput }
    if (!$previousToken) { $env:OPENCLAW_GATEWAY_TOKEN = Read-Host 'Your private OpenClaw gateway token (32+ characters)' -MaskInput }
    if ([string]::IsNullOrWhiteSpace($env:MARKETEDGE_FOUNDRY_API_KEY)) { throw 'Foundry API key required.' }
    if ($env:OPENCLAW_GATEWAY_TOKEN -cnotmatch '\A\S{32,}\z' -or $env:OPENCLAW_GATEWAY_TOKEN -ceq $env:MARKETEDGE_FOUNDRY_API_KEY) {
        throw 'Use a separate random gateway token of at least 32 characters.'
    }

    # Recreate to pick up changed Compose secrets; the named volumes keep the login and chats.
    docker compose -f "$PSScriptRoot\compose.yaml" up -d --wait --force-recreate gateway
    Start-Process -FilePath "$PSScriptRoot\index.html"
}
finally {
    $env:MARKETEDGE_FOUNDRY_BASE_URL = $previousUrl
    $env:MARKETEDGE_FOUNDRY_API_KEY = $previousKey
    $env:OPENCLAW_GATEWAY_TOKEN = $previousToken
}
