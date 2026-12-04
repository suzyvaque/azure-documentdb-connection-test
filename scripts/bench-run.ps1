<#
.SYNOPSIS
    Runs a list of Repro.Bench tests against one system on one or more load VMs at the same time and waits for them
    (bench-wait.ps1, hard time budget). The client ephemeral port range must already be widened (set-portrange.ps1); the chain refuses to start otherwise.

.EXAMPLE
    ./scripts/bench-run.ps1 -Target docdb -Tier M60 -Vms vm-load-01,vm-load-02 -Tests 'h2','h5 --variant cold','h6 --variant update' -Name m60-docdb
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('docdb', 'mongo')][string]$Target,
    [Parameter(Mandatory)][ValidatePattern('^M\d+$')][string]$Tier,
    [Parameter(Mandatory)][string[]]$Vms,
    [Parameter(Mandatory)][string[]]$Tests,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
    [ValidateSet('off', 'on')][string]$Ha = 'off',
    [int]$RunNo = 1,
    [int]$MaxMinutes = 150,
    [string]$Deadline = '23:30',
    [string]$Branch = 'capabilities'
)
. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg

$vmList = @(($Vms -join ',').Split(',', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim() })
$testList = @(($Tests -join '|').Split('|', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim() })
$lines = foreach ($t in $testList) {
    $extra = if ($t -match '^h[23]\b' -and $t -notmatch '--load-vm-count') { " --load-vm-count $($vmList.Count)" } else { '' }
    "  B '$t$extra'; Start-Sleep 60"
}
$cmd = @"
`$env:REPRO_TARGET='$Target'; `$env:REPRO_LOAD_VM_COUNT='$($vmList.Count)'; `$p='src\Repro.Bench'
`$pr = (netsh int ipv4 show dynamicport tcp) -join ' '
if (`$pr -notmatch 'Number of Ports\s*:\s*(\d+)' -or [int]`$Matches[1] -lt 50000) { throw 'Client port range not widened: run scripts\set-portrange.ps1 -Start 1025 -Num 64510 -TimeWaitSec 30 (and reboot) first.' }
dotnet build -c Release `$p -v q
function B(`$s){ `$x = `$s.Split(' ') + @('--tier','$Tier','--ha','$Ha','--run-no','$RunNo','--deadline-kst','$Deadline'); dotnet run -c Release --no-build --project `$p -- @x }
$($lines -join "`n")
"@
Write-OpsLog -Message ("bench-run {0}: {1} {2} HA {3} on {4}: {5}." -f $Name, $Target, $Tier, $Ha, ($vmList -join ', '), ($testList -join ' / '))
foreach ($vm in $vmList) { & "$PSScriptRoot\start-vm-job.ps1" -VmName $vm -Name $Name -Branch $Branch -Command $cmd | Out-Null }
& "$PSScriptRoot\bench-wait.ps1" -Jobs (($vmList | ForEach-Object { "$_=$Name" }) -join ',') -MaxMinutes $MaxMinutes -PollSec 120
