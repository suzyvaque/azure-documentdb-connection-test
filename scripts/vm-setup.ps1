<#
.SYNOPSIS
    VM bootstrap (Custom Script Extension, runs as SYSTEM). Idempotent.
    - Data disk (LUN 0) -> L:, L:\repro-logs\ops
    - .NET 8 SDK, Git for Windows
    - Repo checkout to C:\repro on the given branch
    - Machine env vars REPRO_KV_NAME / REPRO_VM_ROLE / REPRO_LOG_ROOT
    - Clock offset recorded in L:\repro-logs\ops\setup-{vm}-{yyyyMMdd-HHmm}.log
    - Summary in C:\repro-setup.json (read by add-load-vm.ps1 checklist)
#>
param(
    [Parameter(Mandatory)][string]$RepoUrl,
    [Parameter(Mandatory)][string]$Branch,
    [Parameter(Mandatory)][ValidateSet('probe', 'load')][string]$Role,
    [Parameter(Mandatory)][string]$KeyVaultName
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$vm = $env:COMPUTERNAME.ToLower()
$kst = [TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')
$work = 'C:\repro-setup'
New-Item -ItemType Directory -Force $work | Out-Null

# 1. Log disk L:
if (-not (Get-Volume -DriveLetter L -ErrorAction SilentlyContinue)) {
    $disk = Get-Disk | Where-Object { $_.PartitionStyle -eq 'RAW' -and $_.Location -match 'LUN 0' } | Select-Object -First 1
    if (-not $disk) { $disk = Get-Disk | Where-Object PartitionStyle -eq 'RAW' | Select-Object -First 1 }
    if (-not $disk) { throw 'No RAW data disk found for L:.' }
    $disk | Initialize-Disk -PartitionStyle GPT -PassThru |
        New-Partition -DriveLetter L -UseMaximumSize |
        Format-Volume -FileSystem NTFS -NewFileSystemLabel 'reprologs' -AllocationUnitSize 65536 -Confirm:$false | Out-Null
}
New-Item -ItemType Directory -Force 'L:\repro-logs\ops' | Out-Null

$opsLog = 'L:\repro-logs\ops\setup-{0}-{1}.log' -f $vm, [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('yyyyMMdd-HHmm')
function Log([string]$Level, [string]$Msg) {
    $t = [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $kst).ToString('HH:mm:ss.fff')
    Add-Content -Encoding UTF8 -Path $opsLog -Value ('{0} KST [SETUP] [{1}] [{2}] {3}' -f $t, $vm, $Level, $Msg)
}
Log INFO "Setup started: role=$Role branch=$Branch."

function Add-MachinePath([string]$Dir) {
    $p = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    if (($p -split ';') -notcontains $Dir) { [Environment]::SetEnvironmentVariable('Path', "$p;$Dir", 'Machine') }
    if (($env:Path -split ';') -notcontains $Dir) { $env:Path = "$env:Path;$Dir" }
}

# 2. .NET 8 SDK
$dotnetDir = 'C:\Program Files\dotnet'
if (-not (Get-ChildItem "$dotnetDir\sdk" -Directory -Filter '8.*' -ErrorAction SilentlyContinue)) {
    Invoke-WebRequest -UseBasicParsing 'https://dot.net/v1/dotnet-install.ps1' -OutFile "$work\dotnet-install.ps1"
    & "$work\dotnet-install.ps1" -Channel 8.0 -InstallDir $dotnetDir -NoPath
}
Add-MachinePath $dotnetDir
foreach ($kv in @{ DOTNET_CLI_TELEMETRY_OPTOUT = '1'; DOTNET_NOLOGO = '1'; REPRO_KV_NAME = $KeyVaultName; REPRO_VM_ROLE = $Role; REPRO_LOG_ROOT = 'L:\repro-logs' }.GetEnumerator()) {
    [Environment]::SetEnvironmentVariable($kv.Key, $kv.Value, 'Machine')
    Set-Item "env:$($kv.Key)" $kv.Value
}
$sdk = (& "$dotnetDir\dotnet.exe" --list-sdks | Select-String '^8\.' | Select-Object -Last 1).ToString().Split(' ')[0]
Log INFO ".NET SDK $sdk ready."

# 3. Git for Windows
$gitExe = 'C:\Program Files\Git\cmd\git.exe'
if (-not (Test-Path $gitExe)) {
    $rel = Invoke-RestMethod -UseBasicParsing 'https://api.github.com/repos/git-for-windows/git/releases/latest' -Headers @{ 'User-Agent' = 'repro-setup' }
    $asset = $rel.assets | Where-Object { $_.name -match '^Git-[\d.]+-64-bit\.exe$' } | Select-Object -First 1
    Invoke-WebRequest -UseBasicParsing $asset.browser_download_url -OutFile "$work\git-setup.exe"
    Start-Process "$work\git-setup.exe" -ArgumentList '/VERYSILENT', '/NORESTART', '/NOCANCEL', '/SP-', '/SUPPRESSMSGBOXES' -Wait
}
Add-MachinePath 'C:\Program Files\Git\cmd'
$gitVer = (& $gitExe --version).Trim()
Log INFO "$gitVer ready."

# 4. Repo checkout
& $gitExe config --system --add safe.directory C:/repro 2>$null
if (Test-Path 'C:\repro\.git') {
    & $gitExe -C C:\repro fetch origin --prune
    & $gitExe -C C:\repro checkout $Branch
    & $gitExe -C C:\repro pull --ff-only origin $Branch
}
else {
    & $gitExe clone --branch $Branch $RepoUrl C:\repro
}
if ($LASTEXITCODE -ne 0) { throw 'Repo checkout failed.' }
$commit = (& $gitExe -C C:\repro rev-parse --short HEAD).Trim()
$curBranch = (& $gitExe -C C:\repro rev-parse --abbrev-ref HEAD).Trim()
Log INFO "Repo at C:\repro on branch $curBranch ($commit)."

# 5. Clock offset (Windows Time / NTP)
$offsetSec = $null
$strip = & w32tm /stripchart /computer:time.windows.com /samples:3 /dataonly 2>&1
$vals = foreach ($l in $strip) { if ($l -match ',\s*([+-]?\d+\.\d+)s') { [double]$Matches[1] } }
if ($vals) { $offsetSec = [math]::Round(($vals | Measure-Object -Average).Average, 4) }
$source = ((& w32tm /query /source) | Out-String).Trim()
Log INFO ("Clock offset vs time.windows.com: {0} s (w32tm source: {1})." -f $(if ($null -ne $offsetSec) { $offsetSec } else { 'n/a' }), $source)

# 6. Port range snapshot
$dyn = (netsh int ipv4 show dynamicport tcp) -join ' '
$portStart = if ($dyn -match 'Start Port\s*:\s*(\d+)') { [int]$Matches[1] } else { $null }
$portNum = if ($dyn -match 'Number of Ports\s*:\s*(\d+)') { [int]$Matches[1] } else { $null }

[ordered]@{
    tsUtc        = [DateTime]::UtcNow.ToString('o')
    role         = $Role
    dotnetSdk    = $sdk
    git          = $gitVer
    branch       = $curBranch
    commit       = $commit
    logDisk      = [bool](Get-Volume -DriveLetter L -ErrorAction SilentlyContinue)
    clockOffsetS = $offsetSec
    timeSource   = $source
    portStart    = $portStart
    portCount    = $portNum
} | ConvertTo-Json | Set-Content -Encoding UTF8 'C:\repro-setup.json'

Log RESULT 'Setup finished.'
exit 0
