<#
.SYNOPSIS
    Prepares Windows load VMs for the capability benchmark: checks out the branch, installs the lab CA (MongoDB TLS),
    widens the client port range (1025-65534) and sets TcpTimedWaitDelay 30 s, then restarts the VMs (TIME_WAIT needs a
    reboot) and waits until they run. Use for VMs added with add-load-vm.ps1.

.EXAMPLE
    ./scripts/bench-prepare-client.ps1 -Vms vm-load-03,vm-load-04
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Vms,
    [string]$Branch = 'capabilities'
)
. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$vmList = @(($Vms -join ',').Split(',', [StringSplitOptions]::RemoveEmptyEntries) | ForEach-Object { $_.Trim() })
$ca = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'install-lab-ca.ps1'))
$s = @"
Set-Location C:\repro
git fetch -q origin $Branch 2>&1 | Out-Null
git checkout -q -B $Branch origin/$Branch 2>&1 | Out-Null
'branch ' + (git rev-parse --short HEAD)
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\set-portrange.ps1 -Start 1025 -Num 64510 -TimeWaitSec 30
& { $ca }
"@
$r = Invoke-VmScriptParallel -Cfg $cfg -VmNames $vmList -Script $s
foreach ($k in ($r.Keys | Sort-Object)) { Write-OpsLog -Vm $k -Message (("$($r[$k])" -split "`n" | Where-Object { $_ -match '^branch|^CA-|port range|TcpTimedWaitDelay' } | ForEach-Object { $_.Trim() }) -join ' | ') }
foreach ($v in $vmList) { az vm restart -g $cfg.REPRO_RESOURCE_GROUP -n $v --no-wait --only-show-errors }
Start-Sleep -Seconds 60
Wait-VmPowerState -Cfg $cfg -Names $vmList -State 'VM running' -TimeoutMin 15
Write-OpsLog -Level RESULT -Message "Client VMs prepared and restarted: $($vmList -join ', ')."
