<#
.SYNOPSIS
    Starts a long-running test on a lab VM as a SYSTEM scheduled task (survives run-command's 90-min limit
    and the operator disconnecting). The VM first checks out -Branch (default 'test') at origin's head.

.DESCRIPTION
    The command is written to C:\repro-jobs\{Name}.ps1 on the VM and run by task "Repro-{Name}" with the
    machine environment (REPRO_KV_NAME etc.) and C:\repro as working directory.
    Progress: Grafana / Log Analytics (ReproHuman_CL) - do not poll vm-probe with run-command during the
    T0 overhead control (a run-command re-enables AMA).

.EXAMPLE
    ./scripts/start-vm-job.ps1 -VmName vm-probe   -Name t1 -Command 'dotnet run -c Release --project src\Repro.Probe -- t1'
    ./scripts/start-vm-job.ps1 -VmName vm-load-01 -Name t2-nodispose -Command '.\scripts\run-t2.ps1 -Dispose false'
    ./scripts/start-vm-job.ps1 -VmName vm-load-01 -Name t2-nodispose -State     # task state + last lines of the job log
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VmName,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
    [string]$Command,
    [ValidatePattern('^[A-Za-z0-9._/-]+$')][string]$Branch = 'test',
    [switch]$State
)

. "$PSScriptRoot\common.ps1"
$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg

if ($State) {
    $s = @"
`$t = Get-ScheduledTask -TaskName 'Repro-$Name' -ErrorAction SilentlyContinue
if (-not `$t) { 'No task Repro-$Name.'; exit 0 }
'task: ' + `$t.State + '  lastResult: ' + (Get-ScheduledTaskInfo -TaskName 'Repro-$Name').LastTaskResult
if (Test-Path 'C:\repro-jobs\$Name.log') { Get-Content 'C:\repro-jobs\$Name.log' -Tail 15 }
"@
    Write-Host (Invoke-VmScript -Cfg $cfg -VmName $VmName -Script $s)
    return
}
if (-not $Command) { throw '-Command is required (or use -State).' }

$body = @"
`$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
foreach (`$k in 'REPRO_KV_NAME', 'REPRO_VM_ROLE', 'REPRO_LOG_ROOT') { Set-Item "env:`$k" ([Environment]::GetEnvironmentVariable(`$k, 'Machine')) }
`$env:DOTNET_CLI_HOME = 'C:\repro-setup\dotnet-home'; `$env:NUGET_PACKAGES = 'C:\repro-setup\nuget'
Set-Location C:\repro
function JobMark(`$m) { `$k=[TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow,[TimeZoneInfo]::FindSystemTimeZoneById('Korea Standard Time')); New-Item -ItemType Directory -Force 'L:\repro-logs\jobs' | Out-Null; `$line = '{0} KST [JOB] [{1}] [RESULT] {2}' -f `$k.ToString('HH:mm:ss.fff'), `$env:COMPUTERNAME.ToLower(), `$m; for (`$i = 0; `$i -lt 10; `$i++) { try { `$w = New-Object IO.StreamWriter((New-Object IO.FileStream(('L:\repro-logs\jobs\job-' + `$env:COMPUTERNAME.ToLower() + '.log'), 'Append', 'Write', 'ReadWrite'))); `$w.WriteLine(`$line); `$w.Dispose(); break } catch { Start-Sleep -Milliseconds 500 } } }
JobMark 'JOB-START $Name'
& { $Command } *>&1 | ForEach-Object { "`$_" } | Out-File -Encoding utf8 -Append 'C:\repro-jobs\$Name.log'
`$rc = `$LASTEXITCODE
"exit=`$rc" | Out-File -Encoding utf8 -Append 'C:\repro-jobs\$Name.log'
JobMark "JOB-DONE $Name exit=`$rc"
"@
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($body))
$s = @"
New-Item -ItemType Directory -Force C:\repro-jobs | Out-Null
Set-Location C:\repro
git fetch -q origin $Branch 2>&1 | Out-Null
git checkout -q -B $Branch origin/$Branch 2>&1 | Select-Object -Last 1
'branch ' + (git rev-parse --abbrev-ref HEAD) + ' @ ' + (git rev-parse --short HEAD)
[IO.File]::WriteAllText('C:\repro-jobs\$Name.ps1', [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('$b64')))
Remove-Item 'C:\repro-jobs\$Name.log' -ErrorAction SilentlyContinue
`$a = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\repro-jobs\$Name.ps1' -WorkingDirectory 'C:\repro'
`$set = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 23) -AllowStartIfOnBatteries
Register-ScheduledTask -TaskName 'Repro-$Name' -Action `$a -Settings `$set -User 'SYSTEM' -RunLevel Highest -Force | Out-Null
Start-ScheduledTask -TaskName 'Repro-$Name'
Start-Sleep 3
'Repro-$($Name): ' + (Get-ScheduledTask -TaskName 'Repro-$Name').State
"@
Write-Host (Invoke-VmScript -Cfg $cfg -VmName $VmName -Script $s)
Write-OpsLog -Message "Started job '$Name' on $VmName."
