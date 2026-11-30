<#
.SYNOPSIS
    T0 logging-overhead control: does Azure Monitor Agent log shipping change connection timings?

.DESCRIPTION
    Runs ON vm-probe (as SYSTEM/Administrator). Interleaved blocks cancel time drift:
        OFF(150) -> ON(150) -> OFF(150) -> ON(150)      (defaults: -PerArm 300 -BlockSize 150 -IntervalSec 10)
    OFF = Azure Monitor Agent disabled (extension handler "disable"); ON = AMA enabled with the DCRs. In BOTH arms Repro.Probe still
    writes its local JSONL + human log (the normal test path) - only shipping differs.
    Each block is a separate T0 run (sequential probes, new connection per probe, profile bp) with
    runId {ctrlId}-b{n}-{off|on}. The first -WarmupExclude probes after each switch are logged but excluded.
    AMA state (agent processes) is verified before and after every block; AMA is ALWAYS re-enabled at the end (even on failure).

    Result line (human log, level RESULT):
      Logging overhead: total p50 OFF x ms vs ON y ms (diff d ms, pct%), p99 OFF x vs ON y (pct%) -> NEGLIGIBLE|NOT NEGLIGIBLE
      NEGLIGIBLE = (p50 diff < 1 ms OR < 5 %) AND p99 diff < 10 %.

.EXAMPLE
    # from the operator workstation (lab config selected via $env:REPRO_CONFIG):
    ./scripts/run-t0-overhead-control.ps1 -LaunchOnVm          # starts it on vm-probe as a scheduled task (~100 min)
    ./scripts/run-t0-overhead-control.ps1 -Status              # tail of the control human log on vm-probe

    # directly on vm-probe (elevated):
    C:\repro\scripts\run-t0-overhead-control.ps1
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 3600)][int]$IntervalSec = 10,
    [ValidateRange(2, 100000)][int]$PerArm = 300,
    [ValidateRange(1, 100000)][int]$BlockSize = 150,
    [ValidateRange(0, 1000)][int]$WarmupExclude = 5,
    [string]$RepoDir = 'C:\repro',
    [string]$LogRoot = $(if ($env:REPRO_LOG_ROOT) { $env:REPRO_LOG_ROOT } else { 'L:\repro-logs' }),
    [switch]$LaunchOnVm,
    [switch]$Status,
    [string]$VmName = 'vm-probe'
)

$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------ operator-side modes
if ($LaunchOnVm -or $Status) {
    . "$PSScriptRoot\common.ps1"
    $cfg = Import-ReproEnv
    Set-ReproContext -Cfg $cfg
    if ($Status) {
        # Never contact the VM during a control run: any run-command creates a new goal state and the
        # guest agent then re-runs 'enable' on every extension - which restarts AMA in an OFF block.
        $law = @(Invoke-Az @('resource', 'list', '-g', $cfg.REPRO_RESOURCE_GROUP, '--resource-type', 'Microsoft.OperationalInsights/workspaces', '--query', '[].name'))[0]
        $cid = (Invoke-Az @('monitor', 'log-analytics', 'workspace', 'show', '-g', $cfg.REPRO_RESOURCE_GROUP, '-n', $law)).customerId
        $kql = 'ReproHuman_CL | where Test == "T0CTRL" and TimeGenerated > ago(1d) | top 25 by TimeGenerated desc | order by TimeGenerated asc | project RawData'
        $tmp = [IO.Path]::GetTempFileName()
        try {
            [IO.File]::WriteAllText($tmp, $kql)
            $rows = Invoke-Az @('monitor', 'log-analytics', 'query', '-w', $cid, '--analytics-query', "@$tmp")
        }
        finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
        Write-Host 'From Log Analytics (lines written while AMA is OFF arrive only after it is re-enabled):' -ForegroundColor Cyan
        @($rows) | ForEach-Object { Write-Host $_.RawData }
        return
    }
    $args_ = "-IntervalSec $IntervalSec -PerArm $PerArm -BlockSize $BlockSize -WarmupExclude $WarmupExclude"
    $s = @"
Set-Location C:\repro
git pull --ff-only origin test 2>&1 | Select-Object -Last 1
`$a = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\repro\scripts\run-t0-overhead-control.ps1 $args_'
Register-ScheduledTask -TaskName ReproT0Ctrl -Action `$a -User 'SYSTEM' -RunLevel Highest -Force | Out-Null
Start-ScheduledTask -TaskName ReproT0Ctrl
Start-Sleep 5
"Scheduled task ReproT0Ctrl: " + (Get-ScheduledTask -TaskName ReproT0Ctrl).State
"@
    Write-Host (Invoke-VmScript -Cfg $cfg -VmName $VmName -Script $s)
    $mins = [math]::Ceiling((2 * $PerArm) * $IntervalSec / 60.0)
    Write-OpsLog -Message "T0 overhead control launched on $VmName (~$mins min of probes + build/switch time). Check with -Status."
    return
}

# ------------------------------------------------------------------ on-VM run
if ($PerArm % $BlockSize -ne 0) { throw "-PerArm ($PerArm) must be a multiple of -BlockSize ($BlockSize)." }
$blocksPerArm = $PerArm / $BlockSize
$kst = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
$vm = $env:COMPUTERNAME.ToLower()
$nowKst = [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst)
$ctrlId = 'T0-{0}-{1}-ctrl' -f $nowKst.ToString('yyyyMMdd-HHmm'), ([guid]::NewGuid().ToString('N').Substring(0, 8))
$dir = Join-Path $LogRoot $ctrlId
New-Item -ItemType Directory -Force $dir | Out-Null
$humanFile = Join-Path $dir ('T0CTRL-{0}-{1}.log' -f $vm, $nowKst.ToString('yyyyMMdd-HHmm'))
$jsonFile = Join-Path $dir ('T0CTRL-{0}-{1}.jsonl' -f $vm, $nowKst.ToString('yyyyMMdd-HHmm'))
$utf8 = New-Object Text.UTF8Encoding $false
$started = Get-Date
$marker = Join-Path $LogRoot "RUNNING-$ctrlId"
Set-Content -Path $marker -Value "$ctrlId pid=$PID"

function Log([string]$Level, [string]$Msg) {
    $line = '{0} KST [T0CTRL] [{1}] [{2}] {3}' -f [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('HH:mm:ss.fff'), $vm, $Level, $Msg
    [IO.File]::AppendAllText($humanFile, $line + "`n", $utf8)
    Write-Host $line
}
function Evt([string]$Phase, [hashtable]$Extra, [bool]$Ok = $true) {
    $now = [DateTime]::UtcNow
    $e = [ordered]@{ tsUtc = $now.ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ'); tsKst = [TimeZoneInfo]::ConvertTimeFromUtc($now, $kst).ToString('yyyy-MM-dd HH:mm:ss.fff')
        runId = $ctrlId; test = 'T0CTRL'; vm = $vm; profile = 'bp'; phase = $Phase; ok = $Ok; extra = $Extra }
    [IO.File]::AppendAllText($jsonFile, ($e | ConvertTo-Json -Depth 6 -Compress) + "`n", $utf8)
}
function Pct([double[]]$v, [double]$p) {
    if (-not $v -or $v.Count -eq 0) { return $null }
    $s = $v | Sort-Object
    $rank = [math]::Ceiling($p / 100.0 * $s.Count)
    return [double]$s[[math]::Max(0, [math]::Min($s.Count - 1, $rank - 1))]
}
function F($x) { if ($null -eq $x) { '-' } else { ([double]$x).ToString('0.0', [Globalization.CultureInfo]::InvariantCulture) } }

$amaDir = Get-ChildItem 'C:\Packages\Plugins\Microsoft.Azure.Monitor.AzureMonitorWindowsAgent' -Directory -ErrorAction SilentlyContinue | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $amaDir -or -not (Test-Path (Join-Path $amaDir.FullName 'AzureMonitorAgentExtension.exe'))) { Log FAIL 'Azure Monitor Agent extension handler not found; cannot run the control.'; Remove-Item $marker -ErrorAction SilentlyContinue; exit 1 }
$amaProcs = 'MonAgentCore', 'MonAgentHost', 'MonAgentLauncher', 'MonAgentManager', 'fluent-bit'

# AMA on Windows is not a Windows service: its processes are supervised by the extension, so it is stopped/started
# with the handler's own 'disable' / 'enable' commands. State = whether the agent processes are running.
function Get-AmaState { if (Get-Process -Name $amaProcs -ErrorAction SilentlyContinue) { 'Running' } else { 'Stopped' } }

function Set-Ama([string]$Want) {
    $target = if ($Want -eq 'OFF') { 'Stopped' } else { 'Running' }
    if ((Get-AmaState) -ne $target) {
        Push-Location $amaDir.FullName
        try { & .\AzureMonitorAgentExtension.exe $(if ($Want -eq 'OFF') { 'disable' } else { 'enable' }) *>&1 | Out-Null }
        finally { Pop-Location }
    }
    $deadline = (Get-Date).AddMinutes(4)
    while ((Get-AmaState) -ne $target -and (Get-Date) -lt $deadline) { Start-Sleep 3 }
    return Get-AmaState
}

$exitCode = 0
$blocks = @()
try {
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    foreach ($k in 'REPRO_KV_NAME', 'REPRO_VM_ROLE') { Set-Item "env:$k" ([Environment]::GetEnvironmentVariable($k, 'Machine')) }
    $env:REPRO_LOG_ROOT = $LogRoot
    Log INFO ("=== T0CTRL START runId={0} profile=bp driver=3.11.1 target=octagon_test.calc_input_fresh params=intervalSec={1},perArm={2},blockSize={3},warmupExclude={4},amaExtension={5} ===" -f $ctrlId, $IntervalSec, $PerArm, $BlockSize, $WarmupExclude, $amaDir.Name)

    Push-Location $RepoDir
    $build = & dotnet build src\Repro.Probe -c Release -nologo -v q 2>&1
    Pop-Location
    if ($LASTEXITCODE -ne 0) { throw "Repro.Probe build failed: $($build | Select-Object -Last 5)" }
    $exe = Join-Path $RepoDir 'src\Repro.Probe\bin\Release\net8.0\Repro.Probe.exe'

    $order = for ($i = 0; $i -lt 2 * $blocksPerArm; $i++) { if ($i % 2 -eq 0) { 'OFF' } else { 'ON' } }
    $n = 0
    foreach ($arm in $order) {
        $n++
        $want = if ($arm -eq 'OFF') { 'Stopped' } else { 'Running' }
        $st = Set-Ama $arm
        if ($st -ne $want) { throw "AMA is '$st' but block $n needs '$want'." }
        $runId = '{0}-b{1}-{2}' -f $ctrlId, $n, $arm.ToLower()
        Log INFO ("Block {0}/{1} ({2}): AMA {3} verified. Running {4} probes every {5} s as {6}." -f $n, $order.Count, $arm, $st, $BlockSize, $IntervalSec, $runId)
        # Sample the AMA state every 5 s during the block (a guest-agent goal state can re-enable AMA at any time).
        $samples = Join-Path $dir ("ama-state-b{0}.csv" -f $n)
        $stopFlag = "$samples.stop"
        $sampler = Start-Job -ArgumentList $samples, $stopFlag, (, $amaProcs) -ScriptBlock {
            param($file, $stop, $procs)
            while (-not (Test-Path $stop)) {
                $state = if (Get-Process -Name $procs -ErrorAction SilentlyContinue) { 'Running' } else { 'Stopped' }
                Add-Content -Path $file -Value ('{0},{1}' -f [DateTime]::UtcNow.Ticks, $state)
                Start-Sleep -Seconds 5
            }
        }
        try { & $exe t0 --count $BlockSize --interval-sec $IntervalSec --profile bp --run-id $runId --window-min 100000 | Out-Null }
        finally {
            Set-Content -Path $stopFlag -Value 'stop'
            $sampler | Wait-Job -Timeout 30 | Out-Null
            $sampler | Remove-Job -Force
            Remove-Item $stopFlag -ErrorAction SilentlyContinue
        }
        $after = Get-AmaState
        $flips = @(Get-Content $samples -ErrorAction SilentlyContinue | Where-Object { ($_ -split ',')[1] -ne $want }).Count
        if ($flips -gt 0) { Log WARN ("Block {0} ({1}): AMA was not '{2}' in {3} of the 5-s samples (now '{4}'); probes in those periods are excluded." -f $n, $arm, $want, $flips, $after) }
        $blocks += [pscustomobject]@{ n = $n; arm = $arm; runId = $runId; want = $want; samples = $samples }
        Evt 't0ctrl.block' @{ block = $n; arm = $arm; blockRunId = $runId; amaBefore = $st; amaAfter = $after; mismatchedSamples = $flips } ($flips -eq 0)
    }
}
catch {
    $exitCode = 1
    Log FAIL ("Control aborted: {0}" -f $_.Exception.Message)
}
finally {
    try { $st = Set-Ama 'ON' } catch { $st = "error: $($_.Exception.Message)" }
    Log $(if ($st -eq 'Running') { 'INFO' } else { 'FAIL' }) "AMA re-enabled at the end: agent $st."
}

# ------------------------------------------------------------------ analysis
$metrics = [ordered]@{ total = 'durationMs'; DNS = 'dnsMs'; TCP = 'tcpMs'; TLS = 'tlsMs'; hello = 'helloMs'; SASL = 'saslMs'; 'first query' = 'firstQueryMs' }
$stats = @{}
$targetFailures = 0
foreach ($arm in 'OFF', 'ON') {
    $vals = @{}; foreach ($m in $metrics.Keys) { $vals[$m] = New-Object System.Collections.Generic.List[double] }
    $fails = 0; $excluded = 0; $excludedState = 0; $blocksUsed = 0
    foreach ($b in ($blocks | Where-Object { $_.arm -eq $arm })) {
        $f = Get-ChildItem (Join-Path $LogRoot $b.runId) -Filter '*.jsonl' -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $f) { continue }
        # AMA state samples (ticks,state) for per-probe validity: every sample in [probe end - duration - 5 s, probe end + 5 s] must match.
        $smp = @(Get-Content $b.samples -ErrorAction SilentlyContinue | ForEach-Object { $p = $_ -split ','; [pscustomobject]@{ t = [long]$p[0]; s = $p[1] } })
        $probes = foreach ($line in [IO.File]::ReadAllLines($f.FullName)) {
            if ($line -notmatch '"phase":"t0\.probe"') { continue }
            $line | ConvertFrom-Json
        }
        $good = New-Object System.Collections.Generic.List[object]
        foreach ($e in $probes) {
            $probeNo = [int](($e.step -replace '^probe#', ''))
            if ($probeNo -le $WarmupExclude) { $excluded++; continue }
            $end = $(if ($e.tsUtc -is [DateTime]) { $e.tsUtc.ToUniversalTime().Ticks } else { ([DateTime]::Parse($e.tsUtc, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal)).Ticks })
            $from = $end - [long](([double]$e.durationMs + 5000) * 10000); $to = $end + 50000000
            $win = @($smp | Where-Object { $_.t -ge $from -and $_.t -le $to })
            if ($win.Count -eq 0 -or @($win | Where-Object { $_.s -ne $b.want }).Count -gt 0) { $excludedState++; continue }
            $good.Add($e)
        }
        $countable = @($probes).Count - [math]::Min($WarmupExclude, @($probes).Count)
        if ($countable -le 0 -or $good.Count -lt 0.8 * $countable) {
            Log WARN ("Block {0} ({1}): only {2} of {3} probes ran with AMA '{4}'; block excluded." -f $b.n, $arm, $good.Count, $countable, $b.want)
            $excludedState += $good.Count
            continue
        }
        $blocksUsed++
        foreach ($e in $good) {
            if (-not $e.ok) {
                $fails++
                if ($e.exType -match 'Timeout|EndOfStream|IOException|Socket|MongoConnection' -or $e.innerExType -match 'Timeout|EndOfStream|IOException|Socket') { $targetFailures++ }
                continue
            }
            $vals['total'].Add([double]$e.durationMs)
            foreach ($m in @($metrics.Keys | Where-Object { $_ -ne 'total' })) { $x = $e.extra.($metrics[$m]); if ($null -ne $x) { $vals[$m].Add([double]$x) } }
        }
    }
    $s = [ordered]@{ n = $vals['total'].Count; failures = $fails; excludedWarmup = $excluded; excludedAmaState = $excludedState; blocksUsed = $blocksUsed }
    foreach ($m in $metrics.Keys) { $a = $vals[$m].ToArray(); $s[$m] = [ordered]@{ p50 = (Pct $a 50); p95 = (Pct $a 95); p99 = (Pct $a 99); max = $(if ($a.Count) { ($a | Measure-Object -Maximum).Maximum } else { $null }) } }
    $stats[$arm] = $s
    $phaseTxt = ($metrics.Keys | Where-Object { $_ -ne 'total' } | ForEach-Object { '{0} p50 {1}/p99 {2}' -f $_, (F $s[$_].p50), (F $s[$_].p99) }) -join ', '
    Log INFO ("Arm {0}: n {1} from {2} block(s) (excluded: warm-up {3}, wrong AMA state {4}), total p50 {5} p95 {6} p99 {7} max {8} ms; {9} ms; failures {10}." -f $arm, $s.n, $blocksUsed, $excluded, $excludedState, (F $s.total.p50), (F $s.total.p95), (F $s.total.p99), (F $s.total.max), $phaseTxt, $fails)
    Evt 't0ctrl.arm' @{ arm = $arm; stats = $s }
}

$off = $stats['OFF']; $on = $stats['ON']
if ($off.n -gt 0 -and $on.n -gt 0) {
    $d50 = $on.total.p50 - $off.total.p50
    $p50pct = 100.0 * $d50 / [math]::Max(0.001, $off.total.p50)
    $p99pct = 100.0 * ($on.total.p99 - $off.total.p99) / [math]::Max(0.001, $off.total.p99)
    $negligible = (($d50 -lt 1.0) -or ($p50pct -lt 5.0)) -and ($p99pct -lt 10.0)
    $verdictTxt = if ($negligible) { 'NEGLIGIBLE' } else { 'NOT NEGLIGIBLE' }
    Log RESULT ("Logging overhead: total p50 OFF {0} ms vs ON {1} ms (diff {2} ms, {3}%), p99 OFF {4} vs ON {5} ({6}%) -> {7}" -f (F $off.total.p50), (F $on.total.p50), (F $d50), (F $p50pct), (F $off.total.p99), (F $on.total.p99), (F $p99pct), $verdictTxt)
    Evt 't0ctrl.result' @{ p50Off = $off.total.p50; p50On = $on.total.p50; p50DiffMs = $d50; p50DiffPct = $p50pct; p99Off = $off.total.p99; p99On = $on.total.p99; p99DiffPct = $p99pct; verdict = $verdictTxt } $negligible
    if (-not $negligible) { Log WARN 'Logging overhead is NOT negligible: review before running T1-T4.' }
    $reason = "logging overhead $verdictTxt"
}
else { $reason = 'not enough valid probes in one of the arms'; $exitCode = 1 }

$dur = (Get-Date) - $started
$verdict = if ($targetFailures -gt 0) { 'REPRODUCED' } elseif ($exitCode -eq 0) { 'NOT REPRODUCED' } else { 'INCONCLUSIVE' }
$attempts = $off.n + $on.n + $off.failures + $on.failures
Log RESULT ("=== T0CTRL END duration={0:00}:{1:00}:{2:00} attempts={3} ok={4} fail={5} droppedLogs=0 VERDICT={6} ({7}) ===" -f [int]$dur.TotalHours, $dur.Minutes, $dur.Seconds, $attempts, ($off.n + $on.n), ($off.failures + $on.failures), $verdict, $reason)
Remove-Item $marker -ErrorAction SilentlyContinue
exit $exitCode
