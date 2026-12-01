<#
.SYNOPSIS
    Schedules the Set-ReproTags runbook every 5 minutes and runs it once now. Idempotent.

.DESCRIPTION
    Automation schedules run at most hourly, so this creates 12 hourly schedules (tagguard-00 ... tagguard-55)
    offset by 5 minutes and links each to the runbook (job schedules). Existing schedules/links are left as they
    are (they are immutable). Called by deploy.ps1 after each deployment.
#>
[CmdletBinding()]
param(
    [string]$TagsJson = '{"CostControl":"Ignore","purpose":"conn-timeout-repro"}'
)

. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP
$api = '2023-11-01'

$aaId = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.Automation/automationAccounts', '--query', '[].id'))[0]
if (-not $aaId) { throw 'No Automation account in the RG (deploy main.bicep first).' }
$base = "https://management.azure.com$aaId"

function Get-StableGuid([string]$s) {
    $md5 = [Security.Cryptography.MD5]::Create()
    try { return ([guid]::new($md5.ComputeHash([Text.Encoding]::UTF8.GetBytes($s)))).ToString() } finally { $md5.Dispose() }
}

function Put([string]$url, [hashtable]$body) {
    $tmp = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($tmp, ($body | ConvertTo-Json -Depth 6 -Compress))
        Invoke-Az @('rest', '--method', 'put', '--url', $url, '--body', "@$tmp", '--headers', 'Content-Type=application/json') | Out-Null
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
}

$existing = @((Invoke-Az @('rest', '--method', 'get', '--url', "$base/schedules?api-version=$api")).value | ForEach-Object { $_.name })
$linkObjs = @((Invoke-Az @('rest', '--method', 'get', '--url', "$base/jobSchedules?api-version=$api")).value)
# Job links are immutable: replace links whose parameters are not the expected JSON-encoded values.
foreach ($l in $linkObjs) {
    if ($l.properties.schedule.name -like 'tagguard-*' -and $l.properties.parameters.ResourceGroupName -ne (ConvertTo-Json $rg -Compress)) {
        Invoke-Az @('rest', '--method', 'delete', '--url', "$base/jobSchedules/$($l.properties.jobScheduleId)?api-version=$api") | Out-Null
    }
}
$links = @((Invoke-Az @('rest', '--method', 'get', '--url', "$base/jobSchedules?api-version=$api")).value | ForEach-Object { $_.properties.schedule.name })
# Automation deserializes every parameter value as JSON, so strings must be JSON-encoded ("\"value\"").
$params = @{ ResourceGroupName = (ConvertTo-Json $rg -Compress); TagsJson = (ConvertTo-Json $TagsJson -Compress) }
$nextHour = [DateTime]::UtcNow.Date.AddHours([DateTime]::UtcNow.Hour + 1)
$created = 0

for ($m = 0; $m -lt 60; $m += 5) {
    $name = 'tagguard-{0:D2}' -f $m
    if ($existing -notcontains $name) {
        Put "$base/schedules/$($name)?api-version=$api" @{
            name = $name
            properties = @{ startTime = $nextHour.AddMinutes($m).ToString('yyyy-MM-ddTHH:mm:ssZ'); frequency = 'Hour'; interval = 1; timeZone = 'UTC'; description = 'Re-apply lab tags (every 5 min across 12 schedules).' }
        }
        $created++
    }
    if ($links -notcontains $name) {
        # Versioned seed: deleted job schedule ids cannot be reused.
        $id = Get-StableGuid "$aaId/$name/Set-ReproTags/v2"
        Put "$base/jobSchedules/$($id)?api-version=$api" @{ properties = @{ schedule = @{ name = $name }; runbook = @{ name = 'Set-ReproTags' }; parameters = $params } }
    }
}

# Run once now.
Put "$base/jobs/$([guid]::NewGuid().ToString())?api-version=$api" @{ properties = @{ runbook = @{ name = 'Set-ReproTags' }; parameters = $params } }
Write-OpsLog -Message ("Tag guard: {0} new schedule(s), 12 linked (every 5 min from {1:HH:mm} UTC); one run started now." -f $created, $nextHour)
