<#
.SYNOPSIS
    Restores the TCP IPv4 dynamic port range saved by set-portrange.ps1 (default 49152 / 16384).
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$saved = 'L:\repro-logs\ops\portrange-original.json'
$orig = if (Test-Path $saved) { Get-Content -Raw $saved | ConvertFrom-Json } else { [pscustomobject]@{ start = 49152; num = 16384 } }

netsh int ipv4 set dynamicport tcp start=$($orig.start) num=$($orig.num) | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'netsh set dynamicport failed (run as Administrator).' }

$t = (netsh int ipv4 show dynamicport tcp) -join ' '
$s = if ($t -match 'Start Port\s*:\s*(\d+)') { $Matches[1] } else { '?' }
$n = if ($t -match 'Number of Ports\s*:\s*(\d+)') { $Matches[1] } else { '?' }

$kst = [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time'))
$line = '{0} KST [OPS] [{1}] [INFO] TCP dynamic port range reverted to start={2} num={3}.' -f $kst.ToString('HH:mm:ss.fff'), $env:COMPUTERNAME.ToLower(), $s, $n
Write-Host $line
if (Test-Path 'L:\') {
    Add-Content -Encoding UTF8 ('L:\repro-logs\ops\ops-{0}-{1}.log' -f $env:COMPUTERNAME.ToLower(), $kst.ToString('yyyyMMdd-HHmm')) $line
    if (Test-Path $saved) { Rename-Item $saved ('portrange-original.reverted-{0}.json' -f $kst.ToString('yyyyMMdd-HHmmss')) }
}

$tw = 'L:\repro-logs\ops\timewait-original.json'
if (Test-Path $tw) {
    $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters'
    $o = Get-Content -Raw $tw | ConvertFrom-Json
    if ($null -eq $o.value) { Remove-ItemProperty $key -Name TcpTimedWaitDelay -ErrorAction SilentlyContinue } else { Set-ItemProperty $key -Name TcpTimedWaitDelay -Type DWord -Value $o.value }
    Remove-Item $tw
    Write-Host 'TcpTimedWaitDelay restored (effective after a reboot).'
}