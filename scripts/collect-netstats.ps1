<#
.SYNOPSIS
    Low-priority host sampler for T2 (runs as a SEPARATE process next to Repro.Load; writes local files only).
    Every IntervalSec: TCP connection states, connections to DocumentDB (port 10260), ephemeral ports in use
    vs the dynamic range, and handles/threads/working set of Repro.* processes.
    Output: L:\repro-logs\{RunId}\netstats-{vm}-{yyyyMMdd-HHmm}.jsonl (same schema as ReproEvents, phase=netstat).

.EXAMPLE
    Start-Process powershell -ArgumentList '-NoProfile -File C:\repro\scripts\collect-netstats.ps1 -RunId T2-20261201-0900-ab12cd34' -WindowStyle Hidden
#>
[CmdletBinding()]
param(
    [string]$RunId,
    [ValidateRange(5, 3600)][int]$IntervalSec = 60,
    [int]$DurationMin = 0,
    [string]$LogRoot = $(if ($env:REPRO_LOG_ROOT) { $env:REPRO_LOG_ROOT } else { 'L:\repro-logs' }),
    [int]$DocDbPort = 10260
)

$ErrorActionPreference = 'Continue'
try { (Get-Process -Id $PID).PriorityClass = 'Idle' } catch { }

$kst = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
$vm = $env:COMPUTERNAME.ToLower()
if (-not $RunId) { $RunId = 'netstats-{0}' -f [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('yyyyMMdd-HHmm') }
$dir = Join-Path $LogRoot $RunId
New-Item -ItemType Directory -Force $dir | Out-Null
$file = Join-Path $dir ('netstats-{0}-{1}.jsonl' -f $vm, [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('yyyyMMdd-HHmm'))

$t = (netsh int ipv4 show dynamicport tcp) -join ' '
$start = if ($t -match 'Start Port\s*:\s*(\d+)') { [int]$Matches[1] } else { 49152 }
$count = if ($t -match 'Number of Ports\s*:\s*(\d+)') { [int]$Matches[1] } else { 16384 }
$end = $start + $count
$utf8NoBom = New-Object Text.UTF8Encoding $false

$deadline = if ($DurationMin -gt 0) { (Get-Date).AddMinutes($DurationMin) } else { [DateTime]::MaxValue }
while ((Get-Date) -lt $deadline) {
    $now = [DateTime]::UtcNow
    $conns = @(Get-NetTCPConnection -ErrorAction SilentlyContinue)
    $states = @{}
    foreach ($g in ($conns | Group-Object State)) { $states[[string]$g.Name] = $g.Count }
    $eph = @($conns | Where-Object { $_.LocalPort -ge $start -and $_.LocalPort -lt $end }).Count
    $toDb = @($conns | Where-Object { $_.RemotePort -eq $DocDbPort })
    $procs = @(Get-Process -Name 'Repro.*' -ErrorAction SilentlyContinue | ForEach-Object {
            [ordered]@{ name = $_.ProcessName; id = $_.Id; handles = $_.HandleCount; threads = $_.Threads.Count; workingSetMb = [math]::Round($_.WorkingSet64 / 1MB, 1) }
        })
    $evt = [ordered]@{
        tsUtc   = $now.ToString('yyyy-MM-ddTHH:mm:ss.fffffffZ')
        tsKst   = [TimeZoneInfo]::ConvertTimeFromUtc($now, $kst).ToString('yyyy-MM-dd HH:mm:ss.fff')
        runId   = $RunId
        test    = ($RunId -split '-')[0]
        vm      = $vm
        profile = ''
        phase   = 'netstat'
        ok      = $true
        extra   = [ordered]@{
            established     = [int]$states['Established']
            timeWait        = [int]$states['TimeWait']
            closeWait       = [int]$states['CloseWait']
            finWait2        = [int]$states['FinWait2']
            synSent         = [int]$states['SynSent']
            total           = $conns.Count
            toDocDb         = $toDb.Count
            toDocDbEstab    = @($toDb | Where-Object State -eq 'Established').Count
            ephemeralInUse  = $eph
            ephemeralMax    = $count
            ephemeralPct    = [math]::Round(100.0 * $eph / [math]::Max(1, $count), 1)
            processes       = $procs
        }
    }
    [IO.File]::AppendAllText($file, ($evt | ConvertTo-Json -Depth 5 -Compress) + [Environment]::NewLine, $utf8NoBom)
    Start-Sleep -Seconds $IntervalSec
}
