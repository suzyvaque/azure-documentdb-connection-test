<#
.SYNOPSIS
    Shared helpers for the repro scripts (dot-source: . "$PSScriptRoot\common.ps1").
    Windows PowerShell 5.1 compatible.
#>

$ErrorActionPreference = 'Stop'
$script:RepoRoot = Split-Path -Parent $PSScriptRoot
$script:Kst = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
$script:DocDbApi = '2026-09-01'
$script:PurposeTag = 'conn-timeout-repro'
# Named lab config: $env:REPRO_CONFIG='wus2' -> repro.wus2.env, infra/parameters.wus2.local.json,
# .state/pause-state.wus2.local.json. Unset -> repro.env / parameters.local.json.
$script:ConfigName = $env:REPRO_CONFIG
$script:Cfx = if ($script:ConfigName) { ".$($script:ConfigName)" } else { '' }
$script:EnvFile = Join-Path $script:RepoRoot "repro$($script:Cfx).env"
$script:ParamFile = Join-Path $script:RepoRoot "infra\parameters$($script:Cfx).local.json"
$script:StateFile = Join-Path $script:RepoRoot ".state\pause-state$($script:Cfx).local.json"
$script:OpsLines = New-Object System.Collections.Generic.List[string]

function Import-ReproEnv {
    <# Reads the git-ignored env file (KEY=VALUE) of the selected config. See repro.env.example. #>
    $path = $script:EnvFile
    if (-not (Test-Path $path)) {
        $have = @(Get-ChildItem $script:RepoRoot -Filter 'repro*.env' | ForEach-Object { $_.Name })
        throw ("{0} not found (REPRO_CONFIG='{1}'). Available: {2}. Copy repro.env.example to create one." -f (Split-Path -Leaf $path), $script:ConfigName, ($have -join ', '))
    }
    $cfg = @{}
    foreach ($line in Get-Content -Encoding UTF8 $path) {
        $t = $line.Trim()
        if (-not $t -or $t.StartsWith('#')) { continue }
        $k, $v = $t.Split('=', 2)
        $cfg[$k.Trim()] = $v.Trim()
    }
    foreach ($req in 'REPRO_TENANT_ID', 'REPRO_SUBSCRIPTION_ID', 'REPRO_RESOURCE_GROUP', 'REPRO_LOCATION') {
        if (-not $cfg[$req]) { throw "$(Split-Path -Leaf $path): $req is empty." }
    }
    Write-Host ("Lab config: {0} -> {1} in {2}" -f $(if ($script:ConfigName) { $script:ConfigName } else { '(default)' }), $cfg.REPRO_RESOURCE_GROUP, $cfg.REPRO_LOCATION) -ForegroundColor Cyan
    return $cfg
}

function Set-ReproContext {
    <# Selects the subscription and refuses to continue in any other tenant. #>
    param([hashtable]$Cfg)
    az account set --subscription $Cfg.REPRO_SUBSCRIPTION_ID --only-show-errors
    if ($LASTEXITCODE -ne 0) { throw 'az account set failed. Run az login --tenant <tenantId> first.' }
    $tenant = az account show --query tenantId -o tsv
    if ($tenant -ne $Cfg.REPRO_TENANT_ID) { throw 'Signed-in tenant does not match REPRO_TENANT_ID in repro.env. Stopping.' }
}

function Get-KstNow { [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $script:Kst) }

function Write-OpsLog {
    <# Human-log format: {HH:mm:ss.fff KST} [{test}] [{vm}] [{level}] {sentence} #>
    param(
        [ValidateSet('INFO', 'WARN', 'FAIL', 'RESULT')][string]$Level = 'INFO',
        [Parameter(Mandatory)][string]$Message,
        [string]$Test = 'OPS',
        [string]$Vm = 'operator'
    )
    $line = '{0} KST [{1}] [{2}] [{3}] {4}' -f (Get-KstNow).ToString('HH:mm:ss.fff'), $Test, $Vm, $Level, $Message
    $script:OpsLines.Add($line)
    $color = switch ($Level) { 'WARN' { 'Yellow' } 'FAIL' { 'Red' } 'RESULT' { 'Green' } default { 'Gray' } }
    Write-Host $line -ForegroundColor $color
}

function Invoke-Az {
    <# Runs az with JSON output; throws with stderr on failure. #>
    param([Parameter(Mandatory)][string[]]$Arguments, [switch]$AllowFail)
    # PS 5.1: with EAP=Stop, '2>&1' on a native command turns stderr into a terminating error.
    $eap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $transient = 'Connection aborted|ConnectionResetError|ConnectionError|timed out|Read timed out|TooManyRequests|ServiceUnavailable|GatewayTimeout|InternalServerError|\(429\)|\(50[234]\)'
    try {
        for ($attempt = 1; ; $attempt++) {
            $out = & az @Arguments --only-show-errors -o json 2>&1
            $ok = ($LASTEXITCODE -eq 0)
            $text = ($out | ForEach-Object { "$_" }) -join "`n"
            if ($ok -or $attempt -ge 4 -or $text -notmatch $transient) { break }
            Write-Host ("Transient az error (attempt {0}/4); retrying in {1}s." -f $attempt, (10 * $attempt)) -ForegroundColor DarkYellow
            Start-Sleep -Seconds (10 * $attempt)
        }
    }
    finally { $ErrorActionPreference = $eap }
    if (-not $ok) {
        if ($AllowFail) { return [pscustomobject]@{ Failed = $true; Error = $text } }
        throw "az $($Arguments[0..1] -join ' ') failed: $text"
    }
    if ([string]::IsNullOrWhiteSpace($text)) { return $null }
    # Assign first: PS 5.1 ConvertFrom-Json emits a JSON array as one object; 'return $var' unrolls it.
    $obj = $text | ConvertFrom-Json
    return $obj
}

function Get-ReproVms {
    <# All VMs in the RG tagged purpose=conn-timeout-repro, with power state. Never a hard-coded list. #>
    param([hashtable]$Cfg)
    $q = "[?tags.purpose=='$script:PurposeTag'].{name:name, id:id, powerState:powerState, role:tags.reproRole, size:hardwareProfile.vmSize}"
    @(Invoke-Az @('vm', 'list', '-d', '-g', $Cfg.REPRO_RESOURCE_GROUP, '--query', $q)) | Sort-Object name
}

function Get-ReproCluster {
    param([hashtable]$Cfg)
    $list = @(Invoke-Az @('resource', 'list', '-g', $Cfg.REPRO_RESOURCE_GROUP, '--resource-type', 'Microsoft.DocumentDB/mongoClusters', '--query', '[].id'))
    if ($list.Count -ne 1) { throw "Expected exactly 1 DocumentDB cluster in the RG, found $($list.Count)." }
    $c = Invoke-Az @('rest', '--method', 'get', '--url', "https://management.azure.com$($list[0])?api-version=$script:DocDbApi")
    [pscustomobject]@{
        Id                = $list[0]
        Name              = $c.name
        Tier              = $c.properties.compute.tier
        HaMode            = $c.properties.highAvailability.targetMode
        ShardCount        = $c.properties.sharding.shardCount
        StorageGb         = $c.properties.storage.sizeGb
        ProvisioningState = $c.properties.provisioningState
        ClusterStatus     = $c.properties.clusterStatus
    }
}

function Wait-ReproClusterIdle {
    <# Waits until no operation is in progress on the cluster. Returns the cluster or throws on timeout. #>
    param([hashtable]$Cfg, [int]$TimeoutMin = 120)
    $deadline = (Get-Date).AddMinutes($TimeoutMin)
    $c = Get-ReproCluster -Cfg $Cfg
    while ($c.ProvisioningState -notin 'Succeeded', 'Failed', 'Canceled') {
        if ((Get-Date) -gt $deadline) { throw "Cluster still '$($c.ProvisioningState)' after $TimeoutMin min." }
        Write-Host "Cluster is '$($c.ProvisioningState)'; waiting for the current operation to finish." -ForegroundColor DarkGray
        Start-Sleep -Seconds 30
        $c = Get-ReproCluster -Cfg $Cfg
    }
    return $c
}

function Update-ReproCluster {
    <# Waits for idle, PATCHes the cluster and waits for Succeeded. Returns $null on success or the error text. #>
    param([hashtable]$Cfg, [string]$ClusterId, [hashtable]$Properties, [int]$TimeoutMin = 120)
    [void](Wait-ReproClusterIdle -Cfg $Cfg -TimeoutMin $TimeoutMin)
    $body = @{ properties = $Properties } | ConvertTo-Json -Depth 5 -Compress
    $tmp = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($tmp, $body)
        $r = Invoke-Az -AllowFail @('rest', '--method', 'patch', '--url', "https://management.azure.com$($ClusterId)?api-version=$script:DocDbApi", '--body', "@$tmp", '--headers', 'Content-Type=application/json')
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
    if ($r -and $r.PSObject.Properties['Failed']) { return $r.Error }
    $deadline = (Get-Date).AddMinutes($TimeoutMin)
    Start-Sleep -Seconds 20
    while ((Get-Date) -lt $deadline) {
        $c = Get-ReproCluster -Cfg $Cfg
        if ($c.ProvisioningState -eq 'Succeeded') {
            # "Succeeded" alone is not enough: an async failure can leave the old value in place.
            if ($Properties.highAvailability -and $c.HaMode -ne $Properties.highAvailability.targetMode) { return "provisioningState Succeeded but HA is '$($c.HaMode)' (requested '$($Properties.highAvailability.targetMode)')" }
            if ($Properties.compute -and $c.Tier -ne $Properties.compute.tier) { return "provisioningState Succeeded but tier is '$($c.Tier)' (requested '$($Properties.compute.tier)')" }
            return $null
        }
        if ($c.ProvisioningState -in 'Failed', 'Canceled') { return "provisioningState=$($c.ProvisioningState)" }
        Start-Sleep -Seconds 30
    }
    return "timeout after $TimeoutMin min"
}

function Wait-VmPowerState {
    param([hashtable]$Cfg, [string[]]$Names, [string]$State, [int]$TimeoutMin = 30)
    $deadline = (Get-Date).AddMinutes($TimeoutMin)
    while ((Get-Date) -lt $deadline) {
        $vms = Get-ReproVms -Cfg $Cfg | Where-Object { $_.name -in $Names }
        $pending = @($vms | Where-Object { $_.powerState -ne $State })
        if ($pending.Count -eq 0) { return }
        Start-Sleep -Seconds 15
    }
    throw "Timeout waiting for VMs to reach '$State'."
}

function Invoke-VmScript {
    <# az vm run-command (RunPowerShellScript) on one VM; returns stdout text. #>
    param([hashtable]$Cfg, [string]$VmName, [string]$Script)
    (Invoke-VmScriptParallel -Cfg $Cfg -VmNames @($VmName) -Script $Script)[$VmName]
}

function Invoke-VmScriptParallel {
    <# Runs the same script on several VMs in parallel (PowerShell jobs). Returns @{vm=stdout}.
       The script goes through a temp file (@file): multi-line args break through az.cmd. #>
    param([hashtable]$Cfg, [string[]]$VmNames, [string]$Script)
    $tmp = [IO.Path]::GetTempFileName()
    [IO.File]::WriteAllText($tmp, $Script, (New-Object Text.UTF8Encoding $false))
    try {
        $jobs = foreach ($n in $VmNames) {
            Start-Job -ArgumentList $Cfg.REPRO_RESOURCE_GROUP, $n, $tmp -ScriptBlock {
                param($rg, $vm, $file)
                $raw = az vm run-command invoke -g $rg -n $vm --command-id RunPowerShellScript --scripts "@$file" --only-show-errors -o json 2>&1
                $msg = $null
                try { $msg = (($raw | Out-String | ConvertFrom-Json).value | Where-Object { $_.code -like '*StdOut*' }).message }
                catch { $msg = "RUNCOMMAND-ERROR: $(($raw | Out-String).Trim())" }
                [pscustomobject]@{ vm = $vm; out = $msg }
            }
        }
        $res = @{}
        foreach ($j in ($jobs | Wait-Job | Receive-Job)) { $res[$j.vm] = $j.out }
        $jobs | Remove-Job -Force
        return $res
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
}

function Send-OpsLogToVms {
    <# Appends the collected ops lines to L:\repro-logs\ops\ on running VMs (AMA ships them). #>
    param([hashtable]$Cfg, [string[]]$VmNames, [string]$ScriptName)
    if (-not $VmNames -or $script:OpsLines.Count -eq 0) { return }
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($script:OpsLines -join "`n")))
    $stamp = (Get-KstNow).ToString('yyyyMMdd-HHmm')
    $s = @"
`$t = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('$b64'))
if (Test-Path 'L:\') {
  New-Item -ItemType Directory -Force 'L:\repro-logs\ops' | Out-Null
  `$f = 'L:\repro-logs\ops\ops-' + `$env:COMPUTERNAME.ToLower() + '-$stamp.log'
  Add-Content -Encoding UTF8 -Path `$f -Value `$t
}
"@
    try { [void](Invoke-VmScriptParallel -Cfg $Cfg -VmNames $VmNames -Script $s) }
    catch { Write-Host "Could not copy ops log to VMs ($ScriptName): $($_.Exception.Message)" -ForegroundColor DarkYellow }
}

function Get-ReproParameters {
    <# Reads the selected config's infra/parameters*.local.json (git-ignored, NON-secret values only) into a hashtable. #>
    $path = $script:ParamFile
    if (-not (Test-Path $path)) { throw "$(Split-Path -Leaf $script:ParamFile) not found. Copy infra/parameters.example.json and fill it in." }
    $p = (Get-Content -Raw -Encoding UTF8 $path | ConvertFrom-Json).parameters
    $h = @{}
    foreach ($prop in $p.PSObject.Properties) { $h[$prop.Name] = $prop.Value.value }
    foreach ($bad in 'docdbAdminPassword', 'vmAdminPassword') {
        if ($h.ContainsKey($bad)) { throw "Remove $bad from $(Split-Path -Leaf $script:ParamFile): the repo folder is synced to OneDrive. Passwords live DPAPI-encrypted in %LOCALAPPDATA%\docdb-repro." }
    }
    return $h
}

$script:SecretsFile = Join-Path $env:LOCALAPPDATA 'docdb-repro\secrets.clixml'

function New-ReproPassword {
    $sets = 'ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnopqrstuvwxyz', '23456789', '-_'
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $bytes = New-Object byte[] 28
    $rng.GetBytes($bytes)
    $all = -join $sets
    $chars = for ($i = 0; $i -lt 24; $i++) { $all[$bytes[$i] % $all.Length] }
    for ($i = 0; $i -lt 4; $i++) { $chars[$i * 5] = $sets[$i][$bytes[24 + $i] % $sets[$i].Length] }
    -join $chars
}

function Get-ReproSecrets {
    <# Admin passwords, DPAPI-encrypted (current user) outside the OneDrive-synced repo. Created on first use. #>
    if (-not (Test-Path $script:SecretsFile)) {
        New-Item -ItemType Directory -Force (Split-Path $script:SecretsFile) | Out-Null
        @{
            docdbAdminPassword = (ConvertTo-SecureString (New-ReproPassword) -AsPlainText -Force)
            vmAdminPassword    = (ConvertTo-SecureString (New-ReproPassword) -AsPlainText -Force)
        } | Export-Clixml -Path $script:SecretsFile
        Write-OpsLog -Message 'Generated admin passwords (stored DPAPI-encrypted under %LOCALAPPDATA%\docdb-repro; also in Key Vault after deploy).'
    }
    $s = Import-Clixml $script:SecretsFile
    $h = @{}
    foreach ($k in $s.Keys) { $h[$k] = [Runtime.InteropServices.Marshal]::PtrToStringUni([Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($s[$k])) }
    return $h
}

function New-ReproParamFile {
    <# parameters*.local.json + DPAPI secrets -> temp file under %TEMP% (not OneDrive). Caller must delete it. #>
    $src = Get-Content -Raw -Encoding UTF8 $script:ParamFile | ConvertFrom-Json
    $sec = Get-ReproSecrets
    foreach ($k in $sec.Keys) { $src.parameters | Add-Member -Force -NotePropertyName $k -NotePropertyValue ([pscustomobject]@{ value = $sec[$k] }) }
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("repro-params-{0}.json" -f [guid]::NewGuid().ToString('N'))
    [IO.File]::WriteAllText($tmp, ($src | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding $false))
    return $tmp
}
