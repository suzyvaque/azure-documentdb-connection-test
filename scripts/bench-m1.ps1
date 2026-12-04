<#
.SYNOPSIS
    M1 (capability benchmark): mongodump one collection from the self-managed MongoDB 8.0 node and mongorestore it into
    the benchmark DocumentDB cluster with current MongoDB Database Tools. Runs ON a load VM (start-vm-job.ps1).
    Records dump / restore time, GB/h, options that fail, and the restore with indexes built at the end.

.DESCRIPTION
    Connection strings come from Key Vault (bench-mongo-conn / bench-docdb-conn) through the VM's managed identity and
    are never printed. The dump goes to the VM's temp disk (D:) and is deleted afterwards; the restored collection is
    dropped unless -Keep. Results: one bench.result event (JSONL under L:\repro-logs, shipped by AMA) + a human log line.

.EXAMPLE
    .\scripts\bench-m1.ps1 -Collection bench_compress -Workers 16
#>
[CmdletBinding()]
param(
    [string]$Database = 'octagon_test',
    [string]$Collection = 'bench_compress',
    [string]$Target = 'bench_m1',
    [int]$Workers = 16,
    [string]$ToolsVersion = '100.10.0',
    [string]$Tier = 'M50',
    [string]$DumpDir = 'L:\m1-dump',
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'
$kv = [Environment]::GetEnvironmentVariable('REPRO_KV_NAME', 'Machine')
if (-not $kv) { throw 'REPRO_KV_NAME is not set on this VM.' }

function Get-KvSecret([string]$Name) {
    $tok = (Invoke-RestMethod -Headers @{ Metadata = 'true' } -Uri 'http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fvault.azure.net').access_token
    (Invoke-RestMethod -Headers @{ Authorization = "Bearer $tok" } -Uri "https://$kv.vault.azure.net/secrets/$($Name)?api-version=7.4").value
}

$vm = $env:COMPUTERNAME.ToLower()
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMdd-HHmm')
$runId = "BENCH-M1-$stamp-" + [guid]::NewGuid().ToString('N').Substring(0, 8)
$logDir = "L:\repro-logs\$runId"
New-Item -ItemType Directory -Force $logDir | Out-Null
$kst = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
# One writer per file with shared access: the Azure Monitor Agent keeps the files open while it ships them.
function Open-Shared([string]$Path) { $w = New-Object IO.StreamWriter((New-Object IO.FileStream($Path, 'Append', 'Write', 'ReadWrite')), (New-Object Text.UTF8Encoding $false)); $w.AutoFlush = $true; $w }
$script:human = Open-Shared "$logDir\BENCH-M1-$vm-$stamp.log"
function Say([string]$Level, [string]$Msg) {
    $line = '{0} KST [BENCH-M1] [{1}] [{2}] {3}' -f [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('HH:mm:ss.fff'), $vm, $Level, $Msg
    $script:human.WriteLine($line)
    Write-Host $line
}

# Tools (used in place: renaming the freshly extracted folder can be denied while Defender scans it)
$tools = "C:\repro-setup\mongodb-database-tools-windows-x86_64-$ToolsVersion"
if (-not (Test-Path "$tools\bin\mongorestore.exe")) {
    $zip = "$env:TEMP\mdbtools.zip"
    Invoke-WebRequest -UseBasicParsing "https://fastdl.mongodb.org/tools/db/mongodb-database-tools-windows-x86_64-$ToolsVersion.zip" -OutFile $zip
    Expand-Archive -Force $zip C:\repro-setup
    Remove-Item $zip
}
$dumpDir = $DumpDir
$drive = $DumpDir.Substring(0, 1)
$free = (Get-PSDrive $drive).Free / 1GB
if ($free -lt 25) { throw ("{0}: has only {1:N0} GB free (need 25)." -f $drive, $free) }
Remove-Item -Recurse -Force $dumpDir -ErrorAction SilentlyContinue

$src = Get-KvSecret 'bench-mongo-conn'
$dst = Get-KvSecret 'bench-docdb-conn'
$m = [ordered]@{ collection = $Collection; workers = $Workers; toolsVersion = $ToolsVersion }

function Run-Tool([string]$Exe, [string[]]$ArgList) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    # The tools log progress to stderr; with EAP=Stop, PS 5.1 would turn that into a terminating error.
    $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $out = & "$tools\bin\$Exe" @ArgList 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = $eap
    # Tool output redacts credentials; keep only the tail, without any URI.
    $tail = ($out | Select-Object -Last 4 | ForEach-Object { $_ -replace 'mongodb(\+srv)?://\S+', '<uri>' }) -join ' | '
    [pscustomobject]@{ Sec = [Math]::Round($sw.Elapsed.TotalSeconds, 1); Code = $code; Tail = $tail }
}

Say INFO "Dumping $Database.$Collection from MongoDB to $DumpDir (tools $ToolsVersion)."
$d = Run-Tool 'mongodump.exe' @("--uri=$src", '--authenticationDatabase=admin', "--db=$Database", "--collection=$Collection", "--out=$dumpDir", '--numParallelCollections=1')
$bytes = (Get-ChildItem -Recurse $dumpDir -File | Measure-Object Length -Sum).Sum
$m.dumpSec = $d.Sec; $m.dumpExit = $d.Code; $m.dumpGb = [Math]::Round($bytes / 1GB, 2)
Say $(if ($d.Code -eq 0) { 'INFO' } else { 'FAIL' }) "mongodump exit $($d.Code) in $($d.Sec) s, $($m.dumpGb) GB. $($d.Tail)"

$verdict = 'supported'
if ($d.Code -eq 0) {
    Say INFO "Restoring into DocumentDB $Database.$Target with $Workers insertion workers (indexes built at the end)."
    $r = Run-Tool 'mongorestore.exe' @("--uri=$dst", '--authenticationDatabase=admin', "--nsFrom=$Database.$Collection", "--nsTo=$Database.$Target", '--drop',
        '--numParallelCollections=1', "--numInsertionWorkersPerCollection=$Workers", "--dir=$dumpDir")
    $m.restoreSec = $r.Sec; $m.restoreExit = $r.Code
    $m.restoreGbPerHour = if ($r.Sec -gt 0) { [Math]::Round($m.dumpGb / ($r.Sec / 3600), 1) } else { $null }
    $m.restoreTail = $r.Tail
    if ($r.Code -ne 0) { $verdict = 'error' }
    Say $(if ($r.Code -eq 0) { 'RESULT' } else { 'FAIL' }) "mongorestore exit $($r.Code) in $($r.Sec) s = $($m.restoreGbPerHour) GB/h. $($r.Tail)"
}
else { $verdict = 'error' }

Remove-Item -Recurse -Force $dumpDir -ErrorAction SilentlyContinue

$ev = [ordered]@{
    tsUtc = [DateTime]::UtcNow.ToString('o'); tsKst = [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('yyyy-MM-dd HH:mm:ss.fff')
    runId = $runId; test = 'BENCH-M1'; vm = $vm; profile = 'docdb'; phase = 'bench.result'; ok = ($verdict -eq 'supported')
    message = 'M1 mongodump (MongoDB 8.0) -> mongorestore (DocumentDB)'
    extra = [ordered]@{ system = 'docdb'; tier = $Tier; ha = 'off'; suite = 'M'; id = 'M1'; runNo = 1; test = 'BENCH-M1'
        name = "M1 mongodump/mongorestore $Collection ($($m.dumpGb) GB, $Workers workers)"; verdict = $verdict; metrics = $m; plan = $null }
}
$j = Open-Shared "$logDir\BENCH-M1-$vm-$stamp.jsonl"; $j.WriteLine(($ev | ConvertTo-Json -Depth 5 -Compress)); $j.Dispose()
Say RESULT "=== BENCH-M1 END verdict=$verdict ==="
if ($verdict -ne 'supported') { exit 1 }
