<#
.SYNOPSIS
    Capacity test: official Azure Monitor server metrics, 1-minute Average / Maximum (and Count where it applies),
    cut to the UTC window of every stage.

.DESCRIPTION
    DocumentDB (Microsoft.DocumentDB/mongoClusters): CpuPercent, MemoryPercent, CommittedMemoryPercent, IOPS,
    StoragePercent, StorageUsed, MongoRequestDurationMs. MongoRequestDurationMs is fetched three more times, split by
    each of its request dimensions (operation type, StatusCode, ErrorCode; names are read from list-definitions, never
    guessed) so that average / max / count per operation type and request counts per status / error code are kept.
    MongoDB VM (Microsoft.Compute/virtualMachines): Percentage CPU, Available Memory Bytes,
    Data Disk IOPS Consumed Percentage. mongod connections.current / mem.resident come from serverStatus in the bench
    step records (DB command), not from this script.

    Nothing is estimated or substituted: a metric that returns no data stays empty in the summary.
    Every az command line and its raw JSON answer is saved under -OutDir (default %LOCALAPPDATA%, outside OneDrive,
    because resource IDs contain the subscription ID). summary.csv holds one row per stage x metric x dimension value.

.PARAMETER ResourceId   mongoClusters or virtualMachines resource ID.
.PARAMETER Stages       CSV with columns name,startUtc,endUtc (ISO-8601 UTC) - the measured window of every stage.
.PARAMETER Commit       Code commit of the run; written into every output file.
.PARAMETER Tier         M50 / M60 / M80 (DocumentDB) - GiB = MemoryPercent x spec memory (32 / 64 / 128 GiB).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResourceId,
    [Parameter(Mandatory)][string]$Stages,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{7,40}(-dirty)?$')][string]$Commit,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
    [string]$Tier = '',
    [string]$OutDir = (Join-Path $env:LOCALAPPDATA 'docdb-repro\capbench')
)
$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture

$isDocdb = $ResourceId -match '/providers/Microsoft\.DocumentDB/mongoClusters/'
$isVm = $ResourceId -match '/providers/Microsoft\.Compute/virtualMachines/'
if (-not ($isDocdb -or $isVm)) { throw "ResourceId must be a mongoClusters or virtualMachines resource." }
$specGiB = @{ M50 = 32; M60 = 64; M80 = 128 }[$Tier]
if ($isDocdb -and -not $specGiB) { throw "-Tier M50/M60/M80 is required for DocumentDB (GiB = MemoryPercent x spec memory)." }

$stageRows = @(Import-Csv $Stages)
if (-not $stageRows) { throw "No stages in $Stages" }
foreach ($s in $stageRows) {
    $s | Add-Member -Force NoteProperty from ([DateTime]::Parse($s.startUtc, $inv, [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal))
    $s | Add-Member -Force NoteProperty to ([DateTime]::Parse($s.endUtc, $inv, [Globalization.DateTimeStyles]::AdjustToUniversal -bor [Globalization.DateTimeStyles]::AssumeUniversal))
}
# Fetch a whole-minute window that covers every stage, then cut per stage.
$from = ($stageRows | Measure-Object from -Minimum).Minimum
$to = ($stageRows | Measure-Object to -Maximum).Maximum
$from = $from.AddSeconds(-$from.Second).AddMilliseconds(-$from.Millisecond)
$to = $to.AddSeconds(60 - $to.Second).AddMilliseconds(-$to.Millisecond)
$fromS = $from.ToString('yyyy-MM-ddTHH:mm:ssZ'); $toS = $to.ToString('yyyy-MM-ddTHH:mm:ssZ')

$dir = Join-Path $OutDir $Name
New-Item -ItemType Directory -Force $dir | Out-Null
$cmdLog = Join-Path $dir 'commands.txt'
"# codeCommit $Commit  window $fromS .. $toS  (az monitor metrics list, interval PT1M)" | Set-Content -Encoding utf8 $cmdLog

function Get-Metric([string]$metric, [string]$aggs, [string]$filter, [string]$file) {
    $azArgs = @('monitor', 'metrics', 'list', '--resource', $ResourceId, '--metrics', $metric, '--interval', 'PT1M',
        '--aggregation') + $aggs.Split(' ') + @('--start-time', $fromS, '--end-time', $toS, '-o', 'json')
    if ($filter) { $azArgs += @('--filter', $filter) }
    ('az ' + (($azArgs | ForEach-Object { if ($_ -match '\s') { "'$_'" } else { $_ } }) -join ' ')) | Add-Content -Encoding utf8 $cmdLog
    $raw = & az @azArgs 2>$null
    if ($LASTEXITCODE -ne 0) { throw "az monitor metrics list failed for $metric $filter" }
    $raw | Set-Content -Encoding utf8 (Join-Path $dir $file)
    return ($raw | Out-String | ConvertFrom-Json)
}

$rows = New-Object System.Collections.Generic.List[object]
function Add-Summary($resp, [string]$metric, [string]$dimName) {
    foreach ($ts in @($resp.value[0].timeseries)) {
        $dimValue = ''
        if ($dimName) { $dimValue = (@($ts.metadatavalues) | Where-Object { $_.name.value -eq $dimName } | Select-Object -First 1).value }
        $pts = @($ts.data | ForEach-Object { $_ | Add-Member -Force NoteProperty t ([DateTime]::Parse($_.timeStamp, $inv, [Globalization.DateTimeStyles]::AdjustToUniversal)) -PassThru })
        foreach ($s in $stageRows) {
            # A 1-minute point belongs to a stage when its whole minute lies inside the stage window.
            $in = @($pts | Where-Object { $_.t -ge $s.from.AddSeconds(-1) -and $_.t.AddMinutes(1) -le $s.to.AddSeconds(1) })
            $avg = @($in | Where-Object { $null -ne $_.average } | ForEach-Object { [double]$_.average })
            $max = @($in | Where-Object { $null -ne $_.maximum } | ForEach-Object { [double]$_.maximum })
            $cnt = @($in | Where-Object { $null -ne $_.count } | ForEach-Object { [double]$_.count })
            $r = [ordered]@{
                codeCommit = $Commit; stage = $s.name; startUtc = $s.startUtc; endUtc = $s.endUtc; metric = $metric
                dimension = $dimName; dimensionValue = $dimValue; minutes = $in.Count
                average = if ($avg.Count) { [Math]::Round(($avg | Measure-Object -Average).Average, 3) } else { $null }
                maximum = if ($max.Count) { [Math]::Round(($max | Measure-Object -Maximum).Maximum, 3) } else { $null }
                count = if ($cnt.Count) { ($cnt | Measure-Object -Sum).Sum } else { $null }
                gib = $null; source = 'Azure Monitor'
            }
            if ($isDocdb -and $metric -eq 'MemoryPercent') {
                # GiB = MemoryPercent x spec memory (computed, not a separate metric).
                $r.gib = if ($null -ne $r.maximum) { [Math]::Round($r.maximum / 100 * $specGiB, 2) } else { $null }
            }
            $rows.Add([pscustomobject]$r)
        }
    }
}

if ($isDocdb) {
    foreach ($m in 'CpuPercent', 'MemoryPercent', 'CommittedMemoryPercent', 'IOPS', 'StoragePercent', 'StorageUsed') {
        Add-Summary (Get-Metric $m 'Average Maximum' '' "$m.json") $m ''
    }
    $durAggs = 'Average Maximum Count'
    Add-Summary (Get-Metric 'MongoRequestDurationMs' $durAggs '' 'MongoRequestDurationMs.json') 'MongoRequestDurationMs' ''

    $defsRaw = & az monitor metrics list-definitions --resource $ResourceId -o json 2>$null
    if ($LASTEXITCODE -ne 0) { throw "list-definitions failed" }
    $defsRaw | Set-Content -Encoding utf8 (Join-Path $dir 'metric-definitions.json')
    'az monitor metrics list-definitions --resource <ResourceId> -o json' | Add-Content -Encoding utf8 $cmdLog
    $dims = @((($defsRaw | Out-String | ConvertFrom-Json) | Where-Object { $_.name.value -eq 'MongoRequestDurationMs' }).dimensions | ForEach-Object { $_.value })
    "# MongoRequestDurationMs dimensions: $($dims -join ', ')" | Add-Content -Encoding utf8 $cmdLog
    # Operation type, StatusCode, ErrorCode - matched by name, whatever the exact spelling in this API version is.
    $wanted = @($dims | Where-Object { $_ -match '(?i)operation|command|request.?type|status|error' })
    if (-not $wanted) { "# no operation/status/error dimension on MongoRequestDurationMs" | Add-Content -Encoding utf8 $cmdLog }
    foreach ($d in $wanted) {
        Add-Summary (Get-Metric 'MongoRequestDurationMs' $durAggs "$d eq '*'" "MongoRequestDurationMs.by-$d.json") 'MongoRequestDurationMs' $d
    }
}
else {
    foreach ($m in 'Percentage CPU', 'Available Memory Bytes', 'Data Disk IOPS Consumed Percentage') {
        Add-Summary (Get-Metric $m 'Average Maximum' '' (($m -replace ' ', '') + '.json')) $m ''
    }
}

$out = Join-Path $dir 'summary.csv'
$rows | Export-Csv -NoTypeInformation -Encoding utf8 $out
Write-Host "Metrics: $($rows.Count) rows -> $out (raw JSON + commands.txt in $dir)" -ForegroundColor Green
