# Private functions of Enable-ClawContainerTelegram.ps1; no stand-alone write entrypoint.
function Get-ClawPlannerInput {
    Require $IsWindows 'The production planner source requires its original Windows user and DPAPI profile.'
    return Import-ClawPlannerInput ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData))
}
function Import-ClawPlannerInput([string]$base) {
    Require ($base -cmatch '^[a-zA-Z]:\\') 'The production planner source must be local.'
    $path = Join-Path $base 'MarketEdge\Claw\production-planner.credential.xml'
    $file = Get-Item -LiteralPath $path -ErrorAction Stop
    Require (!$file.PSIsContainer -and $file.Length -gt 0 -and $file.Length -le 16384) 'Unexpected production planner file.'
    for ($dir=$file.Directory; $dir; $dir=$dir.Parent) {
        Require (!$dir.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) 'Refusing a linked planner source path.'
    }
    $trusted = @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value,'S-1-5-18','S-1-5-32-544')
    foreach ($item in $file,$file.Directory,$file.Directory.Parent) {
        Require (!$item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) 'Refusing a linked planner source.'
        $acl = Get-Acl -LiteralPath $item.FullName
        Require ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -in $trusted -and
            !@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {
                $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $trusted
            }).Count) 'Production planner source requires a private owner/SYSTEM/Administrators ACL.'
    }
    $cred = Import-Clixml -LiteralPath $path
    Require ($cred -is [pscredential] -and $cred.Username -ceq '31a501e5-2ddd-4fba-ad6c-6ca63d5587cc' -and $cred.Password.Length) 'Wrong production planner credential.'
    return $cred.Password
}

function Get-ClawProcessSetting([ValidateSet('MARKETEDGE_FOUNDRY_ENDPOINT','MARKETEDGE_FOUNDRY_API_KEY')][string]$name) {
    return [Environment]::GetEnvironmentVariable($name,'Process')
}
function Read-ClawInput([string]$name) {
    if ($name -ceq 'planner-client-secret' -and $UseProductionPlannerCredential) { return Get-ClawPlannerInput }
    if ($name -ceq 'foundry-api-key' -and $UseClawFoundryEnvironment) {
        $endpoint = Get-ClawProcessSetting 'MARKETEDGE_FOUNDRY_ENDPOINT'
        Require ($endpoint -ceq 'https://yeddlapurishivasai-6995-resource.services.ai.azure.com/openai/v1/responses') 'Wrong or missing Claw Foundry endpoint; no key read.'
        $key = Get-ClawProcessSetting 'MARKETEDGE_FOUNDRY_API_KEY'
        Require (![string]::IsNullOrEmpty($key)) 'Claw Foundry key not supplied in the approved process environment.'
        return (ConvertTo-SecureString $key -AsPlainText -Force)
    }
    return (Read-Host -AsSecureString -Prompt "Protected $name input (raw secret only; hidden)")
}

function Get-ClawStageShape($app) {
    $t = $app.properties.template
    Require ($t.containers.Count -eq 1 -and $t.containers[0].env.Count -eq 2 -and !$t.serviceBinds -and
        !$app.properties.configuration.service -and !$app.properties.configuration.runtime) 'Stage secrets only on the dedicated gateway without workers or other bindings.'
    $existing = @($app.properties.configuration.secrets | Where-Object { $null -ne $_ })
    $allowed = @($nativeRefs) + @($refs.Values)
    Require (!@($existing | Where-Object { $_.name -cnotin $allowed -or $_.value }).Count -and
        @($existing.name | Sort-Object -Unique).Count -eq $existing.Count) 'Unrecognized secret metadata; refusing to merge, enumerate values, adopt or rotate.'
    foreach ($s in $existing) {
        if ($s.keyVaultUrl -or $s.identity) {
            # Only carry forward an already-configured pinned reference, unchanged. No vault call or RBAC.
            Require ($s.keyVaultUrl -cmatch "^https://[a-z][a-z0-9-]{1,22}[a-z0-9]\.vault\.azure\.net/secrets/$([regex]::Escape($s.name))/[0-9a-f]{32}\z" -and
                $s.identity -eq $pullId) 'Unexpected or unversioned existing secret reference.'
        }
    }
    if ($existing.Count -eq $allowed.Count) { return 'AlreadyStaged' }
    if (!$existing.Count) { return 'CreateFive' }
    Require ($existing.Count -eq 2 -and !@($existing | Where-Object { $_.name -cnotin $nativeRefs -or !$_.keyVaultUrl }).Count) (
        'Cannot append safely to partial/inline secrets. ACA replaces the array; use the approved secret-owner workflow, not listSecrets or guessed values.')
    Require (!$UseProductionPlannerCredential -and !$UseClawFoundryEnvironment) 'Gateway references already exist; do not select local gateway inputs.'
    return 'KeepTwoPinned'
}

function Invoke-ClawSecretStage($initial) {
    $shape = Get-ClawStageShape $initial
    $names = @($nativeRefs) + @($refs.Values)
    if ($Mode -eq 'PlanSecrets' -or $shape -eq 'AlreadyStaged') {
        Write-Host "Secret stage: $shape; fixed names: $($names -join ', '). No input opened, values read, writes, pairing or listener activation."
        return
    }
    Require ($Mode -eq 'StageSecrets' -and $ParentGo -and $OwnerSignedInAndPaired) 'No authorization for credential staging.'
    $reserved = @([guid]::Empty,[guid]$tenant,[guid]'31a501e5-2ddd-4fba-ad6c-6ca63d5587cc',[guid]'46dd4800-5daf-4625-a493-94607daeba42',[guid]$owner)
    Require ($TransportClientId -and $SettingsPlannerClientId -and $TransportClientId -ne $SettingsPlannerClientId -and
        $TransportClientId -notin $reserved -and $SettingsPlannerClientId -notin $reserved) 'Supply two distinct, approved application client IDs.'
    $bodySecrets = [Collections.Generic.List[object]]::new()
    $unique = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    try {
        foreach ($name in $names) {
            if ($shape -eq 'KeepTwoPinned' -and $name -cin $nativeRefs) {
                $old = @($initial.properties.configuration.secrets | Where-Object name -ceq $name)[0]
                $bodySecrets.Add(@{name=$name;keyVaultUrl=$old.keyVaultUrl;identity=$old.identity})
                continue
            }
            $inputValue = $null
            try {
                $inputValue = Read-ClawInput $name
                Require ($inputValue -is [securestring] -and $inputValue.Length -gt 0 -and $inputValue.Length -le 4096) 'Missing or invalid protected input.'
                $plain = [Net.NetworkCredential]::new('', $inputValue).Password
                $pattern = if ($name -ceq 'tg-gateway-pair') { '\A[A-Za-z0-9._~-]{16,512}\z' } else { '\A[!-~]{1,4096}\z' }
                Require ($plain -cmatch $pattern -and $unique.Add($plain)) 'Malformed or reused credential.'
                if ($name -cin 'tg-listener-workload','tg-settings-planner') {
                    $client = if ($name -ceq 'tg-listener-workload') { $TransportClientId } else { $SettingsPlannerClientId }
                    $plain = ConvertTo-Json @{clientId=$client.ToString();clientSecret=$plain} -Compress
                    Require ($plain.Length -le 8192) 'Encoded workload credential is too large.'
                }
                $bodySecrets.Add(@{name=$name;value=$plain})
            } catch {
                # Sources/deserializers can attach raw input to exceptions.
                throw "Protected input for $name was unavailable, malformed or reused. No secret update sent."
            } finally { if ($inputValue -is [securestring]) { $inputValue.Dispose() }; $plain=$null }
        }
        # Prompting can take time. Revalidate under the parent's exclusive app/secret change window.
        $fresh = Arm
        Assert-App $fresh
        $null = Has-ExactMount $fresh.properties.template
        Require ($fresh.properties.latestRevisionName -ceq $ExpectedRevision -and $fresh.properties.latestReadyRevisionName -ceq $ExpectedRevision -and
            $fresh.properties.runningStatus -eq 'Running' -and $fresh.properties.provisioningState -eq 'Succeeded' -and
            (Get-ClawStageShape $fresh) -ceq $shape -and (SameJson (Baseline $fresh) (Baseline $initial)) -and
            (Is-Ready @(Active) $ExpectedRevision @('gateway'))) 'Private revision or secret metadata changed during protected input; no write.'
        Arm '' PATCH @{location=$fresh.location;properties=@{configuration=@{secrets=$bodySecrets.ToArray()}}} $fresh.etag
    } finally { foreach ($s in $bodySecrets) { $s.Remove('value') }; $bodySecrets.Clear(); $unique.Clear() }

    $expected = Baseline $initial
    $expected.config = $expected.config.Clone()
    $expected.config.Remove('secrets')
    $deadline = [datetime]::UtcNow.AddMinutes(3)
    do {
        $result = Arm
        Assert-App $result
        $actual = Baseline $result
        $actual.config = $actual.config.Clone()
        $actual.config.Remove('secrets')
        Require ($result.properties.latestRevisionName -ceq $ExpectedRevision -and $result.properties.template.containers.Count -eq 1 -and
            $result.properties.provisioningState -notin 'Failed','Canceled' -and (SameJson $actual $expected)) 'Unexpected staging read-back. Inspect privately; no automatic retry.'
        if ($result.properties.provisioningState -eq 'Succeeded' -and (Get-ClawStageShape $result) -ceq 'AlreadyStaged') {
            foreach ($old in $initial.properties.configuration.secrets) {
                $new = @($result.properties.configuration.secrets | Where-Object name -ceq $old.name)[0]
                Require ($old.keyVaultUrl -ceq $new.keyVaultUrl -and $old.identity -ceq $new.identity) 'Pinned reference changed on read-back.'
            }
            Write-Host "Staged five fixed names on $ExpectedRevision. No new revision or bot session. Mount and activation remain separate."
            return
        }
        Wait-Next
    } while ($true)
}
