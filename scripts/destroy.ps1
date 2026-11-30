<#
.SYNOPSIS
    Deletes the WHOLE repro resource group (cluster, VMs, logs in Log Analytics, Grafana).
    You must type the resource group name to confirm.

.EXAMPLE
    ./scripts/destroy.ps1
    ./scripts/destroy.ps1 -PurgeKeyVault   # also purge the soft-deleted Key Vault afterwards
#>
[CmdletBinding()]
param(
    [switch]$PurgeKeyVault,
    [switch]$NoWait
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP

if ((az group exists -n $rg) -ne 'true') { Write-OpsLog -Message "Resource group $rg does not exist. Nothing to delete."; return }

$kvNames = @(Invoke-Az @('keyvault', 'list', '-g', $rg, '--query', '[].name'))
$resources = @(Invoke-Az @('resource', 'list', '-g', $rg, '--query', '[].{type:type}'))
Write-Host ''
Write-Host "This deletes resource group '$rg' and ALL $($resources.Count) resources in it:" -ForegroundColor Yellow
$resources | Group-Object type | Sort-Object Name | ForEach-Object { Write-Host ("  {0,3} x {1}" -f $_.Count, $_.Name) }
Write-Host 'Copy anything you need from L:\repro-logs and Log Analytics first.' -ForegroundColor Yellow
$answer = Read-Host "Type the resource group name ($rg) to confirm"
if ($answer -cne $rg) { Write-OpsLog -Level WARN -Message 'Not confirmed; nothing deleted.'; return }

$start = Get-Date
Write-OpsLog -Message "Deleting resource group $rg."
if ($NoWait) {
    az group delete -n $rg --yes --no-wait
    Write-OpsLog -Level RESULT -Message 'Delete requested (--no-wait). Check the portal until the RG is gone.'
    return
}
az group delete -n $rg --yes
if ($LASTEXITCODE -ne 0) { throw 'az group delete failed.' }
Write-OpsLog -Level RESULT -Message ("Resource group deleted in {0:hh\:mm\:ss}." -f ((Get-Date) - $start))

if (Test-Path $script:StateFile) {
    Rename-Item $script:StateFile ("pause-state{0}.destroyed-{1}.local.json" -f $script:Cfx, (Get-Date -Format 'yyyyMMdd-HHmm'))
}

if ($PurgeKeyVault) {
    foreach ($kv in $kvNames) {
        az keyvault purge -n $kv -l $cfg.REPRO_LOCATION
        Write-OpsLog -Message "Purged soft-deleted Key Vault $kv."
    }
}
else {
    Write-OpsLog -Message 'Key Vault is soft-deleted (7 days). Use -PurgeKeyVault to free the name now.'
}
