<#
.SYNOPSIS
    T2 acceleration: shrink the TCP IPv4 dynamic (ephemeral) port range on THIS VM. Benchmark clients: widen it and
    shorten TIME_WAIT (-TimeWaitSec, registry TcpTimedWaitDelay; takes effect after a reboot).
    Saves the original range first. ALWAYS run revert-portrange.ps1 afterwards.

.EXAMPLE
    C:\repro\scripts\set-portrange.ps1                    # start=49152 num=2000
    C:\repro\scripts\set-portrange.ps1 -Start 49152 -Num 4000
    C:\repro\scripts\set-portrange.ps1 -Show              # print current range only
    C:\repro\scripts\set-portrange.ps1 -Start 1025 -Num 64510 -TimeWaitSec 30   # benchmark clients: widest range, short TIME_WAIT (reboot needed for TIME_WAIT)
#>
[CmdletBinding()]
param(
    [ValidateRange(1025, 65535)][int]$Start = 49152,
    [ValidateRange(255, 64510)][int]$Num = 2000,
    [ValidateRange(0, 240)][int]$TimeWaitSec = 0,
    [switch]$Show
)

$ErrorActionPreference = 'Stop'
$saved = 'L:\repro-logs\ops\portrange-original.json'

function Get-PortRange {
    $t = (netsh int ipv4 show dynamicport tcp) -join ' '
    [pscustomobject]@{
        start = if ($t -match 'Start Port\s*:\s*(\d+)') { [int]$Matches[1] } else { $null }
        num   = if ($t -match 'Number of Ports\s*:\s*(\d+)') { [int]$Matches[1] } else { $null }
    }
}

function Write-Ops([string]$Level, [string]$Msg) {
    $kst = [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time'))
    $line = '{0} KST [OPS] [{1}] [{2}] {3}' -f $kst.ToString('HH:mm:ss.fff'), $env:COMPUTERNAME.ToLower(), $Level, $Msg
    Write-Host $line
    if (Test-Path 'L:\') {
        New-Item -ItemType Directory -Force 'L:\repro-logs\ops' | Out-Null
        Add-Content -Encoding UTF8 ('L:\repro-logs\ops\ops-{0}-{1}.log' -f $env:COMPUTERNAME.ToLower(), $kst.ToString('yyyyMMdd-HHmm')) $line
    }
}

$cur = Get-PortRange
if ($Show) { $cur | ConvertTo-Json -Compress; return }

if (-not (Test-Path $saved)) {
    New-Item -ItemType Directory -Force (Split-Path $saved) | Out-Null
    $cur | ConvertTo-Json | Set-Content -Encoding UTF8 $saved
}

netsh int ipv4 set dynamicport tcp start=$Start num=$Num | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'netsh set dynamicport failed (run as Administrator).' }
$new = Get-PortRange
Write-Ops WARN ("TCP dynamic port range changed from start={0} num={1} to start={2} num={3}. Run revert-portrange.ps1 when done." -f $cur.start, $cur.num, $new.start, $new.num)

if ($TimeWaitSec -gt 0) {
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters'
    $tw = 'L:\repro-logs\ops\timewait-original.json'
    if (-not (Test-Path $tw)) { @{ value = (Get-ItemProperty $key -Name TcpTimedWaitDelay -ErrorAction SilentlyContinue).TcpTimedWaitDelay } | ConvertTo-Json | Set-Content -Encoding UTF8 $tw }
    Set-ItemProperty $key -Name TcpTimedWaitDelay -Type DWord -Value $TimeWaitSec
    Write-Ops WARN ("TcpTimedWaitDelay set to {0} s (default 120 s); effective after a reboot. revert-portrange.ps1 restores it." -f $TimeWaitSec)
}