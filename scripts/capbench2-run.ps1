<#
.SYNOPSIS
    Unattended follow-up capacity test (docs\capbench-design.ko.md sections 13-14) run ON vm-probe by a SYSTEM scheduled
    task. Uses only the probe's managed identity (Contributor on the capbench2 RG, Key Vault Secrets User on its vault).
    Does not depend on an operator session.

.DESCRIPTION
    -Phase run (default, task "Capbench2-Run" at 06:30 KST):
      06:30  cancel check -> start the 4 load VMs -> update the repo + build on them -> check port range and lab CA.
      07:00  cancel check (resource-group tag capbench-run = cancel -> no tests, cleanup only) -> section 14 order:
             M50 (gate, A, B mode a, B mode b) -> MongoDB (gate, A, Ba, Bb) -> M60 (tier change, A, Ba, Bb) -> M80 (same).
             Before every test the estimated duration is checked against -EndKst; tests that do not fit are recorded as
             "시간 부족으로 미시험". At -EndKst a running test is stopped.
      Then:  copy raw logs from the load VMs (SMB, read-only shares), Azure Monitor metrics, Log Analytics export,
             delete load VMs, MongoDB VM, DocumentDB cluster and every other non-network resource except vm-probe;
             verify the deletion. Results and logs stay on vm-probe (L:\capbench2).
    -Phase watchdog (task "Capbench2-Watchdog" at 16:05 KST): if the run did not finish its cleanup, stops it and runs
      the cleanup.
    Progress: L:\capbench2\status.json (start time, current configuration / test / stage, last error) and status.log.
    Connection strings are never written to disk: the bench reads them from Key Vault with the VM's managed identity.
#>
[CmdletBinding()]
param(
    [ValidateSet('run', 'watchdog', 'cleanup')][string]$Phase = 'run',
    [string]$PrepKst = '2027-01-01T06:30:00',
    [string]$StartKst = '2027-01-01T07:00:00',
    [string]$EndKst = '2027-01-01T16:00:00',
    [string]$Branch = 'capbench2-20270101',
    [string]$Out = 'L:\capbench2',
    [switch]$NoCleanup
)

$env:REPRO_CONFIG = 'capbench2'
$env:AZURE_CONFIG_DIR = 'C:\capbench2-az'
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
. C:\repro\scripts\common.ps1
$ErrorActionPreference = 'Continue'
$inv = [Globalization.CultureInfo]::InvariantCulture
$kstZone = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
function KstToUtc([string]$s) { [TimeZoneInfo]::ConvertTimeToUtc([DateTime]::ParseExact($s, 'yyyy-MM-ddTHH:mm:ss', $inv), $kstZone) }
$prepUtc = KstToUtc $PrepKst; $startUtc = KstToUtc $StartKst; $endUtc = KstToUtc $EndKst
$LoadVms = 'vm-load-01', 'vm-load-02', 'vm-load-03', 'vm-load-04'
New-Item -ItemType Directory -Force $Out, "$Out\raw", "$Out\metrics", "$Out\jobs" | Out-Null

# ---------------------------------------------------------------- status
$statusFile = Join-Path $Out 'status.json'
$st = if (Test-Path $statusFile) { Get-Content -Raw -Encoding UTF8 $statusFile | ConvertFrom-Json } else { $null }
$S = [ordered]@{
    runStartedKst = $(if ($st -and $st.runStartedKst) { $st.runStartedKst } else { $null })
    phase = ''; config = ''; test = ''; stage = ''; lastError = $(if ($st) { $st.lastError } else { $null })
    commit = $(if ($st) { $st.commit } else { $null }); updatedKst = ''
    tests = [System.Collections.ArrayList]@($(if ($st -and $st.tests) { $st.tests } else { @() }))
    cleanup = $(if ($st) { $st.cleanup } else { $null })
}
function Now-Kst { [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kstZone).ToString('yyyy-MM-dd HH:mm:ss') }
function Save-Status {
    $S.updatedKst = Now-Kst
    for ($i = 0; $i -lt 5; $i++) { try { [IO.File]::WriteAllText($statusFile, ($S | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false)); break } catch { Start-Sleep 1 } }
}
function Log([string]$msg, [switch]$Err) {
    $line = '{0} KST [{1}] {2}' -f (Now-Kst), $(if ($Err) { 'ERROR' } else { 'INFO' }), $msg
    Add-Content -Encoding UTF8 -Path (Join-Path $Out 'status.log') -Value $line
    Write-Host $line
    if ($Err) { $S.lastError = "$(Now-Kst) $msg" }
    Save-Status
}
function Set-Progress([string]$phase, [string]$config = $S.config, [string]$test = '', [string]$stage = '') {
    $S.phase = $phase; $S.config = $config; $S.test = $test; $S.stage = $stage; Save-Status
}

# ---------------------------------------------------------------- Azure
$cfg = $null
function Connect-Mi {
    for ($i = 0; $i -lt 5; $i++) {
        az login --identity --only-show-errors -o none 2>&1 | Out-Null
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep 20
    }
    $script:cfg = Import-ReproEnv
    Set-ReproContext -Cfg $script:cfg
}
function Test-Cancel {
    $g = az group show -n $cfg.REPRO_RESOURCE_GROUP -o json --only-show-errors 2>$null | Out-String | ConvertFrom-Json
    return ($g -and $g.tags -and "$($g.tags.'capbench-run')" -eq 'cancel')
}
function Wait-Until([DateTime]$utc) { while ([DateTime]::UtcNow -lt $utc) { Start-Sleep -Seconds ([Math]::Min(30, [Math]::Max(1, ($utc - [DateTime]::UtcNow).TotalSeconds))) } }
function Get-PowerStates {
    $r = @{}
    foreach ($v in (az vm list -g $cfg.REPRO_RESOURCE_GROUP -d --query '[].{n:name,p:powerState}' -o json --only-show-errors | Out-String | ConvertFrom-Json)) { $r[$v.n] = $v.p }
    return $r
}

# ---------------------------------------------------------------- load-VM shares (read-only SMB, VNet only)
$script:shares = @{}
function Connect-Shares {
    $pw = (az keyvault secret show --vault-name $script:kvName -n vm-admin-password --query value -o tsv --only-show-errors).Trim()
    $user = (Get-ReproParametersSafe).vmAdminUser
    foreach ($v in $LoadVms) {
        foreach ($sh in 'repro-l', 'repro-jobs') {
            $p = "\\$v\$sh"
            Remove-SmbMapping -RemotePath $p -Force -ErrorAction SilentlyContinue
            try { New-SmbMapping -RemotePath $p -UserName "$v\$user" -Password $pw -ErrorAction Stop | Out-Null; $script:shares["$v|$sh"] = $p }
            catch { Log "SMB $p failed: $($_.Exception.Message)" -Err }
        }
    }
    $pw = $null
}
function Get-ReproParametersSafe { @{ vmAdminUser = 'reproadmin' } }
function Copy-Raw {
    foreach ($v in $LoadVms) {
        foreach ($pair in @(@('repro-l', 'repro-logs'), @('repro-jobs', ''))) {
            $src = "\\$v\$($pair[0])" + $(if ($pair[1]) { "\$($pair[1])" } else { '' })
            $dst = Join-Path $Out "raw\$v\$($pair[0])"
            if (Test-Path $src) { robocopy $src $dst /E /R:2 /W:5 /NP /NFL /NDL /NJH /NJS | Out-Null }
        }
    }
}

# ---------------------------------------------------------------- jobs on the load VMs
function Start-LoadJobs([hashtable]$jobs) {
    # jobs: vm -> @{ name; cmd }. Runs scripts\start-vm-job.ps1 for every VM in parallel.
    $ps = foreach ($v in $jobs.Keys) {
        Start-Job -ArgumentList $v, $jobs[$v].name, $jobs[$v].cmd, $Branch -ScriptBlock {
            param($vm, $name, $cmd, $branch)
            $env:REPRO_CONFIG = 'capbench2'
            & C:\repro\scripts\start-vm-job.ps1 -VmName $vm -Name $name -Branch $branch -Command $cmd *>&1 | Out-String
        }
    }
    $null = $ps | Wait-Job -Timeout 420
    $o = ($ps | Receive-Job -ErrorAction SilentlyContinue | Out-String)
    $ps | Remove-Job -Force
    return $o
}
function Get-JobDone([string]$vm, [string]$name) {
    $f = "\\$vm\repro-l\repro-logs\jobs\job-$vm.log"
    if (-not (Test-Path $f)) { return $null }
    $m = Select-String -Path $f -Pattern ("JOB-DONE {0} exit=(\S*)" -f [regex]::Escape($name)) | Select-Object -Last 1
    if ($m) { return $m.Matches[0].Groups[1].Value } else { return $null }
}
function Stop-LoadJobs([string[]]$vms, [string]$name) {
    $s = @"
Get-ScheduledTask -TaskName 'Repro-$name' -ErrorAction SilentlyContinue | Stop-ScheduledTask -ErrorAction SilentlyContinue
foreach (`$p in @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'")) { Stop-Process -Id `$p.ProcessId -Force -ErrorAction SilentlyContinue }
'stopped'
"@
    $r = Invoke-VmScriptParallel -Cfg $cfg -VmNames $vms -Script $s
    Log ("Stopped job $name on " + ($vms -join ',') + ': ' + (($r.Values | ForEach-Object { "$_".Trim() }) -join ' / '))
}
function Invoke-Test {
    <# Runs one bench command on the given VMs (multi-VM: shared --start-utc / --run-key). Returns exit code or 'timeout'. #>
    param([string]$Config, [string]$Name, [string]$BenchArgs, [string[]]$Vms, [int]$EstMin, [switch]$Multi)
    $Name = "$($Name)-$((Get-Date).ToString('HHmm'))"
    if ([DateTime]::UtcNow.AddMinutes($EstMin + 5) -gt $endUtc) {
        Log "$Config $Name skipped: 시간 부족으로 미시험 (estimate $EstMin min)."
        [void]$S.tests.Add([ordered]@{ config = $Config; test = $Name; result = '시간 부족으로 미시험'; estMin = $EstMin }); Save-Status
        return 'skipped'
    }
    Set-Progress -phase 'test' -config $Config -test $Name
    $startAt = [DateTime]::UtcNow.AddMinutes(4).ToString('yyyy-MM-ddTHH:mm:00Z')
    $runKey = "$Name-$((Get-Date).ToString('MMddHHmm'))"
    $jobs = @{}
    for ($i = 0; $i -lt $Vms.Count; $i++) {
        $multiArgs = if ($Multi) { " --start-utc $startAt --run-key $runKey --load-vm-count $($Vms.Count) --vm-index $($i + 1)" } else { '' }
        $jobs[$Vms[$i]] = @{ name = $Name; cmd = "`$env:REPRO_CODE_COMMIT='$($S.commit)'; dotnet run -c Release --no-build --project src\Repro.Bench -- $BenchArgs --ha off --deadline-kst none$multiArgs" }
    }
    $t0 = [DateTime]::UtcNow
    Log "$Config $Name start (VMs $($Vms -join ','); $BenchArgs$(if ($Multi) { "; start $startAt" }))."
    $o = Start-LoadJobs $jobs
    $missing = @($Vms | Where-Object { ($o -notmatch ("Started job '{0}' on {1}\." -f [regex]::Escape($Name), [regex]::Escape($_))) -and -not (Test-Path "\\$_\repro-jobs\$Name.log") })
    if ($missing) {
        Log "$Config $Name launch not confirmed on $($missing -join ','); retrying once." -Err
        $retry = @{}; foreach ($v in $missing) { $retry[$v] = $jobs[$v] }
        $o += Start-LoadJobs $retry
    }
    Add-Content -Encoding UTF8 (Join-Path $Out "jobs\$Name.launch.txt") $o
    $seen = 0; $done = @{}; $result = $null
    $hardStop = $t0.AddMinutes([Math]::Max(30, $EstMin * 2))
    while ($true) {
        Start-Sleep 30
        foreach ($v in $Vms) { if (-not $done.ContainsKey($v)) { $rc = Get-JobDone $v $Name; if ($null -ne $rc) { $done[$v] = $rc } } }
        $lead = "\\$($Vms[0])\repro-jobs\$Name.log"
        if (Test-Path $lead) {
            $lines = @(Select-String -Path $lead -Pattern 'stage \d+ \(target|Test [AB]|gate|GATE|ceiling' -ErrorAction SilentlyContinue)
            for ($k = $seen; $k -lt $lines.Count; $k++) { Log "  [$($Vms[0])] $($lines[$k].Line.Trim())"; $S.stage = $lines[$k].Line.Trim() }
            $seen = $lines.Count
        }
        if ($done.Count -eq $Vms.Count) { $result = ($done.Values | Sort-Object -Descending | Select-Object -First 1); break }
        if ([DateTime]::UtcNow -gt $endUtc -or [DateTime]::UtcNow -gt $hardStop) {
            Log "$Config $Name exceeded $(if ([DateTime]::UtcNow -gt $endUtc) { "end time $EndKst KST" } else { "hard limit $([int]($hardStop - $t0).TotalMinutes) min" }); stopping." -Err
            Stop-LoadJobs -vms $Vms -name $Name; $result = 'timeout'; break
        }
    }
    foreach ($v in $Vms) { $f = "\\$v\repro-jobs\$Name.log"; if (Test-Path $f) { Copy-Item $f (Join-Path $Out "jobs\$Name.$v.log") -Force } }
    $t1 = [DateTime]::UtcNow
    $summary = @()
    $lf = Join-Path $Out "jobs\$Name.$($Vms[0]).log"
    if (Test-Path $lf) { $summary = @(Select-String -Path $lf -Pattern 'Test [AB].*:|GATE|gate .*(PASS|FAIL)|ceiling' | Select-Object -Last 4 | ForEach-Object { $_.Line.Trim() }) }
    [void]$S.tests.Add([ordered]@{ config = $Config; test = $Name; args = $BenchArgs; startUtc = $t0.ToString('o'); endUtc = $t1.ToString('o'); exit = "$result"; summary = $summary })
    Log "$Config $Name done: exit $result ($([int]($t1 - $t0).TotalMinutes) min). $($summary -join ' | ')"
    return "$result"
}

# ---------------------------------------------------------------- metrics, export, cleanup
function Save-Metrics([string]$Config, [string]$ResourceId, [string]$Tier, [DateTime]$From, [DateTime]$To) {
    $csv = Join-Path $Out "metrics\stages-$Config.csv"
    "name,startUtc,endUtc`n$Config-window,$($From.ToString('yyyy-MM-ddTHH:mm:ssZ')),$($To.ToString('yyyy-MM-ddTHH:mm:ssZ'))" | Set-Content -Encoding ascii $csv
    $a = @{ ResourceId = $ResourceId; Stages = $csv; Commit = $S.commit.Substring(0, 12); Name = $Config; OutDir = (Join-Path $Out 'metrics') }
    if ($Tier) { $a.Tier = $Tier }
    try { & C:\repro\scripts\capbench-metrics.ps1 @a *>&1 | Out-File -Append -Encoding utf8 (Join-Path $Out 'metrics\metrics.log'); Log "Metrics saved: $Config ($($a.Stages))." }
    catch { Log "Metrics $Config failed: $($_.Exception.Message)" -Err }
}

function Invoke-Cleanup {
    Set-Progress -phase 'cleanup' -config '' -test ''
    if ($NoCleanup) { Log 'NoCleanup set: resources left as they are.'; return }
    try { Copy-Raw; Log 'Raw logs copied from the load VMs.' } catch { Log "Copy-Raw failed: $($_.Exception.Message)" -Err }
    try {
        & C:\repro\scripts\bench-export.ps1 -OutFile (Join-Path $Out 'export-all.json') *>&1 | Out-File -Append -Encoding utf8 (Join-Path $Out 'export.log')
        Log 'Log Analytics export saved.'
    } catch { Log "Export failed: $($_.Exception.Message)" -Err }
    $rg = $cfg.REPRO_RESOURCE_GROUP
    $keepTypes = 'Microsoft.Network/virtualNetworks', 'Microsoft.Network/networkSecurityGroups', 'Microsoft.Network/natGateways',
        'Microsoft.Network/publicIPAddresses', 'Microsoft.Network/bastionHosts', 'Microsoft.Network/privateDnsZones',
        'Microsoft.Network/privateDnsZones/virtualNetworkLinks'
    function Test-Keep($r) {
        if ($r.type -in $keepTypes) { return $true }
        if ($r.name -match '(^|/|-)vm-probe($|/)' -or $r.name -in 'nic-vm-probe', 'osdisk-vm-probe', 'logdisk-vm-probe') { return $true }
        return $false
    }
    $before = az resource list -g $rg -o json --only-show-errors | Out-String | ConvertFrom-Json
    $before | Select-Object name, type | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $Out 'cleanup-before.json')
    # 1. VMs (their OS / data disks and NICs have deleteOption Delete), 2. cluster, 3. the rest.
    $vmDel = @($LoadVms + 'mongo-01' | Where-Object { $_ -in $before.name })
    if ($vmDel) {
        Log "Deleting VMs: $($vmDel -join ', ')."
        az vm delete --ids @($vmDel | ForEach-Object { "/subscriptions/$($cfg.REPRO_SUBSCRIPTION_ID)/resourceGroups/$rg/providers/Microsoft.Compute/virtualMachines/$_" }) --yes --only-show-errors 2>&1 | Out-Null
    }
    $cl = @($before | Where-Object { $_.type -eq 'Microsoft.DocumentDB/mongoClusters' })
    foreach ($c in $cl) { Log "Deleting cluster $($c.name)."; az resource delete --ids $c.id --only-show-errors 2>&1 | Out-Null }
    for ($round = 1; $round -le 6; $round++) {
        $now = az resource list -g $rg -o json --only-show-errors | Out-String | ConvertFrom-Json
        $del = @($now | Where-Object { -not (Test-Keep $_) })
        if ($del.Count -eq 0) { break }
        Log "Cleanup round ${round}: deleting $($del.Count) resource(s): $((($del | ForEach-Object { "$($_.type.Split('/')[-1])/$($_.name)" }) -join ', '))."
        # Children (extensions, DCR associations) go with their parents; delete leaf-first by retrying.
        foreach ($r in ($del | Sort-Object { $_.type -like '*privateEndpoints*' } -Descending)) { az resource delete --ids $r.id --only-show-errors 2>&1 | Out-Null }
        Start-Sleep 30
    }
    $after = az resource list -g $rg -o json --only-show-errors | Out-String | ConvertFrom-Json
    $left = @($after | Where-Object { -not (Test-Keep $_) })
    $after | Select-Object name, type | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $Out 'cleanup-after.json')
    $S.cleanup = [ordered]@{
        finishedKst = Now-Kst; kept = @($after | ForEach-Object { "$($_.type)/$($_.name)" })
        notDeleted = @($left | ForEach-Object { "$($_.type)/$($_.name)" }); verified = ($left.Count -eq 0)
    }
    if ($left.Count -eq 0) { Log "Cleanup verified: only vm-probe and network resources remain ($($after.Count))." }
    else { Log "Cleanup incomplete: $($left.Count) resource(s) not deleted: $($S.cleanup.notDeleted -join ', ')." -Err }
    Set-Content -Path (Join-Path $Out 'cleanup.done') -Value (Now-Kst)
    Set-Progress -phase 'done' -config '' -test ''
}

# ---------------------------------------------------------------- phases
if ($Phase -eq 'watchdog') {
    if (Test-Path (Join-Path $Out 'cleanup.done')) { return }
    Connect-Mi
    $script:kvName = (az keyvault list -g $cfg.REPRO_RESOURCE_GROUP --query '[0].name' -o tsv --only-show-errors)
    Log 'Watchdog: cleanup not done at 16:05; stopping the run task and cleaning up.' -Err
    Stop-ScheduledTask -TaskName 'Capbench2-Run' -ErrorAction SilentlyContinue
    $ps = Get-PowerStates
    $running = @($LoadVms | Where-Object { $ps[$_] -eq 'VM running' })
    if ($running) { Connect-Shares; Stop-LoadJobs -vms $running -name '*' }
    Invoke-Cleanup
    return
}

try {
    Connect-Mi
    $script:kvName = (az keyvault list -g $cfg.REPRO_RESOURCE_GROUP --query '[0].name' -o tsv --only-show-errors)
    if ($Phase -eq 'cleanup') { $ps = Get-PowerStates; if (@($LoadVms | Where-Object { $ps[$_] -eq 'VM running' })) { Connect-Shares }; Invoke-Cleanup; return }

    $S.runStartedKst = Now-Kst
    Set-Progress -phase 'prep' -config ''
    Wait-Until $prepUtc
    git -C C:\repro fetch -q origin $Branch 2>&1 | Out-Null
    git -C C:\repro checkout -q -B $Branch "origin/$Branch" 2>&1 | Out-Null
    $S.commit = (git -C C:\repro rev-parse HEAD).Trim()
    Log "Run task started. Commit $($S.commit). Plan: prep $PrepKst, tests $StartKst, end $EndKst (KST)."
    if (Test-Cancel) { Log 'capbench-run=cancel at prep: no tests, cleanup only.'; Invoke-Cleanup; return }

    # Start the load VMs (retry: allocation can fail) and prepare them.
    $deadlineStart = $startUtc.AddMinutes(15)
    while ($true) {
        $ps = Get-PowerStates
        $off = @($LoadVms | Where-Object { $ps[$_] -ne 'VM running' })
        if ($off.Count -eq 0) { break }
        if ([DateTime]::UtcNow -gt $deadlineStart) { throw "Load VMs not running by $((KstToUtc $StartKst).AddMinutes(15).ToString('o')): $($off -join ', ')." }
        Log "Starting load VMs: $($off -join ', ')."
        foreach ($v in $off) { $e = az vm start -g $cfg.REPRO_RESOURCE_GROUP -n $v --only-show-errors 2>&1 | Out-String; if ($LASTEXITCODE -ne 0) { Log "az vm start $v failed: $($e.Trim())" -Err } }
        Start-Sleep 30
    }
    Log 'All 4 load VMs running.'
    Start-Sleep 60
    $check = @"
`$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
`$env:DOTNET_CLI_HOME = 'C:\repro-setup\dotnet-home'; `$env:NUGET_PACKAGES = 'C:\repro-setup\nuget'
Set-Location C:\repro
git fetch -q origin $Branch 2>&1 | Out-Null
git checkout -q -B $Branch origin/$Branch 2>&1 | Out-Null
'HEAD ' + (git rev-parse HEAD)
`$b = dotnet build -c Release src\Repro.Bench 2>&1 | Select-String -Pattern 'Build succeeded|error' | Select-Object -First 3
'BUILD ' + ((`$b | ForEach-Object { `$_.Line.Trim() }) -join ' ')
`$d = (netsh int ipv4 show dynamicport tcp) -join ' '
'PORTS ' + `$(if (`$d -match 'Start Port\s*:\s*(\d+).*Number of Ports\s*:\s*(\d+)') { `$Matches[1] + '+' + `$Matches[2] } else { 'unknown' })
'CA ' + @(Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -like '*docdb-repro bench lab CA*').Count
'TWD ' + (Get-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters -Name TcpTimedWaitDelay -ErrorAction SilentlyContinue).TcpTimedWaitDelay
'SMB ' + @(Get-SmbShare | Where-Object Name -in 'repro-l','repro-jobs').Count
"@
    # A run-command can come back empty (e.g. a concurrent run-command on the VM): retry the failed VMs up to 3 times.
    $bad = $LoadVms
    for ($attempt = 1; $attempt -le 3 -and $bad; $attempt++) {
        if ($attempt -gt 1) { Start-Sleep 60 }
        $r = Invoke-VmScriptParallel -Cfg $cfg -VmNames $bad -Script $check -TimeoutSec 900
        $next = @()
        foreach ($v in $bad) {
            $txt = "$($r[$v])"
            Add-Content -Encoding UTF8 (Join-Path $Out 'prep-check.txt') "== $v (attempt $attempt)`n$txt"
            $ok = ($txt -match "HEAD $($S.commit)") -and ($txt -match 'Build succeeded') -and ($txt -match 'PORTS 1025\+64510') -and ($txt -match 'CA [1-9]') -and ($txt -match 'SMB 2')
            Log ("Prep check $($v) (attempt $attempt): " + $(if ($ok) { 'OK' } else { 'FAILED' }) + ' | ' + (($txt -split "`n" | Where-Object { $_ -match '^(HEAD|BUILD|PORTS|CA|TWD|SMB)' } | ForEach-Object { $_.Trim() }) -join ' | ')) -Err:(-not $ok)
            if (-not $ok) { $next += $v }
        }
        $bad = $next
    }
    if ($bad) { throw "Prep check failed on $($bad -join ', ')." }
    Connect-Shares

    Set-Progress -phase 'wait-start'
    Wait-Until $startUtc
    if (Test-Cancel) { Log 'capbench-run=cancel at 07:00: tests not started, cleanup only.'; Invoke-Cleanup; return }
    Log 'Tests start (section 14 order).'

    $cl = Get-ReproCluster -Cfg $cfg -Bench
    $mongoId = (az vm show -g $cfg.REPRO_RESOURCE_GROUP -n mongo-01 --query id -o tsv --only-show-errors).Trim()
    $one = @('vm-load-01')
    $ratesSmall = '270,405,540,675'; $ratesBig = '405,540,810,1080,1620'
    $a50 = '5000,10000,20000,30000,40000,50000'
    $a100 = '5000,10000,20000,30000,40000,50000,60000,70000,80000,90000,100000'
    $docdbOk = $true

    # ---- M50
    $t = [DateTime]::UtcNow
    $g = Invoke-Test -Config M50 -Name 'm50-gate' -BenchArgs 'cgate --target docdb --tier M50 --connections 1000 --tasks 100' -Vms $one -EstMin 6
    if ($g -ne '0') { $docdbOk = $false; Log "M50 gate did not pass (exit $g): DocumentDB configurations skipped." -Err }
    else {
        # Section 14: beyond 50,000 only when M50 A starts within 2 h 15 min of the test start.
        $stagesA = if ([DateTime]::UtcNow -le $startUtc.AddMinutes(135)) { $a100 } else { $a50 }
        $maxA = if ($stagesA -eq $a100) { 100000 } else { 50000 }
        [void](Invoke-Test -Config M50 -Name 'm50-a' -BenchArgs "ca --target docdb --tier M50 --stages $stagesA --max-total $maxA" -Vms $LoadVms -EstMin $(if ($maxA -eq 100000) { 40 } else { 25 }) -Multi)
        [void](Invoke-Test -Config M50 -Name 'm50-ba' -BenchArgs "cb --target docdb --tier M50 --mode a --rates $ratesSmall" -Vms $LoadVms -EstMin 30 -Multi)
        [void](Invoke-Test -Config M50 -Name 'm50-bb' -BenchArgs "cb --target docdb --tier M50 --mode b --rates $ratesSmall" -Vms $LoadVms -EstMin 30 -Multi)
    }
    Save-Metrics -Config 'm50' -ResourceId $cl.Id -Tier 'M50' -From $t -To ([DateTime]::UtcNow)
    try { Copy-Raw } catch { }

    # ---- MongoDB
    $t = [DateTime]::UtcNow
    $g = Invoke-Test -Config MongoDB -Name 'mongo-gate' -BenchArgs 'cgate --target mongo --tier M50 --connections 1000 --tasks 100' -Vms $one -EstMin 6
    if ($g -ne '0') { Log "MongoDB gate did not pass (exit $g): MongoDB skipped." -Err }
    else {
        [void](Invoke-Test -Config MongoDB -Name 'mongo-a' -BenchArgs "ca --target mongo --tier M50 --stages $a50 --max-total 50000" -Vms $LoadVms -EstMin 25 -Multi)
        [void](Invoke-Test -Config MongoDB -Name 'mongo-ba' -BenchArgs "cb --target mongo --tier M50 --mode a --rates $ratesSmall" -Vms $LoadVms -EstMin 30 -Multi)
        [void](Invoke-Test -Config MongoDB -Name 'mongo-bb' -BenchArgs "cb --target mongo --tier M50 --mode b --rates $ratesSmall" -Vms $LoadVms -EstMin 30 -Multi)
    }
    Save-Metrics -Config 'mongo' -ResourceId $mongoId -Tier '' -From $t -To ([DateTime]::UtcNow)
    try { Copy-Raw } catch { }

    # ---- M60, M80
    foreach ($tier in 'M60', 'M80') {
        if (-not $docdbOk) { [void]$S.tests.Add([ordered]@{ config = $tier; test = '-'; result = 'skipped: M50 gate failed' }); continue }
        if ([DateTime]::UtcNow.AddMinutes(20 + 20 + 5) -gt $endUtc) {
            Log "$tier skipped: 시간 부족으로 미시험."
            [void]$S.tests.Add([ordered]@{ config = $tier; test = 'all'; result = '시간 부족으로 미시험' }); Save-Status; continue
        }
        Set-Progress -phase 'tier-change' -config $tier
        $tc0 = [DateTime]::UtcNow
        Log "Tier change to $tier (HA off) started."
        $err = Update-ReproCluster -Cfg $cfg -ClusterId $cl.Id -Properties @{ compute = @{ tier = $tier } } -TimeoutMin 60 -Bench
        $tc1 = [DateTime]::UtcNow
        [void]$S.tests.Add([ordered]@{ config = $tier; test = 'tier-change'; startUtc = $tc0.ToString('o'); endUtc = $tc1.ToString('o'); exit = $(if ($err) { $err } else { 'ok' }) })
        if ($err) { Log "Tier change to $tier failed: $err. Remaining DocumentDB tiers skipped." -Err; break }
        Log "Tier change to $tier done in $([int]($tc1 - $tc0).TotalSeconds) s."
        Start-Sleep 120
        $t = [DateTime]::UtcNow
        $lc = $tier.ToLower()
        [void](Invoke-Test -Config $tier -Name "$lc-a" -BenchArgs "ca --target docdb --tier $tier --stages $a50 --max-total 50000" -Vms $LoadVms -EstMin 25 -Multi)
        [void](Invoke-Test -Config $tier -Name "$lc-ba" -BenchArgs "cb --target docdb --tier $tier --mode a --rates $ratesBig" -Vms $LoadVms -EstMin 36 -Multi)
        [void](Invoke-Test -Config $tier -Name "$lc-bb" -BenchArgs "cb --target docdb --tier $tier --mode b --rates $ratesBig" -Vms $LoadVms -EstMin 36 -Multi)
        Save-Metrics -Config $lc -ResourceId $cl.Id -Tier $tier -From $t -To ([DateTime]::UtcNow)
        try { Copy-Raw } catch { }
    }
    Log 'All planned tests finished or skipped.'
}
catch {
    Log "Run stopped by an error: $($_.Exception.Message)" -Err
}
finally {
    if ($Phase -eq 'run') { Invoke-Cleanup }
}
