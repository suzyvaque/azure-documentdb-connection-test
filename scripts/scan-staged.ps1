<#
.SYNOPSIS
    Pre-commit check for this PUBLIC repo. Scans added lines in `git diff --cached`
    for GUIDs, SRV connection strings, real DocumentDB host names and lab/customer
    private IP prefixes. Exits 1 if anything matches. Also runs gitleaks if installed.
.EXAMPLE
    git add -A; ./scripts/scan-staged.ps1; if ($LASTEXITCODE -eq 0) { git commit ... }
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$patterns = [ordered]@{
    'GUID'             = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}'
    'SRV conn string'  = 'mongodb\+srv://'
    'DocumentDB host'  = 'mongocluster\.cosmos\.azure\.com'
    'Private IP 10.50' = '10\.50\.'
    'Password in URI'  = 'mongodb(\+srv)?://[^<\s:]+:[^<\s@]+@'
}

$diff = git --no-pager diff --cached -U0 --no-color
if ($LASTEXITCODE -ne 0) { throw 'git diff --cached failed.' }

$file = ''
$hits = New-Object System.Collections.Generic.List[string]
foreach ($line in $diff) {
    if ($line -like '+++ b/*') { $file = $line.Substring(6); continue }
    if (-not $line.StartsWith('+') -or $line.StartsWith('+++')) { continue }
    foreach ($name in $patterns.Keys) {
        if ($line -match $patterns[$name]) {
            $hits.Add(("{0}: [{1}] {2}" -f $file, $name, $line.Substring(1).Trim()))
        }
    }
}

$gitleaksFailed = $false
if (Get-Command gitleaks -ErrorAction SilentlyContinue) {
    gitleaks protect --staged --no-banner --redact
    if ($LASTEXITCODE -ne 0) { $gitleaksFailed = $true }
}
else {
    Write-Host 'gitleaks not found; regex scan only.' -ForegroundColor DarkYellow
}

if ($hits.Count -gt 0 -or $gitleaksFailed) {
    Write-Host 'STOP: possible sensitive values in staged changes:' -ForegroundColor Red
    $hits | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}

Write-Host 'Staged diff scan: clean.' -ForegroundColor Green
exit 0
