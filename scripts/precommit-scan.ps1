<#
.SYNOPSIS
    Pre-commit / commit-msg secret scan for this PUBLIC repo.

.DESCRIPTION
    Checks added lines of the staged diff (or a commit message file), staged file
    paths and the current branch name. Fails (exit 1) when any rule matches.
    Prints only the rule name and location - never the matched value.

    Rules
      cred-uri        mongodb / mongodb+srv URI with an inline user:password@
      cluster-host    concrete <name>[.global].<DocumentDB host suffix>
                      (allowed: the 'privatelink' zone name and <placeholders>)
      guid            any GUID not listed in .scan-allowlist
      denylist        any literal from git-ignored .scan-denylist.local
                      (case-insensitive; the most important check)
      gitleaks        gitleaks default rules (staged diff only)

    Enabled by:  git config core.hooksPath .githooks

.PARAMETER MessageFile
    Scan a commit message file instead of the staged diff (used by commit-msg hook).
#>
[CmdletBinding()]
param(
    [string]$MessageFile
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding = [System.Text.Encoding]::UTF8

$root = (git rev-parse --show-toplevel).Trim()
$allowFile = Join-Path $root '.scan-allowlist'
$denyFile = Join-Path $root '.scan-denylist.local'

$guidRx = [regex]'(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b'
$credRx = [regex]'mongodb(\+srv)?://[^<\s:]+:[^<\s@]+@'
# Name must not be preceded by '.', '>', '$', '}' (placeholders / variable interpolation)
$hostRx = [regex]'(?i)(?<![A-Za-z0-9.>$}-])([a-z0-9-]+)\.(global\.)?mongocluster\.cosmos\.azure\.com'

$allowGuids = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
if (Test-Path $allowFile) {
    foreach ($m in $guidRx.Matches((Get-Content -Raw -Encoding UTF8 $allowFile))) { [void]$allowGuids.Add($m.Value) }
}

if (-not (Test-Path $denyFile)) {
    Write-Host "STOP: $([IO.Path]::GetFileName($denyFile)) not found. Copy .scan-denylist.example to .scan-denylist.local and fill in the real customer-side values." -ForegroundColor Red
    exit 1
}
$deny = @(Get-Content -Encoding UTF8 $denyFile |
    ForEach-Object { $_.Trim() } |
    Where-Object { $_ -and -not $_.StartsWith('#') })

$findings = New-Object System.Collections.Generic.List[string]

function Test-Text {
    param([string]$Text, [string]$Location, [string]$Path)

    if ($credRx.IsMatch($Text)) { $findings.Add("$Location rule=cred-uri") }

    foreach ($m in $hostRx.Matches($Text)) {
        if ($m.Groups[1].Value -ine 'privatelink') { $findings.Add("$Location rule=cluster-host") }
    }

    if ($Path -ne '.scan-allowlist') {
        foreach ($m in $guidRx.Matches($Text)) {
            if (-not $allowGuids.Contains($m.Value)) { $findings.Add("$Location rule=guid (not in .scan-allowlist)") }
        }
    }

    for ($i = 0; $i -lt $deny.Count; $i++) {
        if ($Text.IndexOf($deny[$i], [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $findings.Add("$Location rule=denylist (entry #$($i + 1))")
        }
    }
}

if ($MessageFile) {
    $n = 0
    foreach ($line in (Get-Content -Encoding UTF8 $MessageFile)) {
        $n++
        if ($line.StartsWith('#')) { continue }
        Test-Text -Text $line -Location "commit-message:$n" -Path ''
    }
}
else {
    $branch = (git rev-parse --abbrev-ref HEAD 2>$null)
    if ($branch) { Test-Text -Text $branch -Location 'branch-name' -Path '' }

    foreach ($p in (git --no-pager diff --cached --name-only -z) -split "`0") {
        if ($p) { Test-Text -Text $p -Location "path:$p" -Path '' }
    }

    $file = ''; $lineNo = 0
    foreach ($line in (git --no-pager diff --cached -U0 --no-color --no-ext-diff)) {
        if ($line.StartsWith('+++ ')) {
            $file = if ($line -like '+++ b/*') { $line.Substring(6) } else { '' }
            continue
        }
        if ($line -match '^@@ -\d+(?:,\d+)? \+(\d+)') { $lineNo = [int]$Matches[1]; continue }
        if ($line.StartsWith('+')) {
            Test-Text -Text $line.Substring(1) -Location "${file}:$lineNo" -Path $file
            $lineNo++
        }
    }

    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'User') + ';' + $env:Path
    if (Get-Command gitleaks -ErrorAction SilentlyContinue) {
        $report = Join-Path ([IO.Path]::GetTempPath()) ("gitleaks-{0}.json" -f [guid]::NewGuid().ToString('N'))
        $glArgs = @('git', '--pre-commit', '--staged', '--redact', '--no-banner', '--log-level', 'error', '--report-format', 'json', '--report-path', $report)
        $glConfig = Join-Path $root '.gitleaks.toml'
        if (Test-Path $glConfig) { $glArgs += @('--config', $glConfig) }
        try {
            gitleaks @glArgs $root | Out-Null
            if ($LASTEXITCODE -ne 0) {
                $leaks = @()
                if (Test-Path $report) { $leaks = @(Get-Content -Raw $report | ConvertFrom-Json) }
                if ($leaks.Count -eq 0) { $findings.Add('gitleaks: failed (exit code {0})' -f $LASTEXITCODE) }
                foreach ($l in $leaks) { $findings.Add("$($l.File):$($l.StartLine) rule=gitleaks/$($l.RuleID)") }
            }
        }
        finally { Remove-Item $report -ErrorAction SilentlyContinue }
    }
    else {
        Write-Host 'gitleaks not found; install it (winget install Gitleaks.Gitleaks). Pattern/denylist checks still ran.' -ForegroundColor DarkYellow
    }
}

if ($findings.Count -gt 0) {
    Write-Host 'STOP: public-repo scan failed (values hidden):' -ForegroundColor Red
    $findings | Sort-Object -Unique | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}

Write-Host ('Public-repo scan: clean ({0}).' -f $(if ($MessageFile) { 'commit message' } else { 'staged diff' })) -ForegroundColor Green
exit 0
