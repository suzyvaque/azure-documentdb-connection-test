<#
.SYNOPSIS
    Pause the lab to save cost: deallocate ALL tagged VMs, disable HA, scale the cluster down to the
    lowest compute tier it accepts. Shard count and storage cannot be reduced and are left as is.
    Never touches data/collections and never deletes anything. Idempotent.
    Capability benchmark (branch capabilities): the MongoDB nodes (mongo-0N, Linux, tag reproRole=mongo) carry the
    same purpose tag, so they are deallocated too (their Premium SSD v2 disks are kept and keep billing). The RUNNING
    marker check and the ops-log copy run on the Windows VMs only. The benchmark DocumentDB cluster (benchPart=true)
    is NOT touched: use scripts/bench-ops.ps1 -Action EndOfDay for it.

.EXAMPLE
    ./scripts/pause.ps1 -WhatIf     # print the plan only
    ./scripts/pause.ps1
    ./scripts/pause.ps1 -Force      # even if a L:\repro-logs\RUNNING-* marker exists on a VM
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Force
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$t0 = Get-Date
# Ascending; the first one the cluster accepts wins. Burstable tiers may reject multi-shard/HA-capable clusters.
$tiers = 'M10', 'M20', 'M25', 'M30', 'M40', 'M50', 'M60', 'M80', 'M200'

$vms = @(Get-ReproVms -Cfg $cfg)
$running = @($vms | Where-Object { $_.powerState -eq 'VM running' })
# RunPowerShellScript only on the Windows VMs (the benchmark's Linux MongoDB nodes have no L:\ markers)
$runningWin = @($running | Where-Object { $_.role -ne 'mongo' })
$cluster = Get-ReproCluster -Cfg $cfg
Write-OpsLog -Message ("Pause requested. Cluster {0}: tier {1}, HA {2}, shards {3}, storage {4} GB. VMs: {5} ({6} running)." -f $cluster.Name, $cluster.Tier, $cluster.HaMode, $cluster.ShardCount, $cluster.StorageGb, $vms.Count, $running.Count)

# 1. Refuse while a test is running (each test process writes L:\repro-logs\RUNNING-{runId})
if ($runningWin.Count -gt 0) {
    $r = Invoke-VmScriptParallel -Cfg $cfg -VmNames $runningWin.name -Script @'
$live = @()
foreach ($m in @(Get-ChildItem 'L:\repro-logs' -Filter 'RUNNING*' -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike '*.stale' })) {
    $procId = if ((Get-Content $m.FullName -Raw) -match 'pid=(\d+)') { [int]$Matches[1] } else { 0 }
    if ($procId -and (Get-Process -Id $procId -ErrorAction SilentlyContinue)) { $live += $m.Name }
    else { Rename-Item $m.FullName ($m.Name + '.stale') -ErrorAction SilentlyContinue; "STALE $($m.Name)" }
}
if ($live) { 'RUNNING ' + ($live -join ',') } else { 'IDLE' }
'@
    foreach ($k in $r.Keys) { foreach ($l in ("$($r[$k])" -split "`n" | Where-Object { $_ -like 'STALE *' })) { Write-OpsLog -Level WARN -Message "$($k): ignored stale marker $($l.Substring(6).Trim()) (its process is gone)." } }
    $busy = @($r.Keys | Where-Object { "$($r[$_])" -match '(?m)^RUNNING ' })
    $unknown = @($r.Keys | Where-Object { "$($r[$_])" -match 'RUNCOMMAND-ERROR' })
    if ($unknown) { Write-OpsLog -Level WARN -Message "Could not check RUNNING marker on: $($unknown -join ', ')." }
    if ($busy) {
        if (-not $Force) { Write-OpsLog -Level FAIL -Message "A test is running on: $($busy -join ', '). Not pausing. Use -Force to override."; exit 1 }
        Write-OpsLog -Level WARN -Message "A test is running on: $($busy -join ', '). Continuing because -Force was given."
    }
}

# 2. Save state (keep the ORIGINAL config if a previous pause already saved it)
if (Test-Path $script:StateFile) {
    $state = Get-Content -Raw $script:StateFile | ConvertFrom-Json
    Write-OpsLog -Message ("Existing pause state from {0} kept (original tier {1}, HA {2})." -f $state.savedKst, $state.cluster.tier, $state.cluster.haMode)
}
else {
    $state = [pscustomobject]@{
        savedUtc   = [DateTime]::UtcNow.ToString('o')
        savedKst   = (Get-KstNow).ToString('yyyy-MM-dd HH:mm:ss')
        cluster    = [pscustomobject]@{ name = $cluster.Name; tier = $cluster.Tier; haMode = $cluster.HaMode; shardCount = $cluster.ShardCount; storageGb = $cluster.StorageGb }
        vms        = @($vms | ForEach-Object { [pscustomobject]@{ name = $_.name; role = $_.role; size = $_.size; powerState = $_.powerState } })
        pausedTier = $null
    }
    if ($PSCmdlet.ShouldProcess($script:StateFile, 'Save original cluster config and VM list')) {
        New-Item -ItemType Directory -Force (Split-Path $script:StateFile) | Out-Null
        $state | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 $script:StateFile
        Write-OpsLog -Message "Saved pause state to .state/$(Split-Path -Leaf $script:StateFile)."
    }
}

# Leave a line in the VMs' ops log before they go down
if ($runningWin.Count -gt 0 -and $PSCmdlet.ShouldProcess(($runningWin.name -join ', '), 'Write ops log line')) {
    Send-OpsLogToVms -Cfg $cfg -VmNames $runningWin.name -ScriptName 'pause'
}

# 3. Deallocate all VMs in parallel
$toStop = @($vms | Where-Object { $_.powerState -ne 'VM deallocated' })
if ($toStop.Count -gt 0) {
    if ($PSCmdlet.ShouldProcess(($toStop.name -join ', '), 'Deallocate VMs')) {
        az vm deallocate --ids $toStop.id --no-wait --only-show-errors
        Wait-VmPowerState -Cfg $cfg -Names $toStop.name -State 'VM deallocated'
        Write-OpsLog -Message "Deallocated $($toStop.Count) VM(s): $($toStop.name -join ', ')."
    }
}
else { Write-OpsLog -Message 'All VMs already deallocated.' }

# 4a. HA off
if ($cluster.HaMode -ne 'Disabled') {
    if ($PSCmdlet.ShouldProcess($cluster.Name, 'Disable high availability')) {
        $err = Update-ReproCluster -Cfg $cfg -ClusterId $cluster.Id -Properties @{ highAvailability = @{ targetMode = 'Disabled' } }
        if ($err) { Write-OpsLog -Level FAIL -Message "Disabling HA failed: $($err.Substring(0, [Math]::Min(300, $err.Length)))"; exit 1 }
        Write-OpsLog -Message 'HA disabled.'
    }
}
else { Write-OpsLog -Message 'HA already disabled.' }

# 4b. Scale compute down: try lowest tier first, fall back upward
$cluster = Get-ReproCluster -Cfg $cfg
$curIdx = [Array]::IndexOf($tiers, $cluster.Tier)
$finalTier = $cluster.Tier
if ($state.pausedTier -and $cluster.Tier -eq $state.pausedTier) {
    Write-OpsLog -Message "Cluster already at paused tier $($cluster.Tier)."
}
elseif ($curIdx -le 0) {
    Write-OpsLog -Message "Cluster tier $($cluster.Tier) is already the lowest known tier (or unknown); not scaling."
}
else {
    foreach ($t in $tiers[0..($curIdx - 1)]) {
        if (-not $PSCmdlet.ShouldProcess($cluster.Name, "Scale compute $($cluster.Tier) -> $t (fall back upward if rejected)")) { break }
        $err = Update-ReproCluster -Cfg $cfg -ClusterId $cluster.Id -Properties @{ compute = @{ tier = $t } }
        if (-not $err) { $finalTier = $t; Write-OpsLog -Message "Compute scaled to $t."; break }
        Write-OpsLog -Level WARN -Message ("Tier {0} rejected: {1}" -f $t, $err.Substring(0, [Math]::Min(200, $err.Length)))
        $c = Get-ReproCluster -Cfg $cfg
        if ($c.ProvisioningState -ne 'Succeeded') { Write-OpsLog -Level FAIL -Message "Cluster is in state $($c.ProvisioningState) after a rejected scale. Stop and check the portal."; exit 1 }
    }
    if ($finalTier -ne $cluster.Tier -and (Test-Path $script:StateFile) -and -not $WhatIfPreference) {
        $state.pausedTier = $finalTier
        $state | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 $script:StateFile
    }
}

# 5. Summary
$c = Get-ReproCluster -Cfg $cfg
$dealloc = @(Get-ReproVms -Cfg $cfg | Where-Object { $_.powerState -eq 'VM deallocated' }).Count
Write-OpsLog -Level RESULT -Message ("Paused: VMs deallocated ({0}), tier {1}, HA {2}, state {3}, elapsed {4:hh\:mm\:ss}." -f $dealloc, $c.Tier, $(if ($c.HaMode -eq 'Disabled') { 'off' } else { $c.HaMode }), $c.ProvisioningState, ((Get-Date) - $t0))
