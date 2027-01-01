#requires -Version 7.4
. "$PSScriptRoot\..\Deploy-Mec.ps1"

function Reject([scriptblock]$Operation, [string]$Expected) {
    try { & $Operation } catch {
        if ($_.Exception.Message -notlike $Expected) { throw }
        return
    }
    throw "Expected rejection: $Expected"
}

if ((Get-MecName @()) -cne 'mec') { throw 'Expected the unsuffixed app name.' }
$taken = @(@{name='mec'},@{name='mec01'})
if ((Get-MecName $taken) -cne 'mec02') { throw 'Expected the next free name.' }
$owned = @{name='mec02-env';tags=@{mecDeployment=$marker;mecApp='mec02'}}
if ((Get-MecName @($owned)) -cne 'mec02') { throw 'Must reuse a suffixed deployment.' }
Reject { Get-MecName @($owned,@{tags=@{mecDeployment=$marker;mecApp='mec'}}) } 'Ambiguous*'
Reject { Assert-Owned @{id='other'} 'expected' } 'Refusing*'

$name='mec02'
$origin='https://mec02.fixture.centralindia.azurecontainerapps.io'
$server='mec02acr.azurecr.io'
$tenant=[guid]::NewGuid().ToString()
$owner=[guid]::NewGuid().ToString()
$client=[guid]::NewGuid().ToString()
$issuer="https://login.microsoftonline.com/$tenant/v2.0"
$foundryBase='https://fixture.services.ai.azure.com/openai/v1'
$tags=@{edgeDigest=('sha256:'+'a'*64);gatewayDigest=('sha256:'+'b'*64)}
$private=New-MecTemplate $tags
if ($private.containers.Count -ne 1 -or $private.containers[0].name -ne 'mec02-edge') { throw 'Stage must not start an unconfigured gateway.' }
$app=@{tags=$tags;properties=@{template=(New-MecTemplate $tags -WithGateway);configuration=@{}}}
Reject { Assert-FoundrySecret $app } 'Set foundry-api-key*'
$app.properties.configuration.secrets=@(@{name='foundry-api-key'})
Assert-FoundrySecret $app
Assert-MecTemplate $app
$app.properties.template.containers[1].env[2].secretRef='wrong-secret'
Reject { Assert-MecTemplate $app } 'Unexpected binding*'

$auth=@{properties=@{platform=@{enabled=$true};httpSettings=@{requireHttps=$true}
    globalValidation=@{unauthenticatedClientAction='Return401';excludedPaths=@()}
    identityProviders=@{azureActiveDirectory=@{enabled=$true;registration=@{clientId=$client;openIdIssuer=$issuer}
        validation=@{allowedAudiences=@($client);defaultAuthorizationPolicy=@{allowedPrincipals=@{identities=@($owner)}}}}}}}
$auth = $auth | ConvertTo-Json -Depth 12 | ConvertFrom-Json
Assert-MecAuth $auth
$auth.properties.globalValidation.excludedPaths=@('/chat')
Reject { Assert-MecAuth $auth } 'Cannot confirm*'
$auth.properties.globalValidation.excludedPaths=@()
$auth.properties.identityProviders.azureActiveDirectory.validation.defaultAuthorizationPolicy.allowedPrincipals.identities += 'other'
Reject { Assert-MecAuth $auth } 'Cannot confirm*'
$output = @('gpt-6-sol: verified','gpt-6.3-astra: verified','Verified revision: mec02--abc')
Assert-ProbeResult $output 'mec02--abc'
Reject { Assert-ProbeResult $output 'mec02--xyz' } 'Both probes*'
Reject { Assert-ProbeResult $output 'mec02--ab' } 'Both probes*'
Reject { Assert-ProbeResult $output[0] 'mec02--abc' } 'Both probes*'
Write-Host 'MEC name selection, private stage, secret reference, template, model and owner gates passed.'
