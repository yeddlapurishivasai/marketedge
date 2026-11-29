#requires -Version 7.4
[CmdletBinding(DefaultParameterSetName='Inspect')]
param(
    [Parameter(ParameterSetName='Inspect')][switch]$PassThru,
    [Parameter(Mandatory, ParameterSetName='Bind')][string]$CredentialPath,
    [Parameter(Mandatory, ParameterSetName='Bind')][guid]$ExecutorClientId,
    [Parameter(Mandatory, ParameterSetName='Bind')][ValidateSet('india','us')][string[]]$OwnerAuthorizedMarkets
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$VerbosePreference = $DebugPreference = 'SilentlyContinue'
$gateway = 'marketedge-zeroclaw-gateway'
$volume = 'marketedge-zeroclaw-gateway-data'
$digest = 'ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1'
$pythonImage = 'python@sha256:191083cdf6c7bda8c76158983163ead5d5cf7b77cf3033e805bb0f5296f51b4b'
$endpoint = docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)
if ($env:DOCKER_HOST -or $endpoint -notmatch '^(npipe:////\./pipe/|unix:///)') { throw 'A local Docker context is required.' }
$c = (docker inspect --type container $gateway | ConvertFrom-Json)[0]
$id = $c.Id
$ports = $c.HostConfig.PortBindings
if (!$c.State.Running -or $c.Config.Image -cne $digest -or ($c.Config.Cmd -join ' ') -cne 'gateway start' `
    -or @($ports.PSObject.Properties).Count -ne 1 -or @($ports.'42617/tcp').Count -ne 1 `
    -or $ports.'42617/tcp'[0].HostIp -cne '127.0.0.1' -or $ports.'42617/tcp'[0].HostPort -cne '42617' `
    -or $c.Mounts.Count -ne 1 -or $c.Mounts[0].Name -cne $volume -or $c.Mounts[0].Destination -cne '/zeroclaw-data' `
    -or $c.HostConfig.Privileged -or $c.Config.User -cne '65534:65534' `
    -or $c.Config.Env -cnotcontains 'ZEROCLAW_gateway__require_pairing=true' -or $c.Config.Env -cnotcontains 'ZEROCLAW_scheduler__enabled=false') {
    throw 'The expected paired local gateway was not found.'
}
$health = Invoke-RestMethod 'http://127.0.0.1:42617/health' -NoProxy -TimeoutSec 3
if ($health.status -cne 'ok' -or !$health.paired -or !$health.require_pairing -or (docker exec $id zeroclaw config get scheduler.enabled) -cne 'false') {
    throw 'Expected pairing and scheduler state changed.'
}
$pilot = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'local-claw-swing\pilot.py')
$state = $pilot | docker run --rm -i --pull never --network none --read-only --cap-drop ALL --security-opt no-new-privileges `
    --user 65534:65534 --mount "type=volume,source=$volume,target=/zeroclaw-data,readonly" $pythonImage python -IB - | ConvertFrom-Json -AsHashtable
if ($PSCmdlet.ParameterSetName -ceq 'Inspect') {
    if ($PassThru) { return $state }
    foreach ($m in 'india','us') { Write-Host "${m}: planner is bound; Swing bound: $($state[$m].bound)" }
    return
}

$markets = @($OwnerAuthorizedMarkets | ForEach-Object { $_.ToLowerInvariant() } | Sort-Object -Unique)
if ($ExecutorClientId -eq [guid]::Empty -or $ExecutorClientId.ToString() -in @($state.india.planner,$state.us.planner)) { throw 'A different, execution-only client ID is required.' }
if (@($markets | Where-Object { $state[$_].bound }).Count) { throw 'Already bound. Refusing to overwrite any existing credential.' }
$file = Get-Item -LiteralPath $CredentialPath
$expectedDir = Join-Path $env:LOCALAPPDATA 'MarketEdge\Claw'
if ($file.DirectoryName -ne $expectedDir -or $file.Name -ne 'production-executor.credential.xml' -or $file.Length -gt 16384 `
    -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $file.Directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
    throw 'Expected the dedicated executor DPAPI file in the protected local MarketEdge directory.'
}
$trusted = @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value,'S-1-5-18','S-1-5-32-544')
$acl = Get-Acl -LiteralPath $file.FullName
if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted -or
    @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
        $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
    }).Count) { throw 'DPAPI credential ACL must restrict access to the owner, SYSTEM and local administrators.' }
$credential = Import-Clixml -LiteralPath $file.FullName
if ($credential -isnot [pscredential] -or $credential.UserName -ne $ExecutorClientId.ToString() -or !$credential.Password.Length) {
    throw 'Executor credential must be a DPAPI PSCredential for the approved application client ID.'
}

$bundle = 'marketedge-swing-gateway-bundle:manual'
$imageId = docker image inspect $bundle --format '{{.Id}}'
$src = docker create --network none $imageId
try {
    # Do not overlay a runtime (including its local sealing key) from a previous installation.
    $files = @(docker diff $id)
    if (-not ($files -cmatch '^A /marketedge-swing$')) {
        if ($files -cmatch '^[ACD] /marketedge-swing(?:/|$)') { throw 'Unexpected existing Swing bundle state.' }
        docker cp "${src}:/marketedge-swing" - | docker cp -a - "${id}:/"
    }
} finally { docker rm -v $src | Out-Null }
$py = '/marketedge-swing/python'
$child = '/marketedge-swing/swing-child.py'
docker exec $id $py -IB $child check-helper | Out-Host
$compare = 'import hashlib,pathlib,sys; p=pathlib.Path; h=lambda x:hashlib.sha256(p(x).read_bytes()).hexdigest(); assert h("/marketedge-swing/bin/marketedge-swing-shadow")==h("/zeroclaw-data/.zeroclaw/shared/marketedge-swing-shadow") and h("/marketedge-swing/swing-child.py")==sys.argv[1] and h("/marketedge-swing/pilot.py")==sys.argv[2]'
docker exec $id $py -IB -c $compare `
    (Get-FileHash (Join-Path $PSScriptRoot 'local-claw-swing\swing-child.py')).Hash.ToLowerInvariant() `
    (Get-FileHash (Join-Path $PSScriptRoot 'local-claw-swing\pilot.py')).Hash.ToLowerInvariant()
$envelopes = @{}
foreach ($m in $markets) {
    $envelope = $null
    try {
        $sealed = @{tenant=$state[$m].tenant; api=$state[$m].api; client=$ExecutorClientId.ToString(); market=$m; secret=$credential.GetNetworkCredential().Password}
        $envelope = ($sealed | ConvertTo-Json -Compress) | docker exec -i $id $py -IB $child seal 2>$null
    } finally { if ($sealed) { $sealed.Clear() }; $sealed = $null }
    if ($envelope -cnotmatch '^[A-Za-z0-9+/]{300,}={0,2}$') { throw 'Credential sealing failed.' }
    $envelopes[$m] = $envelope
}
$credential.Password.Dispose()
$credential = $null
($envelopes | ConvertTo-Json -Compress) | docker exec -i $id $py -IB /marketedge-swing/pilot.py apply
$started = docker inspect $id --format '{{.State.StartedAt}}'
& (Join-Path $PSScriptRoot 'Install-LocalClawSwingSkills.ps1')
if ((docker inspect $id --format '{{.State.StartedAt}}') -ceq $started) { docker restart $id | Out-Null }
$pilot | docker exec -i $id $py -IB - verify | Out-Null
$health = $null
foreach ($attempt in 1..12) {
    try { $health = Invoke-RestMethod 'http://127.0.0.1:42617/health' -NoProxy -TimeoutSec 2; break }
    catch { if ($attempt -eq 12) { throw 'Gateway health not confirmed after refresh.' }; Start-Sleep 1 }
}
if ($health.status -cne 'ok' -or !$health.paired -or !$health.require_pairing -or (docker exec $id zeroclaw config get scheduler.enabled) -cne 'false') {
    throw 'Gateway pairing/scheduler verification failed after refresh.'
}
Write-Host "Verified native tools/list for the scoped planner and Swing children. No tool called; scheduler remains off."
