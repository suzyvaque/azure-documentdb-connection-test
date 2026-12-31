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
    # Optional: a config whose resources carry another purpose tag (capacity-test RG: purpose=capbench).
    if ($cfg.REPRO_PURPOSE_TAG) { $script:PurposeTag = $cfg.REPRO_PURPOSE_TAG }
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
    <# All VMs in the RG tagged purpose=conn-timeout-repro, with power state. Never a hard-coded list.
       Includes the Linux MongoDB nodes of the capability benchmark (role 'mongo'): filter them out before
       running PowerShell on the VMs (Get-ReproWindowsVms). #>
    param([hashtable]$Cfg)
    $q = "[?tags.purpose=='$script:PurposeTag'].{name:name, id:id, powerState:powerState, role:tags.reproRole, size:hardwareProfile.vmSize}"
    @(Invoke-Az @('vm', 'list', '-d', '-g', $Cfg.REPRO_RESOURCE_GROUP, '--query', $q)) | Sort-Object name
}

function Get-ReproWindowsVms {
    <# The Windows lab VMs only (vm-probe, vm-load-*): run-command RunPowerShellScript targets. #>
    param([hashtable]$Cfg)
    @(Get-ReproVms -Cfg $Cfg | Where-Object { $_ -and $_.role -ne 'mongo' })
}

function Get-ReproCluster {
    <# The lab cluster by default: clusters tagged benchPart=true (capability benchmark) are excluded.
       -Bench returns the benchmark cluster instead. -AllowMissing returns $null when there is none. #>
    param([hashtable]$Cfg, [switch]$Bench, [switch]$AllowMissing)
    $all = @(Invoke-Az @('resource', 'list', '-g', $Cfg.REPRO_RESOURCE_GROUP, '--resource-type', 'Microsoft.DocumentDB/mongoClusters', '--query', '[].{id:id, bench:tags.benchPart}'))
    $list = @($all | Where-Object { $_ -and (("$($_.bench)" -eq 'true') -eq [bool]$Bench) } | ForEach-Object { $_.id })
    $what = if ($Bench) { 'benchmark (benchPart=true)' } else { 'lab' }
    if ($list.Count -eq 0 -and $AllowMissing) { return $null }
    if ($list.Count -ne 1) { throw "Expected exactly 1 $what DocumentDB cluster in the RG, found $($list.Count)." }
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
    <# Waits until no operation is in progress on the cluster (-Bench: the benchmark cluster). Returns the cluster or throws on timeout. #>
    param([hashtable]$Cfg, [int]$TimeoutMin = 120, [switch]$Bench)
    $deadline = (Get-Date).AddMinutes($TimeoutMin)
    $c = Get-ReproCluster -Cfg $Cfg -Bench:$Bench
    while ($c.ProvisioningState -notin 'Succeeded', 'Failed', 'Canceled') {
        if ((Get-Date) -gt $deadline) { throw "Cluster still '$($c.ProvisioningState)' after $TimeoutMin min." }
        Write-Host "Cluster is '$($c.ProvisioningState)'; waiting for the current operation to finish." -ForegroundColor DarkGray
        Start-Sleep -Seconds 30
        $c = Get-ReproCluster -Cfg $Cfg -Bench:$Bench
    }
    return $c
}

function Update-ReproCluster {
    <# Waits for idle, PATCHes the cluster and waits for Succeeded. Returns $null on success or the error text.
       -Bench: the benchmark cluster (ClusterId must be the benchmark cluster's ID). #>
    param([hashtable]$Cfg, [string]$ClusterId, [hashtable]$Properties, [int]$TimeoutMin = 120, [switch]$Bench)
    [void](Wait-ReproClusterIdle -Cfg $Cfg -TimeoutMin $TimeoutMin -Bench:$Bench)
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
        $c = Get-ReproCluster -Cfg $Cfg -Bench:$Bench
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
    param([hashtable]$Cfg, [string[]]$VmNames, [string]$Script, [int]$TimeoutSec = 360)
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
        # Hard timeout: a hung run-command must not block the caller (day 3: single calls hung for 1.5-2.5 h).
        $null = $jobs | Wait-Job -Timeout $TimeoutSec
        foreach ($j in $jobs) { if ($j.State -eq 'Completed') { $o = Receive-Job $j; $res[$o.vm] = $o.out } else { Stop-Job $j; $res[$VmNames[[array]::IndexOf($jobs, $j)]] = "RUNCOMMAND-TIMEOUT after $TimeoutSec s" } }
        $jobs | Remove-Job -Force
        return $res
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
}

function Invoke-LinuxVmScript {
    <# az vm run-command (RunShellScript, as root) on one Linux VM; returns stdout (+ '[stderr]' section if any). #>
    param([hashtable]$Cfg, [string]$VmName, [string]$Script)
    (Invoke-LinuxVmScriptParallel -Cfg $Cfg -VmNames @($VmName) -Script $Script)[$VmName]
}

function Invoke-LinuxVmScriptParallel {
    <# Runs the same bash script on several Linux VMs in parallel (PowerShell jobs). Returns @{vm=output}.
       Same @file pattern as Invoke-VmScriptParallel; line endings are normalised to LF for bash. #>
    param([hashtable]$Cfg, [string[]]$VmNames, [string]$Script, [int]$TimeoutSec = 360)
    $tmp = [IO.Path]::GetTempFileName()
    [IO.File]::WriteAllText($tmp, ($Script -replace "`r`n", "`n"), (New-Object Text.UTF8Encoding $false))
    try {
        $jobs = foreach ($n in $VmNames) {
            Start-Job -ArgumentList $Cfg.REPRO_RESOURCE_GROUP, $n, $tmp -ScriptBlock {
                param($rg, $vm, $file)
                $raw = az vm run-command invoke -g $rg -n $vm --command-id RunShellScript --scripts "@$file" --only-show-errors -o json 2>&1
                $msg = $null
                try {
                    # message: "Enable succeeded: \n[stdout]\n...\n[stderr]\n..."
                    $m = "$((($raw | Out-String | ConvertFrom-Json).value | Select-Object -First 1).message)"
                    $so = ''; $se = ''
                    if ($m -match '(?s)\[stdout\]\r?\n(.*?)(\r?\n)?\[stderr\]\r?\n?(.*)$') { $so = $Matches[1]; $se = $Matches[3].Trim() } else { $so = $m }
                    $msg = if ($se) { "$so`n[stderr]`n$se" } else { $so }
                }
                catch { $msg = "RUNCOMMAND-ERROR: $(($raw | Out-String).Trim())" }
                [pscustomobject]@{ vm = $vm; out = $msg }
            }
        }
        $res = @{}
        # Hard timeout: a hung run-command must not block the caller (day 3: single calls hung for 1.5-2.5 h).
        $null = $jobs | Wait-Job -Timeout $TimeoutSec
        foreach ($j in $jobs) { if ($j.State -eq 'Completed') { $o = Receive-Job $j; $res[$o.vm] = $o.out } else { Stop-Job $j; $res[$VmNames[[array]::IndexOf($jobs, $j)]] = "RUNCOMMAND-TIMEOUT after $TimeoutSec s" } }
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

# ---------- capability benchmark (branch capabilities; infra/bench.bicep, scripts/*-bench.ps1, bench-ops.ps1) ----------
$script:BenchSecretsFile = Join-Path $env:LOCALAPPDATA 'docdb-repro\bench-secrets.clixml'
$script:BenchDiskLog = Join-Path $script:RepoRoot ".state\bench-disk-changes$($script:Cfx).local.json"
$script:BenchTemplate = Join-Path $script:RepoRoot 'infra\bench.bicep'
# MongoDB nodes: AMD Das_v6 in zone 2 (zonal Intel Dsv5/v6 is blocked for this subscription in West US 2; Premium SSD v2
# needs a zonal VM). Same vCPU / 4 GiB per vCPU as the DocumentDB tier.
$script:BenchMongoSizeByTier = @{ M40 = 'Standard_D4as_v6'; M50 = 'Standard_D8as_v6'; M60 = 'Standard_D16as_v6'; M80 = 'Standard_D32as_v6' }
$script:BenchMongoZones = @('2', '2', '2')
# Max uncached Premium SSD v2 IOPS / MB/s per VM size (Microsoft Learn, Dasv6-series, "Remote Storage"; burst not used).
$script:BenchVmDiskCap = @{
    Standard_D4as_v6  = @{ iops = 7600; mbps = 180 }
    Standard_D8as_v6  = @{ iops = 15200; mbps = 360 }
    Standard_D16as_v6 = @{ iops = 30400; mbps = 720 }
    Standard_D32as_v6 = @{ iops = 57600; mbps = 1440 }
}

function Test-BenchDiskCap {
    <# Warns when the disk performance exceeds what the VM size can drive uncached (the disk is then capped by the VM). #>
    param([string]$Size, [int]$Iops, [int]$MBps)
    $cap = $script:BenchVmDiskCap[$Size]
    if (-not $cap) { Write-OpsLog -Level WARN -Message "No uncached disk limit known for $Size; check it before comparing IOPS."; return }
    if ($Iops -gt $cap.iops -or $MBps -gt $cap.mbps) {
        Write-OpsLog -Level WARN -Message ("Disk {0} IOPS / {1} MB/s exceeds the {2} uncached limit ({3} IOPS / {4} MB/s): the VM caps it; report both values." -f $Iops, $MBps, $Size, $cap.iops, $cap.mbps)
    }
    else { Write-OpsLog -Message ("Disk {0} IOPS / {1} MB/s within the {2} uncached limit ({3} / {4}). OK" -f $Iops, $MBps, $Size, $cap.iops, $cap.mbps) }
}

function ConvertFrom-ReproSecureString {
    param([Security.SecureString]$Value)
    $p = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($Value)
    try { [Runtime.InteropServices.Marshal]::PtrToStringUni($p) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($p) }
}

function ConvertTo-Pem {
    param([byte[]]$Der, [string]$Label)
    $b64 = [Convert]::ToBase64String($Der)
    $lines = for ($i = 0; $i -lt $b64.Length; $i += 64) { $b64.Substring($i, [Math]::Min(64, $b64.Length - $i)) }
    "-----BEGIN $Label-----`n" + ($lines -join "`n") + "`n-----END $Label-----`n"
}

function New-BenchRsaKey {
    <# Exportable ephemeral CNG RSA key: PKCS#8 export works on .NET Framework 4.7.2+ (PS 5.1) and on PS 7 (Windows). #>
    param([int]$Bits)
    $p = New-Object Security.Cryptography.CngKeyCreationParameters
    $p.ExportPolicy = [Security.Cryptography.CngExportPolicies]::AllowPlaintextExport
    $p.Parameters.Add((New-Object Security.Cryptography.CngProperty -ArgumentList 'Length', ([BitConverter]::GetBytes([int]$Bits)), ([Security.Cryptography.CngPropertyOptions]::None)))
    $k = [Security.Cryptography.CngKey]::Create([Security.Cryptography.CngAlgorithm]::Rsa, [NullString]::Value, $p)
    New-Object Security.Cryptography.RSACng -ArgumentList $k
}

function New-BenchTlsMaterial {
    <# In memory: lab CA (RSA 3072, 1 year, self-signed) and a server certificate signed by it (RSA 2048,
       SAN mongo-01..03 + localhost, serverAuth + clientAuth for replica-set member connections).
       Returns @{ ca = <CA cert PEM>; serverPem = <server cert PEM + PKCS#8 key PEM> }. The CA key is discarded. #>
    $x = 'System.Security.Cryptography.X509Certificates'
    $sha = [Security.Cryptography.HashAlgorithmName]::SHA256
    $pad = [Security.Cryptography.RSASignaturePadding]::Pkcs1
    $now = [DateTimeOffset]::UtcNow.AddMinutes(-10)
    $caKey = New-BenchRsaKey -Bits 3072
    $srvKey = New-BenchRsaKey -Bits 2048
    try {
        $caReq = New-Object "$x.CertificateRequest" -ArgumentList 'CN=docdb-repro bench lab CA, O=docdb-repro', $caKey, $sha, $pad
        $caReq.CertificateExtensions.Add((New-Object "$x.X509BasicConstraintsExtension" -ArgumentList $true, $false, 0, $true))
        $caReq.CertificateExtensions.Add((New-Object "$x.X509KeyUsageExtension" -ArgumentList ([Security.Cryptography.X509Certificates.X509KeyUsageFlags]'KeyCertSign, CrlSign'), $true))
        $caReq.CertificateExtensions.Add((New-Object "$x.X509SubjectKeyIdentifierExtension" -ArgumentList $caReq.PublicKey, $false))
        $ca = $caReq.CreateSelfSigned($now, $now.AddYears(1))

        $srvReq = New-Object "$x.CertificateRequest" -ArgumentList 'CN=mongo-bench, O=docdb-repro', $srvKey, $sha, $pad
        $srvReq.CertificateExtensions.Add((New-Object "$x.X509BasicConstraintsExtension" -ArgumentList $false, $false, 0, $true))
        $srvReq.CertificateExtensions.Add((New-Object "$x.X509KeyUsageExtension" -ArgumentList ([Security.Cryptography.X509Certificates.X509KeyUsageFlags]'DigitalSignature, KeyEncipherment'), $true))
        $eku = New-Object Security.Cryptography.OidCollection
        [void]$eku.Add((New-Object Security.Cryptography.Oid -ArgumentList '1.3.6.1.5.5.7.3.1'))
        [void]$eku.Add((New-Object Security.Cryptography.Oid -ArgumentList '1.3.6.1.5.5.7.3.2'))
        $srvReq.CertificateExtensions.Add((New-Object "$x.X509EnhancedKeyUsageExtension" -ArgumentList $eku, $false))
        $san = New-Object "$x.SubjectAlternativeNameBuilder"
        foreach ($n in 'mongo-01', 'mongo-02', 'mongo-03', 'localhost') { $san.AddDnsName($n) }
        $srvReq.CertificateExtensions.Add($san.Build($false))
        $srvReq.CertificateExtensions.Add((New-Object "$x.X509SubjectKeyIdentifierExtension" -ArgumentList $srvReq.PublicKey, $false))
        $serial = New-Object byte[] 16
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($serial)
        $serial[0] = $serial[0] -band 0x7F
        $srv = $srvReq.Create($ca, $now, $now.AddYears(1).AddDays(-1), $serial)

        $keyDer = $srvKey.Key.Export([Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob)
        @{
            ca        = (ConvertTo-Pem -Der $ca.RawData -Label 'CERTIFICATE')
            serverPem = (ConvertTo-Pem -Der $srv.RawData -Label 'CERTIFICATE') + (ConvertTo-Pem -Der $keyDer -Label 'PRIVATE KEY')
        }
    }
    finally { $caKey.Dispose(); $srvKey.Dispose() }
}

function Get-BenchSecrets {
    <# Benchmark secrets, DPAPI-encrypted (current user) next to secrets.clixml in %LOCALAPPDATA%\docdb-repro (not OneDrive).
       Created on first use: MongoDB admin password, replica-set keyfile (756 random bytes, base64), lab CA certificate
       and server certificate + key (PEM). The CA private key is not kept: rotate by deleting bench-secrets.clixml
       and redeploying (then reinstall the CA on the client VMs; deploy-bench.ps1 does that). #>
    if (-not (Test-Path $script:BenchSecretsFile)) {
        New-Item -ItemType Directory -Force (Split-Path $script:BenchSecretsFile) | Out-Null
        $tls = New-BenchTlsMaterial
        $kb = New-Object byte[] 756
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($kb)
        @{
            mongoAdminPassword = (ConvertTo-SecureString (New-ReproPassword) -AsPlainText -Force)
            mongoKeyfile       = (ConvertTo-SecureString ([Convert]::ToBase64String($kb)) -AsPlainText -Force)
            mongoTlsPem        = (ConvertTo-SecureString $tls.serverPem -AsPlainText -Force)
            mongoTlsCa         = (ConvertTo-SecureString $tls.ca -AsPlainText -Force)
        } | Export-Clixml -Path $script:BenchSecretsFile
        Write-OpsLog -Message 'Generated benchmark secrets: MongoDB admin password, keyfile, lab CA + server certificate (DPAPI-encrypted under %LOCALAPPDATA%\docdb-repro; Key Vault after deploy).'
    }
    $s = Import-Clixml $script:BenchSecretsFile
    $h = @{}
    foreach ($k in $s.Keys) { $h[$k] = ConvertFrom-ReproSecureString $s[$k] }
    return $h
}

function New-BenchParamFile {
    <# Non-secret bench.bicep parameter values + DPAPI secrets -> temp parameters file in %TEMP% (not OneDrive).
       Caller must delete it (finally). #>
    param([hashtable]$Values)
    $sec = Get-ReproSecrets
    $b = Get-BenchSecrets
    $params = [ordered]@{}
    foreach ($k in $Values.Keys) { $params[$k] = @{ value = $Values[$k] } }
    $params['docdbAdminPassword'] = @{ value = $sec.docdbAdminPassword }
    $params['vmAdminPassword'] = @{ value = $sec.vmAdminPassword }
    foreach ($k in 'mongoAdminPassword', 'mongoKeyfile', 'mongoTlsPem', 'mongoTlsCa') { $params[$k] = @{ value = $b[$k] } }
    $doc = [ordered]@{
        '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = $params
    }
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("bench-params-{0}.json" -f [guid]::NewGuid().ToString('N'))
    [IO.File]::WriteAllText($tmp, ($doc | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding $false))
    return $tmp
}

function ConvertTo-UtcDate {
    param($Value)
    if ($null -eq $Value -or "$Value" -eq '') { return $null }
    if ($Value -is [DateTime]) { return $Value.ToUniversalTime() }
    [DateTimeOffset]::Parse("$Value", [Globalization.CultureInfo]::InvariantCulture).UtcDateTime
}

function Get-BenchState {
    <# Current benchmark resources: cluster (or $null), MongoDB VMs, Premium SSD v2 data disks, Key Vault name / lab suffix. #>
    param([hashtable]$Cfg)
    $rg = $Cfg.REPRO_RESOURCE_GROUP
    $kv = @(Invoke-Az @('keyvault', 'list', '-g', $rg, '--query', '[].name') | Where-Object { $_ })
    if ($kv.Count -ne 1) { throw "Expected exactly 1 Key Vault in the RG, found $($kv.Count)." }
    $disks = @(Invoke-Az @('disk', 'list', '-g', $rg, '--query', "[?tags.benchPart=='true' && sku.name=='PremiumV2_LRS'].{name:name, id:id, iops:diskIOPSReadWrite, mbps:diskMBpsReadWrite, created:timeCreated, state:diskState, managedBy:managedBy}") | Where-Object { $_ }) | Sort-Object name
    [pscustomobject]@{
        Cluster      = (Get-ReproCluster -Cfg $Cfg -Bench -AllowMissing)
        MongoVms     = @(Get-ReproVms -Cfg $Cfg | Where-Object { $_ -and $_.role -eq 'mongo' })
        Disks        = $disks
        KeyVaultName = $kv[0]
        Suffix       = ($kv[0] -replace '^kv-repro-', '')
    }
}

function Get-VmSkuInfo {
    <# vCPUs, quota family and zone availability per VM size in the lab region (Resource SKUs API). #>
    param([hashtable]$Cfg, [string[]]$Sizes)
    $resp = Invoke-Az @('rest', '--method', 'get', '--url', "https://management.azure.com/subscriptions/$($Cfg.REPRO_SUBSCRIPTION_ID)/providers/Microsoft.Compute/skus?api-version=2021-07-01&`$filter=location eq '$($Cfg.REPRO_LOCATION)'")
    $skus = @($resp.value | Where-Object { $_.resourceType -eq 'virtualMachines' })
    $h = @{}
    foreach ($s in ($Sizes | Select-Object -Unique)) {
        $sku = $skus | Where-Object { $_.name -eq $s } | Select-Object -First 1
        if (-not $sku) { $h[$s] = $null; continue }
        $zones = @($sku.locationInfo | ForEach-Object { $_.zones } | Where-Object { $_ })
        $zoneBlocked = @($sku.restrictions | Where-Object { $_.type -eq 'Zone' } | ForEach-Object { $_.restrictionInfo.zones } | Where-Object { $_ })
        $h[$s] = [pscustomobject]@{
            Name          = $s
            VCpus         = [int](($sku.capabilities | Where-Object { $_.name -eq 'vCPUs' }).value)
            Family        = $sku.family
            Zones         = @($zones | Where-Object { $zoneBlocked -notcontains $_ })
            LocationBlock = @($sku.restrictions | Where-Object { $_.type -eq 'Location' }).Count -gt 0
        }
    }
    return $h
}

function Test-BenchVcpuQuota {
    <# Regional vCPU quota (az vm list-usage): extra vCPUs per family must fit the family quota and the regional total.
       Deallocated VMs do not count in usage, so starting them needs quota too. Logs every check; returns $true if all fit. #>
    param([hashtable]$Cfg, [hashtable]$NeedByFamily)
    $usage = Invoke-Az @('vm', 'list-usage', '-l', $Cfg.REPRO_LOCATION)
    $total = 0
    foreach ($v in $NeedByFamily.Values) { $total += [int]$v }
    $checks = @($NeedByFamily.Keys | ForEach-Object { @{ n = $_; need = [int]$NeedByFamily[$_] } }) + @(@{ n = 'cores'; need = $total })
    $ok = $true
    foreach ($c in $checks) {
        $u = $usage | Where-Object { $_.name.value -eq $c.n } | Select-Object -First 1
        if (-not $u) { Write-OpsLog -Level WARN -Message "vCPU quota $($c.n): not listed by az vm list-usage."; continue }
        $free = [int]$u.limit - [int]$u.currentValue
        if ($free -lt $c.need) { Write-OpsLog -Level FAIL -Message "vCPU quota $($c.n): need $($c.need), free $free (used $($u.currentValue) of $($u.limit))."; $ok = $false }
        else { Write-OpsLog -Message "vCPU quota $($c.n): need $($c.need), free $free (used $($u.currentValue) of $($u.limit)). OK" }
    }
    return $ok
}

function Get-BenchDiskLog {
    if (-not (Test-Path $script:BenchDiskLog)) { return @() }
    @(Get-Content -Raw -Encoding UTF8 $script:BenchDiskLog | ConvertFrom-Json | ForEach-Object { $_ } | Where-Object { $_ })
}

function Add-BenchDiskLog {
    <# Appends one performance change per disk to .state/bench-disk-changes.<config>.local.json (git-ignored). #>
    param([string]$Disk, [int]$Iops, [int]$MBps, [string]$Action)
    $log = @(Get-BenchDiskLog)
    $log += [pscustomobject]@{ disk = $Disk; utc = [DateTime]::UtcNow.ToString('o'); iops = $Iops; mbps = $MBps; action = $Action }
    New-Item -ItemType Directory -Force (Split-Path $script:BenchDiskLog) | Out-Null
    ConvertTo-Json -InputObject $log -Depth 4 | Set-Content -Encoding UTF8 $script:BenchDiskLog
}

function Get-BenchDiskChangeCount {
    <# Performance changes of one Premium SSD v2 disk in the last 24 h: logged changes + 1 if the disk was created
       within 24 h (creation counts as one). Azure allows 4 per 24 h. #>
    param($Disk)
    $since = [DateTime]::UtcNow.AddHours(-24)
    $n = @(Get-BenchDiskLog | Where-Object { $_.disk -eq $Disk.name -and $_.action -ne 'create' -and (ConvertTo-UtcDate $_.utc) -gt $since }).Count
    $created = ConvertTo-UtcDate $Disk.created
    if ($created -and $created -gt $since) { $n++ }
    return $n
}

function Invoke-BenchMongosh {
    <# Runs JavaScript with mongosh on a MongoDB node through run-command (bench-mongosh helper installed by
       mongo-setup.sh; the admin password is read ON the node from Key Vault). Lines printed as 'BENCHJSON <json>'
       are returned as objects; -Raw returns the whole output. #>
    param([hashtable]$Cfg, [string]$VmName, [string]$Js, [switch]$NoAuth, [switch]$Raw)
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Js))
    $flag = if ($NoAuth) { '--noauth ' } else { '' }
    $out = Invoke-LinuxVmScript -Cfg $Cfg -VmName $VmName -Script ("/usr/local/sbin/bench-mongosh {0}""`$(echo {1} | base64 -d)""" -f $flag, $b64)
    if ($Raw) { return $out }
    $objs = @(foreach ($l in ("$out" -split "`n")) { if ($l -match '^BENCHJSON (.*)$') { $Matches[1] | ConvertFrom-Json } })
    if ($objs.Count -eq 0) {
        $t = "$out".Trim()
        throw "mongosh on $VmName returned no result: $($t.Substring(0, [Math]::Min(600, $t.Length)))"
    }
    return $objs
}
function Get-BenchDeployValues {
    <# bench.bicep parameter values that reproduce the CURRENT benchmark (tier, HA, node count, VM size, disk IOPS/MB/s),
       so that a redeployment changes nothing else. Defaults (plan day 1) when nothing exists yet. #>
    param([hashtable]$Cfg, $State)
    $p = Get-ReproParameters
    $v = @{
        location       = $Cfg.REPRO_LOCATION
        suffix         = $State.Suffix
        keyVaultName   = $State.KeyVaultName
        docdbAdminUser = $(if ($p.docdbAdminUser) { $p.docdbAdminUser } else { 'reproadmin' })
        vmAdminUser    = $(if ($p.vmAdminUser) { $p.vmAdminUser } else { 'reproadmin' })
        docdbTier      = 'M50'
        docdbHaMode    = 'Disabled'
        mongoNodeCount = 1
        mongoVmSize    = $script:BenchMongoSizeByTier['M50']
        mongoDiskIops  = 15200
        mongoDiskMBps  = 360
        mongoZones     = @($script:BenchMongoZones)
    }
    if ($State.Cluster) { $v.docdbTier = $State.Cluster.Tier; $v.docdbHaMode = $State.Cluster.HaMode }
    $m1 = $State.MongoVms | Where-Object { $_.name -eq 'mongo-01' } | Select-Object -First 1
    if ($m1) { $v.mongoVmSize = $m1.size }
    if ($State.MongoVms.Count -gt 0) { $v.mongoNodeCount = $State.MongoVms.Count }
    # Existing VMs keep their zone (a VM / disk zone cannot change).
    foreach ($z in @(Invoke-Az @('vm', 'list', '-g', $Cfg.REPRO_RESOURCE_GROUP, '--query', "[?tags.reproRole=='mongo'].{n:name, z:zones[0]}") | Where-Object { $_ })) {
        if ($z.n -match '^mongo-0([1-3])$' -and $z.z) { $v.mongoZones[[int]$Matches[1] - 1] = "$($z.z)" }
    }
    $d1 = $State.Disks | Where-Object { $_.name -eq 'datadisk-mongo-01' } | Select-Object -First 1
    if ($d1) { $v.mongoDiskIops = [int]$d1.iops; $v.mongoDiskMBps = [int]$d1.mbps }
    return $v
}

function Invoke-BenchDeployment {
    <# Deploys infra/bench.bicep into the lab RG: what-if, confirmation (type DEPLOY unless -Yes), deployment.
       Secrets go through a temp parameters file in %TEMP% that is always deleted. Returns the deployment
       outputs, or $null for -WhatIfOnly / not confirmed. #>
    param([hashtable]$Cfg, [hashtable]$Values, [switch]$WhatIfOnly, [switch]$Yes, [string]$CostNote = '')
    $rg = $Cfg.REPRO_RESOURCE_GROUP
    $tmp = New-BenchParamFile -Values $Values
    try {
        Write-OpsLog -Message 'Running what-if for infra/bench.bicep (no changes are made).'
        az deployment group what-if -g $rg -n repro-bench -f $script:BenchTemplate -p "@$tmp" --only-show-errors | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'what-if failed.' }
        if ($WhatIfOnly) { Write-OpsLog -Level RESULT -Message 'What-if only: nothing deployed.'; return $null }
        if (-not $Yes) {
            Write-Host ''
            if ($CostNote) { Write-Host $CostNote -ForegroundColor Yellow }
            $answer = Read-Host 'Type DEPLOY to continue'
            if ($answer -cne 'DEPLOY') { Write-OpsLog -Level WARN -Message 'Not confirmed; nothing deployed.'; return $null }
        }
        $t0 = Get-Date
        Write-OpsLog -Message ("bench.bicep deployment started (DocumentDB {0} HA {1}; MongoDB {2} x {3}; disk {4} IOPS / {5} MB/s)." -f $Values.docdbTier, $Values.docdbHaMode, $Values.mongoNodeCount, $Values.mongoVmSize, $Values.mongoDiskIops, $Values.mongoDiskMBps)
        $out = Invoke-Az @('deployment', 'group', 'create', '-g', $rg, '-n', 'repro-bench', '-f', $script:BenchTemplate, '-p', "@$tmp")
        Write-OpsLog -Level RESULT -Message ("bench.bicep deployment succeeded in {0:hh\:mm\:ss}." -f ((Get-Date) - $t0))
        return $out.properties.outputs
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
}