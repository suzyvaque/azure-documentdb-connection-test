<#
.SYNOPSIS
    Runs one scale / HA transition (bench-ops.ps1) while continuity probes run against the same system on two VMs at
    the same time: retryWrites=false on -ProbeVmNoRetry and retryWrites=true on -ProbeVmRetry. Baseline before and
    after the change, then the probes are stopped with their stop file and awaited (bench-wait.ps1).

.EXAMPLE
    ./scripts/bench-transition.ps1 -Target docdb -Label 'S1 M50->M60 HA off' -OpsAction DocdbTier -Tier M60
    ./scripts/bench-transition.ps1 -Target mongo -Label 'S1 M50->M60 HA off' -OpsAction MongoResize -Tier M60
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('docdb', 'mongo')][string]$Target,
    [Parameter(Mandatory)][string]$Label,
    [Parameter(Mandatory)][ValidateSet('DocdbTier', 'DocdbHa', 'MongoResize', 'MongoAddMembers', 'MongoRemoveMembers', 'MongoStepDown', 'MongoRestartPrimary')][string]$OpsAction,
    [string]$Tier,
    [string]$Mode,
    [string]$ProbeTier = 'M50',
    [string]$ProbeVmNoRetry = 'vm-probe',
    [string]$ProbeVmRetry = 'vm-load-02',
    [int]$BaselineSec = 120,
    [string]$Branch = 'capabilities'
)
. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg

$name = 'probe-' + ($Target) + '-' + ((Get-KstNow).ToString('HHmm'))
$stop = 'C:\repro-jobs\probe-stop.flag'
foreach ($p in @(@($ProbeVmNoRetry, 'false'), @($ProbeVmRetry, 'true'))) {
    $cmd = "`$env:REPRO_TARGET='$Target'; dotnet run -c Release --project src\Repro.Bench -- probe --transition '$Label' --retry-writes $($p[1]) --duration-min 120 --stop-file $stop --tier $ProbeTier"
    & "$PSScriptRoot\start-vm-job.ps1" -VmName $p[0] -Name $name -Branch $Branch -Command $cmd | Out-Null
}
Write-OpsLog -Message "Transition '$Label' ($Target): probes $name started; baseline $BaselineSec s (+ build time)."
Start-Sleep -Seconds (90 + $BaselineSec)

$opsArgs = @{ Action = $OpsAction }
if ($Tier) { $opsArgs.Tier = $Tier }
if ($Mode) { $opsArgs.Mode = $Mode }
$t0 = Get-Date
& "$PSScriptRoot\bench-ops.ps1" @opsArgs
Write-OpsLog -Level RESULT -Message ("Transition '{0}' ({1}): bench-ops {2} took {3:hh\:mm\:ss}." -f $Label, $Target, $OpsAction, ((Get-Date) - $t0))

Start-Sleep -Seconds $BaselineSec
[void](Invoke-VmScriptParallel -Cfg $cfg -VmNames @($ProbeVmNoRetry, $ProbeVmRetry) -Script "New-Item -ItemType File -Force '$stop' | Out-Null")
& "$PSScriptRoot\bench-wait.ps1" -Jobs "$ProbeVmNoRetry=$name,$ProbeVmRetry=$name" -MaxMinutes 10 -PollSec 60
