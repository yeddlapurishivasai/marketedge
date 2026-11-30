#requires -Version 7.4
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$gateway = 'marketedge-zeroclaw-gateway'
$volume = 'marketedge-zeroclaw-gateway-data'
$digest = 'ghcr.io/zeroclaw-labs/zeroclaw@sha256:d3f567f253eb1de4dd89bc41730ff954f45958862c29465c21ec46d5c2387fd1'
$python = 'python@sha256:191083cdf6c7bda8c76158983163ead5d5cf7b77cf3033e805bb0f5296f51b4b'
$skillsRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\MarketEdge.Claw\skills'
$markets = 'india', 'us'
$shared = '.zeroclaw/shared/skills'

$endpoint = docker context inspect --format '{{.Endpoints.docker.Host}}' (docker context show)
if ($env:DOCKER_HOST -or $endpoint -notmatch '^(npipe:////\./pipe/|unix:///)') {
    throw 'Select a local Docker context and unset DOCKER_HOST before refreshing the pilot.'
}
$container = (docker inspect --type container $gateway | ConvertFrom-Json)[0]
$id = $container.Id
$ports = $container.HostConfig.PortBindings
$binding = @($ports.'42617/tcp')
if (-not $container.State.Running -or $container.Config.Image -cne $digest -or ($container.Config.Cmd -join ' ') -cne 'gateway start' `
    -or @($ports.PSObject.Properties).Count -ne 1 -or $binding.Count -ne 1 `
    -or $binding[0].HostIp -cne '127.0.0.1' -or $binding[0].HostPort -cne '42617' `
    -or $container.Mounts.Count -ne 1 -or $container.Mounts[0].Type -cne 'volume' `
    -or $container.Mounts[0].Name -cne $volume -or $container.Mounts[0].Destination -cne '/zeroclaw-data' `
    -or $container.Config.Env -cnotcontains 'ZEROCLAW_gateway__require_pairing=true' `
    -or $container.Config.Env -cnotcontains 'ZEROCLAW_scheduler__enabled=false') {
    throw 'Expected the running pinned, loopback-only pilot gateway and its existing data volume.'
}

function Assert-PairedHealth {
    for ($attempt = 1; $attempt -le 12; $attempt++) {
        try {
            $health = Invoke-RestMethod 'http://127.0.0.1:42617/health' -NoProxy -TimeoutSec 2
            break
        } catch [System.Net.Http.HttpRequestException], [System.IO.IOException], [System.Threading.Tasks.TaskCanceledException] {
            if ($attempt -eq 12) { throw }
            Start-Sleep -Seconds 1
        }
    }
    if ($health.status -cne 'ok' -or $health.paired -ne $true -or $health.require_pairing -ne $true `
        -or (docker exec $id zeroclaw config get scheduler.enabled) -cne 'false') {
        throw 'Expected a healthy paired gateway with its scheduler off.'
    }
}

function Assert-SingleBinding($path, $expected) {
    $values = @(docker exec $id zeroclaw config get $path | ConvertFrom-Json)
    if ($values.Count -ne 1 -or $values[0] -cne $expected) { throw "Unexpected binding at $path." }
}

Assert-PairedHealth
$aliases = @(docker exec $id zeroclaw agents list)
$isolated = @('run', '--rm', '--pull', 'never', '--network', 'none', '--cap-drop', 'ALL',
    '--security-opt', 'no-new-privileges', '--mount', "type=bind,source=$skillsRoot,target=/source,readonly")
$skillsByMarket = @{}
$mounts = foreach ($market in $markets) {
    $agent = "${market}_swing"
    $bundle = "marketedge_$market"
    $mcp = "${bundle}_paper"
    if ($aliases -cnotcontains $agent -or (docker exec $id zeroclaw config get "skill_bundles.$bundle.directory") -cne "/zeroclaw-data/$shared/$bundle") {
        throw "Missing or unexpected $agent skill bundle. This is a refresh, not a provisioning script."
    }
    Assert-SingleBinding "agents.$agent.skill_bundles" $bundle
    Assert-SingleBinding "agents.$agent.mcp_bundles" $mcp
    $swing = "marketedge_${market}_swing"
    $servers = @(docker exec $id zeroclaw config get "mcp_bundles.$mcp.servers" | ConvertFrom-Json)
    if ($servers -cnotcontains $mcp -or @($servers | Where-Object { $_ -cnotin @($mcp,$swing) }).Count -ne 0) {
        throw "Unexpected MCP servers bound to $agent."
    }
    $skillsByMarket[$market] = @("$market-swing-watchlist", "$market-swing-entry-check")
    $agent = "${market}_swing"
    $profile = docker exec $id zeroclaw config get "agents.$agent.risk_profile"
    $allowed = @(docker exec $id zeroclaw config get "risk_profiles.$profile.allowed_tools" | ConvertFrom-Json)
    if ($allowed -ccontains "marketedge_${market}_paper__paper_position") {
        $skillsByMarket[$market] += 'paper-position-fills'
    }
    if ($allowed -ccontains "${swing}__paper_run_swing") {
        if ($servers -cnotcontains $swing) { throw "Swing action tool is allowed but its bound server is missing for $agent." }
        $skillsByMarket[$market] += 'paper-swing-actions'
    }
    '--mount'; "type=volume,source=$volume,volume-subpath=$shared/$bundle,target=/$market,volume-nocopy"
}

# Audit the sources before giving any container write access. No gateway config or credentials mounted.
$sources = foreach ($market in $markets) {
    foreach ($skill in $skillsByMarket[$market]) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $skillsRoot "$skill\SKILL.md")).Hash.ToLowerInvariant()
        docker @isolated $digest --config-dir /zeroclaw-data/isolated-audit skills audit "/source/$skill" | Out-Host
        "${market}:${skill}:$hash"
    }
}

# The only writable mounts are the two existing bundle subdirectories. Replace individual Markdown
# files, never overlay/remove a whole directory. A byte-identical install doesn't write or restart.
$refresh = @'
from pathlib import Path
from uuid import uuid4
import hashlib
import os
import sys

pending = []
for source in sys.argv[1:]:
    market, skill, digest = source.split(":")
    src = Path("/source", skill, "SKILL.md")
    dest = Path("/", market, skill, "SKILL.md")
    if src.resolve(strict=True) != src or not src.is_file():
        sys.exit(f"Invalid source: {src}")
    if dest.resolve() != dest or (dest.parent.exists() and not dest.parent.is_dir()) or (dest.exists() and not dest.is_file()):
        sys.exit(f"Unexpected destination: {dest}")
    content = src.read_bytes()
    if hashlib.sha256(content).hexdigest() != digest:
        sys.exit(f"Source changed during audit: {src}")
    header = content.decode("utf-8-sig").splitlines()
    if not header or header[0] != "---" or "---" not in header[1:] or f"name: {skill}" not in header[1:header.index("---", 1)]:
        sys.exit(f"Skill identity mismatch: {src}")
    if not dest.exists() or dest.read_bytes() != content:
        pending.append((dest, content))

for dest, content in pending:
    dest.parent.mkdir(exist_ok=True)
    staged = dest.with_name(".SKILL-" + uuid4().hex)
    try:
        with staged.open("xb") as f:
            f.write(content)
            os.fchmod(f.fileno(), 0o644)
        staged.replace(dest)
    finally:
        staged.unlink(missing_ok=True)
print(len(pending))
'@
$changed = $refresh | docker @isolated -i --read-only --cap-add DAC_OVERRIDE @mounts $python python -IB - @sources
if ($changed -cnotmatch '^\d+$' -or [int]$changed -gt $sources.Count) { throw 'Unexpected result from skill refresh.' }
if ([int]$changed -gt 0) { docker restart $id | Out-Null }
Assert-PairedHealth
foreach ($market in $markets) {
    $loaded = @(docker exec $id zeroclaw skills list --agent "${market}_swing")
    foreach ($skill in $skillsByMarket[$market]) {
        if (-not ($loaded -cmatch "^\s+$skill\s+v")) { throw "${market}_swing did not load $skill." }
    }
}
Write-Host "Updated $changed of $($sources.Count) pilot skill files. Both agents load their configured skills; scheduler off."
