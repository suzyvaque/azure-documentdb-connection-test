<#
.SYNOPSIS
    Deletes ONLY the capability-benchmark resources (tag benchPart=true) from the lab RG: the benchmark DocumentDB
    cluster and its private endpoint (+ DNS zone group records), the MongoDB VMs with their NICs, OS and data disks,
    the Key Vault role assignments of those VMs, dcr-bench-linux, and the NSG rule AllowBenchMongoInVnet.
    Waits, then verifies that none remain and that the lab cluster is still there. Never touches the existing lab.

.NOTES
    Key Vault secrets (bench-docdb-conn*, bench-mongo-*) cannot be deleted from the operator machine: the vault has
    public network access disabled. They are inert without the resources and disappear with the RG (destroy.ps1).
    The local DPAPI file %LOCALAPPDATA%\docdb-repro\bench-secrets.clixml is kept (delete it by hand if wanted).

.EXAMPLE
    ./scripts/destroy-bench.ps1            # lists what will be deleted, asks you to type DESTROY-BENCH
    ./scripts/destroy-bench.ps1 -Yes
#>
[CmdletBinding()]
param(
    [switch]$Yes
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP
$t0 = Get-Date

# Names that belong to the lab: never deleted even if somebody tagged them benchPart=true.
$labPattern = '^(vm-probe|vm-load-\d+|nic-vm-|osdisk-vm-|logdisk-vm-|docdb-repro-|pe-docdb$|pe-kv$|dcr-repro-|kv-repro-|law-repro$|vnet-repro$|nsg-snet-client$|amg-repro-|aa-repro-|nat-repro$|pip-nat-repro$|bas-)'

function Get-BenchLeftovers {
    $tagged = @(Invoke-Az @('resource', 'list', '-g', $rg, '--tag', 'benchPart=true', '--query', '[].{id:id, name:name, type:type}') | Where-Object { $_ })
    $tagged = @($tagged | Where-Object { $_.type -ne 'Microsoft.KeyVault/vaults/secrets' })
    # OS disks are created implicitly by the VM and are not tagged.
    $osDisks = @(Invoke-Az @('disk', 'list', '-g', $rg, '--query', "[?starts_with(name, 'osdisk-mongo-')].{id:id, name:name, type:type}") | Where-Object { $_ })
    $rule = Invoke-Az -AllowFail @('network', 'nsg', 'rule', 'show', '-g', $rg, '--nsg-name', 'nsg-snet-client', '-n', 'AllowBenchMongoInVnet', '--query', '{id:id, name:name, type:type}')
    $all = @($tagged) + @($osDisks | Where-Object { $tagged.id -notcontains $_.id })
    if ($rule -and -not $rule.PSObject.Properties['Failed']) { $all += $rule }
    return @($all)
}

$lab = Get-ReproCluster -Cfg $cfg
$items = @(Get-BenchLeftovers)
$bad = @($items | Where-Object { $_.name -match $labPattern -and $_.name -ne 'AllowBenchMongoInVnet' })
if ($bad) { throw ("Refusing: lab resource(s) carry benchPart=true: {0}. Remove the tag first." -f ($bad.name -join ', ')) }
if ($items.Count -eq 0) { Write-OpsLog -Message 'No benchmark resources found. Nothing to delete.'; return }

$vms = @($items | Where-Object { $_.type -eq 'Microsoft.Compute/virtualMachines' })
Write-Host ''
Write-Host "Deletes $($items.Count) benchmark resource(s) from '$rg' (lab cluster $($lab.Name) and lab VMs are not touched):" -ForegroundColor Yellow
$items | Sort-Object type, name | ForEach-Object { Write-Host ("  {0,-55} {1}" -f $_.type, $_.name) }
Write-Host 'Benchmark data (MongoDB disks, benchmark cluster) is lost. Export results first (scripts/bench-export.ps1).' -ForegroundColor Yellow
if (-not $Yes) {
    $answer = Read-Host 'Type DESTROY-BENCH to confirm'
    if ($answer -cne 'DESTROY-BENCH') { Write-OpsLog -Level WARN -Message 'Not confirmed; nothing deleted.'; return }
}
Write-OpsLog -Message "Destroying the capability benchmark in $rg ($($items.Count) resources)."

# 1. Key Vault role assignments of the MongoDB VMs (they would be left orphaned)
$kvId = @(Invoke-Az @('keyvault', 'list', '-g', $rg, '--query', '[].id'))[0]
foreach ($v in $vms) {
    $pid_ = (Invoke-Az @('vm', 'show', '--ids', $v.id, '--query', 'identity.principalId'))
    if (-not $pid_) { continue }
    $ras = @(Invoke-Az @('role', 'assignment', 'list', '--scope', $kvId, '--query', "[?principalId=='$pid_'].id") | Where-Object { $_ })
    foreach ($ra in $ras) { Invoke-Az @('role', 'assignment', 'delete', '--ids', $ra) | Out-Null }
    Write-OpsLog -Message "$($v.name): removed $($ras.Count) Key Vault role assignment(s)."
}

# 2. VMs (deleteOption=Delete removes NIC, OS and data disks; DCR associations go with the VM)
if ($vms) {
    az vm delete --ids $vms.id --yes --no-wait --only-show-errors
    $deadline = (Get-Date).AddMinutes(30)
    do {
        Start-Sleep -Seconds 20
        $left = @(Invoke-Az @('vm', 'list', '-g', $rg, '--query', "[?tags.benchPart=='true'].name") | Where-Object { $_ })
    } while ($left.Count -gt 0 -and (Get-Date) -lt $deadline)
    if ($left.Count -gt 0) { throw "VMs still present after 30 min: $($left -join ', ')." }
    Write-OpsLog -Message "Deleted VM(s): $($vms.name -join ', ')."
}

# 3. Leftover NICs / disks (if a deleteOption did not apply)
$rest = @(Get-BenchLeftovers | Where-Object { $_.type -in 'Microsoft.Network/networkInterfaces', 'Microsoft.Compute/disks' })
foreach ($r in $rest) { Invoke-Az @('resource', 'delete', '--ids', $r.id) | Out-Null; Write-OpsLog -Message "Deleted $($r.type) $($r.name)." }

# 4. Private endpoint (removes the zone group and its A records), then the cluster
foreach ($pe in @(Get-BenchLeftovers | Where-Object { $_.type -eq 'Microsoft.Network/privateEndpoints' })) {
    Invoke-Az @('network', 'private-endpoint', 'delete', '--ids', $pe.id) | Out-Null
    Write-OpsLog -Message "Deleted private endpoint $($pe.name)."
}
foreach ($cl in @(Get-BenchLeftovers | Where-Object { $_.type -eq 'Microsoft.DocumentDB/mongoClusters' })) {
    # Diagnostic settings outlive their resource (and would reattach to a re-created cluster of the same name).
    Invoke-Az -AllowFail @('monitor', 'diagnostic-settings', 'delete', '--resource', $cl.id, '-n', 'diag-to-law-repro') | Out-Null
    $ts = Get-Date
    Invoke-Az @('resource', 'delete', '--ids', $cl.id) | Out-Null
    Write-OpsLog -Message ("Deleted cluster {0} in {1:hh\:mm\:ss}." -f $cl.name, ((Get-Date) - $ts))
}

# 5. Everything else tagged benchPart=true (DCR, ...) and the NSG rule
foreach ($r in @(Get-BenchLeftovers)) {
    if ($r.name -eq 'AllowBenchMongoInVnet') {
        Invoke-Az @('network', 'nsg', 'rule', 'delete', '-g', $rg, '--nsg-name', 'nsg-snet-client', '-n', 'AllowBenchMongoInVnet') | Out-Null
    }
    else { Invoke-Az @('resource', 'delete', '--ids', $r.id) | Out-Null }
    Write-OpsLog -Message "Deleted $($r.type) $($r.name)."
}

# 6. Verify
Start-Sleep -Seconds 10
$remain = @(Get-BenchLeftovers)
$labNow = Get-ReproCluster -Cfg $cfg
if ($remain.Count -gt 0) {
    Write-OpsLog -Level FAIL -Message ("Still present: {0}. Rerun destroy-bench.ps1." -f (($remain | ForEach-Object { "$($_.type)/$($_.name)" }) -join ', '))
    exit 1
}
Write-OpsLog -Level RESULT -Message ("Benchmark destroyed in {0:hh\:mm\:ss}; no benchPart=true resources remain. Lab cluster {1} still present ({2})." -f ((Get-Date) - $t0), $labNow.Name, $labNow.ProvisioningState)
Write-OpsLog -Level WARN -Message 'Key Vault secrets bench-docdb-conn, bench-docdb-conn-template and bench-mongo-* remain: the vault is private (no data-plane access from this machine). They are removed with the RG (destroy.ps1).'
$win = @(Get-ReproWindowsVms -Cfg $cfg | Where-Object { $_.powerState -eq 'VM running' })
if ($win) { Send-OpsLogToVms -Cfg $cfg -VmNames $win.name -ScriptName 'destroy-bench' }
