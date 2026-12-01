<#
.SYNOPSIS
    T2 accumulation runner ON a load VM (run elevated / as SYSTEM, e.g. via scripts/start-vm-job.ps1).
    1. Shrinks the TCP dynamic port range (default 49152 / 2000) to accelerate exhaustion.
    2. Starts collect-netstats.ps1 (low priority, same runId).
    3. Runs Repro.Load t2 (dispose=false: max 180 min, dispose=true: max 120 min; stops 30 min after the first failure).
    4. ALWAYS reverts the port range and stops the sampler (try/finally).

.EXAMPLE
    C:\repro\scripts\run-t2.ps1 -Dispose false
    C:\repro\scripts\run-t2.ps1 -Dispose true -LoadVmCount 2
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('true', 'false')][string]$Dispose,
    [int]$DurationMin = 0,
    [int]$Slots = 176,
    [ValidateSet('customer', 'bp')][string]$ClientProfile = 'customer',
    [int]$PortStart = 49152,
    [int]$PortNum = 2000,
    [switch]$FullPortRange,
    [int]$StopAfterFailureMin = 30,
    [int]$LoadVmCount = 2,
    [string]$DeadlineKst = '23:30',
    [ValidateSet('shared', 'unique')][string]$ClusterKey = 'shared',
    [string]$RepoDir = 'C:\repro'
)

$ErrorActionPreference = 'Stop'
if ($DurationMin -le 0) { $DurationMin = if ($Dispose -eq 'false') { 180 } else { 120 } }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
foreach ($k in 'REPRO_KV_NAME', 'REPRO_VM_ROLE', 'REPRO_LOG_ROOT') { Set-Item "env:$k" ([Environment]::GetEnvironmentVariable($k, 'Machine')) }
$kst = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
$runId = 'T2-{0}-{1}' -f [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('yyyyMMdd-HHmm'), [guid]::NewGuid().ToString('N').Substring(0, 8)
$exe = Join-Path $RepoDir 'src\Repro.Load\bin\Release\net8.0\Repro.Load.exe'

Push-Location $RepoDir
& dotnet build src\Repro.Load -c Release -nologo -v q | Out-Null
Pop-Location
if ($LASTEXITCODE -ne 0) { throw 'Repro.Load build failed.' }

$netstats = $null
try {
    if (-not $FullPortRange) { & (Join-Path $RepoDir 'scripts\set-portrange.ps1') -Start $PortStart -Num $PortNum }
    $netstats = Start-Process powershell -PassThru -WindowStyle Hidden -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $RepoDir 'scripts\collect-netstats.ps1'), '-RunId', $runId, '-IntervalSec', '60')
    & $exe t2 --run-id $runId --slots $Slots --dispose $Dispose --profile $ClientProfile --duration-min $DurationMin `
        --stop-after-failure-min $StopAfterFailureMin --load-vm-count $LoadVmCount --deadline-kst $DeadlineKst --cluster-key $ClusterKey
    $code = $LASTEXITCODE
}
finally {
    if ($netstats -and -not $netstats.HasExited) { Stop-Process -Id $netstats.Id -Force -ErrorAction SilentlyContinue }
    if (-not $FullPortRange) { & (Join-Path $RepoDir 'scripts\revert-portrange.ps1') }
}
exit $code
