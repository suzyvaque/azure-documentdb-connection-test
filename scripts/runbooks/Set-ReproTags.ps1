<#
.SYNOPSIS
    Azure Automation runbook (PowerShell 7.2, system-assigned identity with Tag Contributor on the RG).
    Re-applies the lab tags (default CostControl=Ignore, purpose=conn-timeout-repro) to the resource group
    and every resource in it. Only writes when a tag is missing or different (merge, never removes tags).
    Scheduled every 5 minutes by scripts/setup-tag-guard.ps1 (12 hourly schedules offset by 5 min).
#>
param(
    [Parameter(Mandatory)][string]$ResourceGroupName,
    [string]$TagsJson = '{"CostControl":"Ignore","purpose":"conn-timeout-repro"}'
)

$ErrorActionPreference = 'Stop'
Connect-AzAccount -Identity | Out-Null
$want = $TagsJson | ConvertFrom-Json -AsHashtable

function Test-NeedsTags($current) {
    foreach ($k in $want.Keys) {
        if (-not $current -or -not $current.ContainsKey($k) -or $current[$k] -ne $want[$k]) { return $true }
    }
    return $false
}

$rg = Get-AzResourceGroup -Name $ResourceGroupName
$targets = @([pscustomobject]@{ Id = $rg.ResourceId; Tags = $rg.Tags })
$targets += Get-AzResource -ResourceGroupName $ResourceGroupName | ForEach-Object { [pscustomobject]@{ Id = $_.ResourceId; Tags = $_.Tags } }

$updated = 0; $failed = 0
foreach ($t in $targets) {
    if (-not (Test-NeedsTags $t.Tags)) { continue }
    try {
        Update-AzTag -ResourceId $t.Id -Tag $want -Operation Merge | Out-Null
        $updated++
    }
    catch {
        $failed++
        Write-Warning ("Could not tag {0}: {1}" -f ($t.Id -split '/')[-1], $_.Exception.Message)
    }
}
Write-Output ("Checked {0} resource(s): {1} re-tagged, {2} failed." -f $targets.Count, $updated, $failed)
