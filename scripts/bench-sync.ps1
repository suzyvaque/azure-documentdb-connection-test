<#
.SYNOPSIS
    Starts the same Repro.Bench command list on several VMs IN PARALLEL with a common UTC start time, so multi-VM steps
    really overlap (sequential run-command starts were 38 min apart on day 3). Then waits (bench-wait.ps1).
.EXAMPLE
    ./scripts/bench-sync.ps1 -Target mongo -Tier M60 -Vms vm-load-03,vm-load-04 -Tests 'h2 --rates 1200,2400 --load-vm-count 2' -Name h2s-mongo -RunNo 3
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('docdb', 'mongo')][string]$Target,
    [Parameter(Mandatory)][string]$Tier,
    [Parameter(Mandatory)][string[]]$Vms,
    [Parameter(Mandatory)][string[]]$Tests,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
    [int]$RunNo = 1,
    [string]$Ha = 'off',
    [int]$LeadMin = 4,
    [int]$MaxMinutes = 90
)
. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$vmList = @(($Vms -join ',').Split(',', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim() })
$testList = @(($Tests -join '|').Split('|', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim() })
$t0 = (Get-Date).ToUniversalTime().AddMinutes($LeadMin).ToString('yyyy-MM-ddTHH:mm:ssZ')
$lines = ($testList | ForEach-Object { "  B '$_'; Start-Sleep 30" }) -join "`n"
$cmd = @"
`$env:REPRO_TARGET='$Target'; `$p='src\Repro.Bench'
dotnet build -c Release `$p -v q
while ([DateTime]::UtcNow -lt [DateTime]::Parse('$t0').ToUniversalTime()) { Start-Sleep 1 }
function B(`$s){ `$x = `$s.Split(' ') + @('--tier','$Tier','--ha','$Ha','--run-no','$RunNo','--deadline-kst','23:30'); dotnet run -c Release --no-build --project `$p -- @x }
$lines
"@
$repo = Split-Path -Parent $PSScriptRoot
$jobs = foreach ($vm in $vmList) {
    Start-Job -ArgumentList $repo, $vm, $Name, $cmd, $env:REPRO_CONFIG -ScriptBlock { param($d, $vm, $n, $c, $rc) Set-Location $d; $env:REPRO_CONFIG = $rc; & powershell -NoProfile -ExecutionPolicy Bypass -File scripts\start-vm-job.ps1 -VmName $vm -Name $n -Branch capabilities -Command $c *>&1 | ForEach-Object { "$_" } | Select-Object -Last 1 }
}
$jobs | Wait-Job -Timeout ($LeadMin * 60) | Receive-Job | ForEach-Object { Write-Host $_ }
$late = @($jobs | Where-Object { $_.State -ne 'Completed' })
if ($late) { Write-OpsLog -Level FAIL -Message "bench-sync $($Name): $($late.Count) VM start(s) did not finish before the common start $t0 - the steps will not overlap; stop and rerun." }
else { Write-OpsLog -Message "bench-sync $($Name): $Target $Tier on $($vmList -join ', ') starts together at $t0 UTC: $($testList -join ' / ')." }
$jobs | Remove-Job -Force
& "$PSScriptRoot\bench-wait.ps1" -Jobs (($vmList | ForEach-Object { "$_=$Name" }) -join ',') -MaxMinutes $MaxMinutes -PollSec 120
