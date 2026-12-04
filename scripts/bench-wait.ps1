<#
.SYNOPSIS
    Waits for scheduled jobs on lab VMs (start-vm-job.ps1) with a hard time budget. When every job is done - or the
    budget runs out, or polling keeps failing - it can run the end-of-day shutdown so the lab never idles unattended.

.DESCRIPTION
    A job counts as done when its State shows "task: Ready". Polls that return no "task:" line (run-command / az
    failure) are counted. After -MaxPollFailures consecutive failures, or after -MaxMinutes, the script stops waiting.
    -EndOfDay then runs bench-ops.ps1 -Action EndOfDay (bench cluster M40 HA off, MongoDB VMs deallocated) and
    deallocates the Windows client VMs - also when the budget ran out (a still-running job is cut; stated in the log).

.EXAMPLE
    ./scripts/bench-wait.ps1 -Jobs vm-load-01=night-docdb,vm-load-02=night-mongo -MaxMinutes 200 -EndOfDay
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string[]]$Jobs,           # vm=jobName
    [int]$MaxMinutes = 240,
    [int]$PollSec = 180,
    [int]$MaxPollFailures = 5,
    [switch]$EndOfDay
)
. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg

$pending = @{}
foreach ($j in ($Jobs -join ',').Split(',', [StringSplitOptions]::RemoveEmptyEntries)) { $vm, $name = $j.Trim().Split('=', 2); $pending["$vm/$name"] = @($vm, $name) }
$deadline = (Get-Date).AddMinutes($MaxMinutes)
$fails = 0
$reason = 'all jobs done'
Write-OpsLog -Message ("Waiting for {0} (budget {1} min, end of day {2})." -f (($pending.Keys | Sort-Object) -join ', '), $MaxMinutes, $(if ($EndOfDay) { 'on' } else { 'off' }))
while ($pending.Count -gt 0) {
    if ((Get-Date) -gt $deadline) { $reason = "time budget $MaxMinutes min exceeded"; break }
    if ($fails -ge $MaxPollFailures) { $reason = "$fails consecutive poll failures"; break }
    Start-Sleep -Seconds $PollSec
    foreach ($key in @($pending.Keys)) {
        $vmName, $name = $pending[$key]
        $out = (& "$PSScriptRoot\start-vm-job.ps1" -VmName $vmName -Name $name -State *>&1 | ForEach-Object { "$_" }) -join "`n"
        if ($out -notmatch 'task: (\w+)') { $fails++; Write-OpsLog -Level WARN -Message "Poll of $key failed ($fails in a row)."; continue }
        $fails = 0
        if ($Matches[1] -eq 'Ready') { Write-OpsLog -Message "$key finished."; $pending.Remove($key) }
    }
}
if ($pending.Count -gt 0) { Write-OpsLog -Level WARN -Message "Stopped waiting: $reason; not confirmed finished: $(($pending.Keys | Sort-Object) -join ', ')." }
else { Write-OpsLog -Level RESULT -Message 'All jobs finished.' }

if ($EndOfDay) {
    $win = @(Get-ReproVms -Cfg $cfg | Where-Object { $_.role -ne 'mongo' -and $_.powerState -eq 'VM running' })
    foreach ($v in $win) { az vm deallocate -g $cfg.REPRO_RESOURCE_GROUP -n $v.name --no-wait --only-show-errors }
    Write-OpsLog -Message ("Deallocation requested: {0}." -f (($win.name) -join ', '))
    & "$PSScriptRoot\bench-ops.ps1" -Action EndOfDay
}
