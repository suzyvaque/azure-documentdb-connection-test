<#
.SYNOPSIS
    Exports the capability-benchmark events (bench.step / bench.result / bench.probe) from Log Analytics
    to results\bench\bench-<yyyyMMdd>.json for scripts\bench_report.py. Read-only (Log Analytics query only).

.DESCRIPTION
    Queries ReproEvents_CL in the lab workspace 'law-repro' and writes a JSON array of
    { tsUtc, phase, runId, vm, extra }. The output is meant for the PUBLIC repo, so every field whose value
    (or key) looks like a host name, IP address, connection string, GUID or a literal from the git-ignored
    .scan-denylist.local is dropped. Only counts are printed, never the dropped values.
    serverCpuPct / serverMemPct / serverIops (null from the client) are filled per bench.step / bench.probe with the max
    over [startUtc, endUtc] widened to whole minutes: docdb from AzureMetrics (Maximum of CpuPercent / MemoryPercent /
    IOPS of the DOCDB-BENCH-* cluster), mongo from Perf (max across mongo-* nodes; IOPS = sum over data disks).
    serverMemGiB = serverMemPct x the tier memory (M50 32, M60 64, M80 128 GiB). bench.verdict (capacity-test stage
    verdicts) is exported as well.
    No resource or computer names are written. Missing tables / rows leave the values null.
    Windows PowerShell 5.1 compatible.

.PARAMETER Days
    Time range = the last N days (default 7). Ignored when -Since is given.

.PARAMETER Since
    Start of the time range (UTC if no offset is given).

.PARAMETER Until
    End of the time range (default: now).

.PARAMETER OutFile
    Output path (default results\bench\bench-<yyyyMMdd of -Until, UTC>.json).

.EXAMPLE
    ./scripts/bench-export.ps1                     # last 7 days
    ./scripts/bench-export.ps1 -Since 2026-12-07 -Until 2026-12-12
    python scripts\bench_report.py results\bench\*.json -o results\compare-documentdb-vs-mongodb.html
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 90)][int]$Days = 7,
    [Nullable[datetime]]$Since,
    [Nullable[datetime]]$Until,
    [string]$OutFile
)

. "$PSScriptRoot\common.ps1"

function ConvertTo-UtcTime([datetime]$t) {
    if ($t.Kind -eq [DateTimeKind]::Unspecified) { return [DateTime]::SpecifyKind($t, [DateTimeKind]::Utc) }
    return $t.ToUniversalTime()
}

$untilUtc = if ($Until) { ConvertTo-UtcTime $Until } else { [DateTime]::UtcNow }
$sinceUtc = if ($Since) { ConvertTo-UtcTime $Since } else { $untilUtc.AddDays(-$Days) }
if ($sinceUtc -ge $untilUtc) { throw '-Since must be earlier than -Until.' }
if (-not $OutFile) { $OutFile = Join-Path $script:RepoRoot ('results\bench\bench-{0}.json' -f $untilUtc.ToString('yyyyMMdd')) }

# ------------------------------------------------------------------ scrub rules (see scripts\precommit-scan.ps1)
$scrubRx = @(
    [regex]'(?i)mongodb(\+srv)?://'                                                     # any connection string
    [regex]'(?i)[a-z0-9-]+\.(global\.)?mongocluster\.cosmos\.azure\.com'                # DocumentDB host
    [regex]'(?i)\.(cosmos|azure|windows|cloudapp|azurewebsites|vault|core)\.(com|net)\b' # other Azure host suffixes
    [regex]'\b[a-z0-9-]+(\.[a-z0-9-]+)*\.(com|net|org|io|internal|local|lan|corp|cloud)(?![.\w-])' # lower-case FQDN
    [regex]'\b(\d{1,3}\.){3}\d{1,3}\b'                                                  # IPv4
    [regex]'(?i)\b([0-9a-f]{1,4}:){7}[0-9a-f]{1,4}\b|\b[0-9a-f]{1,4}::[0-9a-f]{1,4}\b'  # IPv6
    [regex]'(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b'       # GUID (subscription / tenant)
    [regex]'(?i)(password|pwd|accountkey|sharedaccesssignature|sig)\s*='                # credential fragments
    [regex]'(?i)/subscriptions/|/resourcegroups/'                                       # ARM resource ids
)
$sensitiveKeyRx = [regex]'(?i)^(host|hosts|hostname|hostnames|server|servers|ip|ips|ipaddress|address|addresses|endpoint|endpoints|fqdn|uri|url|connectionstring|connstr|resourceid|subscriptionid|tenantid|clustername|resourcegroup)$'
$denyFile = Join-Path $script:RepoRoot '.scan-denylist.local'
$deny = @()
if (Test-Path $denyFile) {
    $deny = @(Get-Content -Encoding UTF8 $denyFile | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
}
else { Write-Host '.scan-denylist.local not found: denylist scrub skipped (pattern scrub still runs).' -ForegroundColor DarkYellow }

$script:Drop = New-Object object
$script:Dropped = 0

function Test-Sensitive([string]$Text) {
    if ([string]::IsNullOrEmpty($Text)) { return $false }
    foreach ($rx in $scrubRx) { if ($rx.IsMatch($Text)) { return $true } }
    foreach ($d in $deny) { if ($Text.IndexOf($d, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true } }
    return $false
}

function Protect-Value {
    <# Returns the value with sensitive fields removed, or $script:Drop when the whole value must go. #>
    param($Value, [string]$Key)
    if ($Key -and ($sensitiveKeyRx.IsMatch($Key) -or (Test-Sensitive $Key))) { return $script:Drop }
    if ($null -eq $Value) { return $null }
    if ($Value -is [string]) {
        if (Test-Sensitive $Value) { return $script:Drop }
        return $Value
    }
    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        $o = [ordered]@{}
        foreach ($p in $Value.PSObject.Properties) {
            $r = Protect-Value -Value $p.Value -Key $p.Name
            if ([object]::ReferenceEquals($r, $script:Drop)) { $script:Dropped++; continue }
            $o[$p.Name] = $r
        }
        return [pscustomobject]$o
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $l = New-Object System.Collections.ArrayList
        foreach ($x in $Value) {
            $r = Protect-Value -Value $x
            if ([object]::ReferenceEquals($r, $script:Drop)) { $script:Dropped++; continue }
            [void]$l.Add($r)
        }
        return , $l.ToArray()
    }
    return $Value
}

# ------------------------------------------------------------------ query
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$ws = Invoke-Az @('monitor', 'log-analytics', 'workspace', 'show', '-g', $cfg.REPRO_RESOURCE_GROUP, '-n', 'law-repro', '--query', '{customerId:customerId}')
if (-not $ws -or -not $ws.customerId) { throw "Workspace 'law-repro' not found in the lab resource group." }

function Invoke-LaQuery {
    <# KQL goes through a temp file (@file): multi-line args break through az.cmd. #>
    param([string]$Kql, [string]$From, [string]$To, [switch]$AllowFail)
    $tmp = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($tmp, $Kql, (New-Object Text.UTF8Encoding $false))
        $r = Invoke-Az -AllowFail:$AllowFail @('monitor', 'log-analytics', 'query', '-w', $ws.customerId, '--analytics-query', "@$tmp", '--timespan', "$From/$To")
    }
    finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
    if ($r -and $r.PSObject.Properties['Failed']) { return $r }
    return , @($r | Where-Object { $null -ne $_ })
}

$fromTxt = $sinceUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')
$toTxt = $untilUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')
# Column names avoid the KQL reserved words first / last. 'extra' goes out as a JSON string and is parsed below.
$kql = @"
ReproEvents_CL
| where TimeGenerated between (datetime($fromTxt) .. datetime($toTxt))
| where phase in ("bench.step", "bench.result", "bench.probe", "bench.verdict")
| project tsUtc, phase, runId, vm, extraJson = tostring(extra)
| order by tsUtc asc
"@
$rows = Invoke-LaQuery -Kql $kql -From $fromTxt -To $toTxt

# ------------------------------------------------------------------ server metrics (1-minute grain, max per minute)
# Only aggregates leave the workspace: minuteUtc, metric, value. No resource or computer names.
$mFrom = $sinceUtc.AddMinutes(-5).ToString('yyyy-MM-ddTHH:mm:ssZ')
$mTo = $untilUtc.AddMinutes(5).ToString('yyyy-MM-ddTHH:mm:ssZ')
$metricKql = @{
    docdb = @"
AzureMetrics
| where TimeGenerated between (datetime($mFrom) .. datetime($mTo))
| where ResourceProvider =~ "MICROSOFT.DOCUMENTDB" and Resource startswith "DOCDB-BENCH-"
| where MetricName in ("CpuPercent", "MemoryPercent", "IOPS")
| extend metric = case(MetricName == "CpuPercent", "cpu", MetricName == "MemoryPercent", "mem", "iops")
| summarize v = max(Maximum) by minuteUtc = bin(TimeGenerated, 1m), metric
"@
    # mongo: the primary is unknown here, so the value is the max across mongo-* nodes.
    # IOPS = sum over data-disk instances (OS disk, temp disk and totals excluded); max instance if none is left.
    mongo = @"
Perf
| where TimeGenerated between (datetime($mFrom) .. datetime($mTo))
| where Computer startswith "mongo-"
| where (ObjectName == "Processor" and CounterName == "% Processor Time" and InstanceName in~ ("_Total", "total"))
     or (ObjectName == "Memory" and CounterName == "% Used Memory")
     or (ObjectName in ("Logical Disk", "LogicalDisk") and CounterName == "Disk Transfers/sec")
| extend metric = case(CounterName == "% Processor Time", "cpu", CounterName == "% Used Memory", "mem", "iops")
| extend isData = metric == "iops" and not(InstanceName in~ ("_Total", "total", "/", "/boot", "/boot/efi", "/mnt", "C:", "D:"))
| summarize iv = max(CounterValue) by Computer, minuteUtc = bin(TimeGenerated, 1m), metric, InstanceName, isData
| summarize dataSum = sumif(iv, isData), dataCount = countif(isData), maxAll = max(iv) by Computer, minuteUtc, metric
| extend v = iff(metric == "iops" and dataCount > 0, dataSum, maxAll)
| summarize v = max(v) by minuteUtc, metric
"@
}
$inv = [Globalization.CultureInfo]::InvariantCulture
$utcStyle = [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal
function ConvertFrom-UtcText($s) {
    if ($null -eq $s) { return $null }
    if ($s -is [datetime]) { return ConvertTo-UtcTime $s }
    $d = [datetime]::MinValue
    if ([datetime]::TryParse("$s", $inv, $utcStyle, [ref]$d)) { return $d }
    return $null
}
$serverMetrics = @{}
foreach ($sys in 'docdb', 'mongo') {
    $m = @{}
    $res = Invoke-LaQuery -Kql $metricKql[$sys] -From $mFrom -To $mTo -AllowFail
    if ($res -is [pscustomobject] -and $res.PSObject.Properties['Failed']) {
        Write-Host "Server metrics for '$sys': query failed (table missing or no access); values stay null." -ForegroundColor DarkYellow
    }
    else {
        foreach ($row in $res) {
            $t = ConvertFrom-UtcText $row.minuteUtc
            if ($null -eq $t -or $null -eq $row.v -or "$($row.v)" -eq '') { continue }
            $m["$($row.metric)|$($t.Ticks)"] = [double]$row.v
        }
        Write-Host ("Server metrics for '{0}': {1} minute values." -f $sys, $m.Count) -ForegroundColor Gray
    }
    $serverMetrics[$sys] = $m
}

function Get-WindowMax([hashtable]$M, [string]$Metric, [datetime]$Start, [datetime]$End) {
    # 1-minute grain: widen to whole minutes [floor(start), ceil(end)).
    $t = [datetime]::new($Start.Ticks - ($Start.Ticks % [TimeSpan]::TicksPerMinute), [DateTimeKind]::Utc)
    $best = $null
    while ($t -lt $End) {
        $k = "$Metric|$($t.Ticks)"
        if ($M.ContainsKey($k) -and ($null -eq $best -or $M[$k] -gt $best)) { $best = $M[$k] }
        $t = $t.AddMinutes(1)
    }
    return $best
}

$script:Enriched = 0
function Add-ServerMetrics($Extra) {
    if ($null -eq $Extra -or -not ($Extra -is [System.Management.Automation.PSCustomObject])) { return }
    $sys = "$($Extra.system)"
    if (-not $serverMetrics.ContainsKey($sys) -or $serverMetrics[$sys].Count -eq 0) { return }
    $s = ConvertFrom-UtcText $Extra.startUtc
    $e = ConvertFrom-UtcText $Extra.endUtc
    if ($null -eq $s -or $null -eq $e -or $e -le $s) { return }
    $hit = $false
    foreach ($pair in @(@('serverCpuPct', 'cpu'), @('serverMemPct', 'mem'), @('serverIops', 'iops'))) {
        $prop = $Extra.PSObject.Properties[$pair[0]]
        if ($prop -and $null -ne $prop.Value) { continue }
        $v = Get-WindowMax -M $serverMetrics[$sys] -Metric $pair[1] -Start $s -End $e
        if ($null -ne $v) { $Extra | Add-Member -Force -NotePropertyName $pair[0] -NotePropertyValue ([math]::Round($v, 2)); $hit = $true }
    }
    # Memory in GiB = % x the tier's memory (DocumentDB M50/M60/M80 = 32/64/128 GiB; the MongoDB VM is labelled with the
    # tier of the same memory, e.g. D8as_v6 = 32 GiB -> M50). Unknown tiers leave it null.
    $memProp = $Extra.PSObject.Properties['serverMemPct']
    $tierGiB = @{ M50 = 32; M60 = 64; M80 = 128 }["$($Extra.tier)".ToUpperInvariant()]
    if ($memProp -and $null -ne $memProp.Value -and $tierGiB -and -not $Extra.PSObject.Properties['serverMemGiB']) {
        $Extra | Add-Member -Force -NotePropertyName 'serverMemGiB' -NotePropertyValue ([math]::Round([double]$memProp.Value / 100 * $tierGiB, 2))
    }
    if ($hit) { $script:Enriched++ }
}

# ------------------------------------------------------------------ scrub + write
$out = New-Object System.Collections.ArrayList
$badExtra = 0
foreach ($r in $rows) {
    if ($null -eq $r) { continue }
    $extra = $null
    if ($r.extraJson) {
        try { $extra = $r.extraJson | ConvertFrom-Json } catch { $badExtra++ }
    }
    if ($r.phase -in 'bench.step', 'bench.probe') { Add-ServerMetrics $extra }
    $e = [ordered]@{}
    $ts = $r.tsUtc
    if ($ts -is [datetime]) { $ts = (ConvertTo-UtcTime $ts).ToString('yyyy-MM-ddTHH:mm:ss.fffZ') }
    $e.tsUtc = "$ts"
    $e.phase = "$($r.phase)"
    foreach ($k in 'runId', 'vm') {
        $v = Protect-Value -Value ("$($r.$k)") -Key $k
        if ([object]::ReferenceEquals($v, $script:Drop)) { $script:Dropped++ } else { $e[$k] = $v }
    }
    $x = Protect-Value -Value $extra -Key 'extra'
    if ([object]::ReferenceEquals($x, $script:Drop)) { $script:Dropped++; $x = $null }
    $e.extra = $x
    [void]$out.Add([pscustomobject]$e)
}

New-Item -ItemType Directory -Force (Split-Path -Parent $OutFile) | Out-Null
$json = ConvertTo-Json -InputObject $out.ToArray() -Depth 20 -Compress
if ($out.Count -eq 0) { $json = '[]' }
[IO.File]::WriteAllText($OutFile, $json, (New-Object Text.UTF8Encoding $false))

$byPhase = $out | Group-Object phase | ForEach-Object { '{0}={1}' -f $_.Name, $_.Count }
Write-Host ("Exported {0} events ({1}) for {2} .. {3} UTC -> {4}" -f $out.Count, ($byPhase -join ', '), $fromTxt, $toTxt, $OutFile) -ForegroundColor Green
Write-Host ("Server metrics filled on {0} step/probe events." -f $script:Enriched) -ForegroundColor Gray
Write-Host ("Scrubbed fields: {0}; unparsable extra: {1}. Values are not printed." -f $script:Dropped, $badExtra) -ForegroundColor $(if ($script:Dropped) { 'Yellow' } else { 'Gray' })
