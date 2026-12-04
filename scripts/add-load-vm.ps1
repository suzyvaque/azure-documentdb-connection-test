<#
.SYNOPSIS
    Adds load VMs (vm-load-NN) by deploying ONLY infra/modules/vm.bicep - never main.bicep, which would
    re-apply the cluster tier/HA and fight a pause. Verifies each new VM against the original setup and
    prints a checklist. If the lab is paused, the new VM is left deallocated.

.EXAMPLE
    ./scripts/add-load-vm.ps1 -Count 2 -WhatIf
    ./scripts/add-load-vm.ps1 -Count 2

.NOTES
    Record loadVmCount in the run header of every test (the test CLIs take --load-vm-count).
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateRange(1, 8)][int]$Count = 1,
    # Capability benchmark: keep the new VMs running even though the 2-shard lab is paused.
    [switch]$KeepRunning
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP
$paused = Test-Path $script:StateFile
$p = Get-ReproParameters

# ---------- inputs discovered from the existing lab ----------
$vms = @(Get-ReproVms -Cfg $cfg)
$loads = @($vms | Where-Object { $_.name -match '^vm-load-(\d+)$' })
$maxIdx = ($loads | ForEach-Object { [int]($_.name -replace '^vm-load-', '') } | Measure-Object -Maximum).Maximum
if (-not $maxIdx) { $maxIdx = 0 }
$newNames = 1..$Count | ForEach-Object { 'vm-load-{0:D2}' -f [int]($maxIdx + $_) }

$refVm = if ($loads) { Invoke-Az @('vm', 'show', '-g', $rg, '-n', $loads[0].name) } else { $null }
$vmSize = if ($refVm) { $refVm.hardwareProfile.vmSize } elseif ($p.loadVmSize) { $p.loadVmSize } else { 'Standard_D16s_v5' }
$adminUser = if ($refVm) { $refVm.osProfile.adminUsername } elseif ($p.vmAdminUser) { $p.vmAdminUser } else { 'reproadmin' }
$secrets = Get-ReproSecrets

$subnetId = (Invoke-Az @('network', 'vnet', 'subnet', 'show', '-g', $rg, '--vnet-name', 'vnet-repro', '-n', 'snet-client')).id
$kv = @(Invoke-Az @('keyvault', 'list', '-g', $rg, '--query', '[].{name:name,id:id}'))[0]
$dcrIds = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.Insights/dataCollectionRules') | Where-Object { $_.name -like 'dcr-repro-*' } | ForEach-Object { $_.id })
$branch = if ($p.repoBranch) { $p.repoBranch } else { 'test' }
$repoUrl = if ($p.repoUrl) { $p.repoUrl } else { 'https://github.com/suzyvaque/azure-documentdb-connection-test' }
$setupUrl = if ($p.setupScriptUrl) { $p.setupScriptUrl } else { "https://raw.githubusercontent.com/suzyvaque/azure-documentdb-connection-test/$branch/scripts/vm-setup.ps1" }

Write-OpsLog -Message ("Adding {0} load VM(s): {1} ({2}). Existing load VMs: {3}. Lab paused: {4}. DCRs: {5}." -f $Count, ($newNames -join ', '), $vmSize, $loads.Count, $paused, $dcrIds.Count)
if ($dcrIds.Count -ne 3) { throw "Expected 3 DCRs (dcr-repro-*), found $($dcrIds.Count)." }

# Port range reference from a running load VM (same range on every load VM)
$refPort = $null
$runningLoads = @($loads | Where-Object { $_.powerState -eq 'VM running' })
if ($runningLoads) {
    $o = Invoke-VmScript -Cfg $cfg -VmName $runningLoads[0].name -Script "& 'C:\repro\scripts\set-portrange.ps1' -Show"
    try { $refPort = ("$o".Trim() | ConvertFrom-Json) } catch { $refPort = $null }
}
if (-not $refPort) { $refPort = [pscustomobject]@{ start = 49152; num = 16384 }; Write-OpsLog -Level WARN -Message 'No running load VM to read the port range from; expecting the Windows default (49152/16384).' }

if (-not $PSCmdlet.ShouldProcess(($newNames -join ', '), "Deploy infra/modules/vm.bicep ($vmSize)")) { return }

# ---------- deploy VM module only ----------
$template = Join-Path $script:RepoRoot 'infra\modules\vm.bicep'
foreach ($n in $newNames) {
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("addvm-{0}.json" -f [guid]::NewGuid().ToString('N'))
    $params = @{
        '$schema'      = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters     = @{
            tags           = @{ value = @{ purpose = $script:PurposeTag; CostControl = 'Ignore' } }
            vmName         = @{ value = $n }
            role           = @{ value = 'load' }
            vmSize         = @{ value = $vmSize }
            subnetId       = @{ value = $subnetId }
            adminUser      = @{ value = $adminUser }
            adminPassword  = @{ value = $secrets.vmAdminPassword }
            keyVaultName   = @{ value = $kv.name }
            dcrIds         = @{ value = $dcrIds }
            repoUrl        = @{ value = $repoUrl }
            repoBranch     = @{ value = $branch }
            setupScriptUrl = @{ value = $setupUrl }
        }
    }
    try {
        [IO.File]::WriteAllText($tmp, ($params | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false))
        az deployment group create -g $rg -n "add-$n" -f $template -p "@$tmp" --no-wait --only-show-errors
        if ($LASTEXITCODE -ne 0) { throw "Deployment submit failed for $n." }
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
    Write-OpsLog -Message "Deployment add-$n submitted."
}
foreach ($n in $newNames) {
    az deployment group wait -g $rg -n "add-$n" --created --interval 30 --timeout 3600 --only-show-errors
    $st = az deployment group show -g $rg -n "add-$n" --query properties.provisioningState -o tsv
    if ($st -ne 'Succeeded') { throw "Deployment add-$n ended in state $st." }
    Write-OpsLog -Message "Deployment add-$n succeeded."
}

# ---------- verify ----------
$checkScript = @'
$j = if (Test-Path 'C:\repro-setup.json') { Get-Content -Raw 'C:\repro-setup.json' | ConvertFrom-Json } else { $null }
$t = (netsh int ipv4 show dynamicport tcp) -join ' '
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
[pscustomobject]@{
  lDrive    = [bool](Get-Volume -DriveLetter L -ErrorAction SilentlyContinue)
  dotnet8   = [bool]((& dotnet --list-sdks 2>$null) -match '^8\.')
  git       = [bool](Get-Command git -ErrorAction SilentlyContinue)
  branch    = if (Test-Path 'C:\repro\.git') { (& git -C C:\repro rev-parse --abbrev-ref HEAD).Trim() } else { '' }
  clock     = if ($j) { $j.clockOffsetS } else { $null }
  portStart = if ($t -match 'Start Port\s*:\s*(\d+)') { [int]$Matches[1] } else { $null }
  portNum   = if ($t -match 'Number of Ports\s*:\s*(\d+)') { [int]$Matches[1] } else { $null }
} | ConvertTo-Json -Compress
'@

$allOk = $true
foreach ($n in $newNames) {
    $vm = Invoke-Az @('vm', 'show', '-g', $rg, '-n', $n)
    $nic = Invoke-Az @('network', 'nic', 'show', '--ids', $vm.networkProfile.networkInterfaces[0].id)
    $shutdown = Invoke-Az -AllowFail @('resource', 'show', '-g', $rg, '--resource-type', 'Microsoft.DevTestLab/schedules', '-n', "shutdown-computevm-$n")
    $ra = @(Invoke-Az @('role', 'assignment', 'list', '--assignee', $vm.identity.principalId, '--scope', $kv.id, '--query', "[?roleDefinitionName=='Key Vault Secrets User']"))
    $ama = Invoke-Az -AllowFail @('vm', 'extension', 'show', '-g', $rg, '--vm-name', $n, '-n', 'AzureMonitorWindowsAgent')
    $assoc = Invoke-Az @('rest', '--method', 'get', '--url', "https://management.azure.com$($vm.id)/providers/Microsoft.Insights/dataCollectionRuleAssociations?api-version=2023-03-11")
    $assocIds = @($assoc.value | ForEach-Object { $_.properties.dataCollectionRuleId.ToLower() })
    $remote = $null
    try { $remote = ("$(Invoke-VmScript -Cfg $cfg -VmName $n -Script $checkScript)".Trim() | ConvertFrom-Json) } catch { }

    if ($remote -and ($remote.portStart -ne $refPort.start -or $remote.portNum -ne $refPort.num)) {
        Write-OpsLog -Level WARN -Message ("{0}: port range {1}/{2} differs from load VMs ({3}/{4}); applying set-portrange.ps1." -f $n, $remote.portStart, $remote.portNum, $refPort.start, $refPort.num)
        [void](Invoke-VmScript -Cfg $cfg -VmName $n -Script ("& 'C:\repro\scripts\set-portrange.ps1' -Start {0} -Num {1}" -f $refPort.start, $refPort.num))
        $remote = ("$(Invoke-VmScript -Cfg $cfg -VmName $n -Script $checkScript)".Trim() | ConvertFrom-Json)
    }

    $checks = [ordered]@{
        'tag purpose=conn-timeout-repro'         = ($vm.tags.purpose -eq $script:PurposeTag)
        'subnet snet-client'                     = ($nic.ipConfigurations[0].subnet.id -like '*/subnets/snet-client')
        'no public IP'                           = (-not $nic.ipConfigurations[0].publicIPAddress)
        'no auto-shutdown schedule'              = [bool]($shutdown -and $shutdown.PSObject.Properties['Failed'])
        'data disk L:'                           = [bool]($remote -and $remote.lDrive)
        '.NET 8 SDK'                             = [bool]($remote -and $remote.dotnet8)
        'Git'                                    = [bool]($remote -and $remote.git)
        "repo checkout on branch $branch"        = [bool]($remote -and $remote.branch -eq $branch)
        'managed identity + KV secret read'      = ($vm.identity.principalId -and $ra.Count -ge 1)
        'Azure Monitor Agent'                    = [bool]($ama -and -not $ama.PSObject.Properties['Failed'] -and $ama.provisioningState -eq 'Succeeded')
        'DCR associations (events/human/perf)'   = (@($dcrIds | Where-Object { $assocIds -notcontains $_.ToLower() }).Count -eq 0)
        "TCP dynamic ports $($refPort.start)/$($refPort.num)" = [bool]($remote -and $remote.portStart -eq $refPort.start -and $remote.portNum -eq $refPort.num)
        'clock offset recorded'                  = [bool]($remote -and $null -ne $remote.clock)
    }
    Write-Host ''
    Write-Host "Checklist $n" -ForegroundColor Cyan
    foreach ($k in $checks.Keys) {
        $ok = [bool]$checks[$k]
        if (-not $ok) { $allOk = $false }
        Write-Host ("  [{0}] {1}" -f $(if ($ok) { ' OK ' } else { 'FAIL' }), $k) -ForegroundColor $(if ($ok) { 'Green' } else { 'Red' })
    }
}

if ($paused -and -not $KeepRunning) {
    az vm deallocate --ids (@($newNames | ForEach-Object { (Invoke-Az @('vm', 'show', '-g', $rg, '-n', $_)).id })) --no-wait --only-show-errors
    Wait-VmPowerState -Cfg $cfg -Names $newNames -State 'VM deallocated'
    Write-OpsLog -Level WARN -Message 'The lab is paused: new VM(s) deallocated. Run scripts/resume.ps1 before testing.'
}

$total = @(Get-ReproVms -Cfg $cfg | Where-Object { $_.name -like 'vm-load-*' }).Count
Write-OpsLog -Level $(if ($allOk) { 'RESULT' } else { 'FAIL' }) -Message ("Added {0} load VM(s); loadVmCount is now {1}. Checklist: {2}. Record loadVmCount={1} in the run header of new runs." -f $Count, $total, $(if ($allOk) { 'all OK' } else { 'FAILURES above' }))
if (-not $paused -or $KeepRunning) { Send-OpsLogToVms -Cfg $cfg -VmNames $newNames -ScriptName 'add-load-vm' }
