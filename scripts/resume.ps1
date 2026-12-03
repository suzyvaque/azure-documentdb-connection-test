<#
.SYNOPSIS
    Resume the lab: restore the cluster tier and HA mode saved by pause.ps1 (default M80 + HA on),
    start ALL tagged VMs, run one T0 probe from vm-probe as a health check. Idempotent.
    Capability benchmark (branch capabilities): the MongoDB nodes (mongo-0N, Linux, tag reproRole=mongo) carry the
    same purpose tag, so they are started too. Their Premium SSD v2 (PremiumV2_LRS) data disks are never converted.
    The ops-log copy runs on the Windows VMs only. The benchmark DocumentDB cluster (benchPart=true) is NOT touched:
    use scripts/bench-ops.ps1 -Action StartOfDay for it.

.EXAMPLE
    ./scripts/resume.ps1 -WhatIf
    ./scripts/resume.ps1
#>
[CmdletBinding(SupportsShouldProcess)]
param()

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$t0 = Get-Date

if (Test-Path $script:StateFile) {
    $state = Get-Content -Raw $script:StateFile | ConvertFrom-Json
    $targetTier = $state.cluster.tier
    $targetHa = $state.cluster.haMode
    Write-OpsLog -Message ("Resume: restoring state saved {0}: tier {1}, HA {2}." -f $state.savedKst, $targetTier, $targetHa)
}
else {
    $targetTier = 'M80'
    $targetHa = 'ZoneRedundantPreferred'
    Write-OpsLog -Level WARN -Message "No pause state file; defaulting to tier $targetTier with HA $targetHa."
}

function Stop-OnClusterError([string]$What, [string]$Err) {
    $short = $Err.Substring(0, [Math]::Min(300, $Err.Length))
    if ($Err -match '(?i)quota|exceed|limit|capacity') {
        Write-OpsLog -Level FAIL -Message ("{0} failed: insufficient DocumentDB quota/capacity in {1}. Request a quota increase for Azure DocumentDB in {1}, then re-run resume.ps1. Detail: {2}" -f $What, $cfg.REPRO_LOCATION, $short)
    }
    else { Write-OpsLog -Level FAIL -Message "$What failed: $short" }
    exit 1
}

# 1. Cluster: tier first, then HA
$cluster = Get-ReproCluster -Cfg $cfg
if ($cluster.Tier -ne $targetTier) {
    if ($PSCmdlet.ShouldProcess($cluster.Name, "Scale compute $($cluster.Tier) -> $targetTier")) {
        $err = Update-ReproCluster -Cfg $cfg -ClusterId $cluster.Id -Properties @{ compute = @{ tier = $targetTier } }
        if ($err) { Stop-OnClusterError "Scaling to $targetTier" $err }
        Write-OpsLog -Message "Compute restored to $targetTier."
    }
}
else { Write-OpsLog -Message "Compute already $targetTier." }

$cluster = Get-ReproCluster -Cfg $cfg
if ($cluster.HaMode -ne $targetHa) {
    if ($PSCmdlet.ShouldProcess($cluster.Name, "Set HA $($cluster.HaMode) -> $targetHa")) {
        $err = Update-ReproCluster -Cfg $cfg -ClusterId $cluster.Id -Properties @{ highAvailability = @{ targetMode = $targetHa } }
        if ($err) { Stop-OnClusterError "Enabling HA ($targetHa)" $err }
        Write-OpsLog -Message "HA restored to $targetHa."
    }
}
else { Write-OpsLog -Message "HA already $targetHa." }

# 2. Start all VMs in parallel (restore disk SKUs first: nightly governance may have converted Premium SSD to Standard HDD)
#    Premium SSD v2 (benchmark MongoDB data disks) is left alone: it cannot be converted to Premium_LRS.
$vms = @(Get-ReproVms -Cfg $cfg)
$wrongDisks = @(Invoke-Az @('disk', 'list', '-g', $cfg.REPRO_RESOURCE_GROUP, '--query', "[?sku.name!='Premium_LRS' && sku.name!='PremiumV2_LRS'].{name:name, sku:sku.name, state:diskState}") | Where-Object { $_ })
if ($wrongDisks.Count -gt 0) {
    if ($PSCmdlet.ShouldProcess(($wrongDisks.name -join ', '), 'Restore disk SKU to Premium_LRS')) {
        $running = @($vms | Where-Object { $_.powerState -ne 'VM deallocated' })
        if ($running) {
            az vm deallocate --ids $running.id --no-wait --only-show-errors
            Wait-VmPowerState -Cfg $cfg -Names $running.name -State 'VM deallocated'
        }
        foreach ($d in $wrongDisks) { Invoke-Az @('disk', 'update', '-g', $cfg.REPRO_RESOURCE_GROUP, '-n', $d.name, '--sku', 'Premium_LRS') | Out-Null }
        Write-OpsLog -Level WARN -Message ("Restored {0} disk(s) from {1} to Premium_LRS: {2}." -f $wrongDisks.Count, (($wrongDisks.sku | Select-Object -Unique) -join '/'), ($wrongDisks.name -join ', '))
        $vms = @(Get-ReproVms -Cfg $cfg)
    }
}
$toStart = @($vms | Where-Object { $_.powerState -ne 'VM running' })
if ($toStart.Count -gt 0) {
    if ($PSCmdlet.ShouldProcess(($toStart.name -join ', '), 'Start VMs')) {
        az vm start --ids $toStart.id --no-wait --only-show-errors
        Wait-VmPowerState -Cfg $cfg -Names $toStart.name -State 'VM running'
        Write-OpsLog -Message "Started $($toStart.Count) VM(s): $($toStart.name -join ', ')."
    }
}
else { Write-OpsLog -Message 'All VMs already running.' }

# 3. Health check: one T0 probe from vm-probe
$probeResult = 'skipped'
if ($vms.name -contains 'vm-probe' -and -not $WhatIfPreference) {
    $s = @'
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
foreach ($k in 'REPRO_KV_NAME', 'REPRO_VM_ROLE', 'REPRO_LOG_ROOT') { Set-Item "env:$k" ([Environment]::GetEnvironmentVariable($k, 'Machine')) }
Set-Location C:\repro
git pull --ff-only origin test 2>&1 | Select-Object -Last 1
if (-not (Test-Path 'C:\repro\src\Repro.Probe\Repro.Probe.csproj')) { 'SKIP: Repro.Probe is not in C:\repro yet.'; exit 0 }
dotnet run -c Release --project src\Repro.Probe -- t0 --once --profile bp 2>&1 | Select-Object -Last 12
'@
    $out = Invoke-VmScript -Cfg $cfg -VmName 'vm-probe' -Script $s
    Write-Host $out
    $probeResult = if ("$out" -match 'Probe #\d+:.*- OK') { 'OK' } elseif ("$out" -match 'SKIP') { 'skipped (probe not built yet)' } else { 'see output above' }
}

# 4. Mark state as resumed (renamed, not deleted)
if ((Test-Path $script:StateFile) -and $PSCmdlet.ShouldProcess($script:StateFile, 'Mark pause state as resumed')) {
    Rename-Item $script:StateFile ("pause-state{0}.resumed-{1}.local.json" -f $script:Cfx, (Get-Date -Format 'yyyyMMdd-HHmmss'))
}

$c = Get-ReproCluster -Cfg $cfg
$runningCount = @(Get-ReproVms -Cfg $cfg | Where-Object { $_.powerState -eq 'VM running' }).Count
Write-OpsLog -Level RESULT -Message ("Resumed: VMs running ({0}), tier {1}, HA {2}, T0 health probe {3}, elapsed {4:hh\:mm\:ss}." -f $runningCount, $c.Tier, $c.HaMode, $probeResult, ((Get-Date) - $t0))
Write-OpsLog -Level WARN -Message 'Cluster was rescaled/restarted - do not compare T1/T2/T4 results across a pause.'

if (-not $WhatIfPreference) {
    Send-OpsLogToVms -Cfg $cfg -VmNames @(Get-ReproWindowsVms -Cfg $cfg | Where-Object { $_.powerState -eq 'VM running' }).name -ScriptName 'resume'
}
