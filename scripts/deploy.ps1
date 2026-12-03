<#
.SYNOPSIS
    Deploys the repro lab: tenant check -> provider registration -> quota pre-checks -> what-if ->
    confirmation -> deployment -> connection-string check -> Grafana dashboard import.

.EXAMPLE
    ./scripts/deploy.ps1 -WhatIfOnly      # pre-checks + what-if, never deploys
    ./scripts/deploy.ps1                  # asks you to type DEPLOY before creating anything
    ./scripts/deploy.ps1 -DashboardsOnly  # re-import Grafana dashboards only

.NOTES
    Real values come from the git-ignored env/parameter files of the selected config
    ($env:REPRO_CONFIG, e.g. 'wus2' -> repro.wus2.env + infra/parameters.wus2.local.json).
    Refuses to run while the cluster is paused (.state/pause-state.local.json exists): re-applying
    main.bicep would scale the cluster back up. Use scripts/add-load-vm.ps1 to add VMs.
    The capability benchmark (benchPart=true resources) is deployed separately by scripts/deploy-bench.ps1;
    re-applying main.bicep removes its NSG rule AllowBenchMongoInVnet (rerun deploy-bench.ps1 afterwards).
#>
[CmdletBinding()]
param(
    [switch]$WhatIfOnly,
    [switch]$DashboardsOnly
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP
$loc = $cfg.REPRO_LOCATION
$paramFile = $script:ParamFile
if (-not (Test-Path $paramFile)) { throw "$(Split-Path -Leaf $paramFile) not found. Copy infra/parameters.example.json and fill it in." }
$template = Join-Path $script:RepoRoot 'infra\main.bicep'
$sub = $cfg.REPRO_SUBSCRIPTION_ID

function Import-GrafanaDashboards {
    $az = Invoke-Az @('extension', 'show', '-n', 'amg') -AllowFail
    if ($az -and $az.PSObject.Properties['Failed']) { az extension add -n amg --only-show-errors | Out-Null }

    $grafana = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.Dashboard/grafana', '--query', '[].name'))[0]
    $lawId = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.OperationalInsights/workspaces', '--query', '[].id'))[0]
    $clusterId = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.DocumentDB/mongoClusters', '--query', "[?tags.benchPart!='true'].id"))[0]
    $clusterName = ($clusterId -split '/')[-1]
    $files = @(Get-ChildItem (Join-Path $script:RepoRoot 'monitoring\grafana\dashboards') -Filter *.json -ErrorAction SilentlyContinue)
    if ($files.Count -eq 0) { Write-OpsLog -Level WARN -Message 'No Grafana dashboards in monitoring/grafana/dashboards yet; skipping import.'; return }

    foreach ($f in $files) {
        # Placeholders in committed JSON -> real IDs only in a temp file that is deleted right away.
        $json = (Get-Content -Raw -Encoding UTF8 $f.FullName).
            Replace('<subscriptionId>', $sub).
            Replace('<resourceGroup>', $rg).
            Replace('<workspaceResourceId>', $lawId).
            Replace('<clusterResourceId>', $clusterId).
            Replace('<clusterName>', $clusterName).
            Replace('<location>', $loc)
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ("dash-{0}.json" -f [guid]::NewGuid().ToString('N'))
        try {
            [IO.File]::WriteAllText($tmp, $json, (New-Object Text.UTF8Encoding $false))
            Invoke-Az @('grafana', 'dashboard', 'import', '-g', $rg, '-n', $grafana, '--definition', $tmp, '--overwrite', 'true') | Out-Null
            Write-OpsLog -Message "Imported Grafana dashboard $($f.Name)."
        }
        finally { Remove-Item $tmp -ErrorAction SilentlyContinue }
    }
}

if ($DashboardsOnly) { Import-GrafanaDashboards; return }

if (Test-Path $script:StateFile) {
    throw 'Cluster is paused (.state/pause-state.local.json exists). Run scripts/resume.ps1 first; use scripts/add-load-vm.ps1 to add VMs.'
}

$p = Get-ReproParameters
foreach ($pair in @(@('location', $loc), @('resourceGroupName', $rg))) {
    if ($p[$pair[0]] -and $p[$pair[0]] -ne $pair[1]) { throw "Mismatch: $($pair[0]) is '$($p[$pair[0]])' in $(Split-Path -Leaf $paramFile) but '$($pair[1])' in $(Split-Path -Leaf $script:EnvFile)." }
}
$loadCount = if ($null -ne $p.loadVmCount) { [int]$p.loadVmCount } else { 2 }
$tier = if ($p.docdbTier) { $p.docdbTier } else { 'M80' }
$shards = if ($p.docdbShardCount) { [int]$p.docdbShardCount } else { 2 }
$ha = if ($p.docdbHaMode) { $p.docdbHaMode } else { 'ZoneRedundantPreferred' }

# ---------- 1. resource providers ----------
$providers = 'Microsoft.DocumentDB', 'Microsoft.Compute', 'Microsoft.Network', 'Microsoft.KeyVault', 'Microsoft.Dashboard', 'Microsoft.Insights', 'Microsoft.OperationalInsights', 'Microsoft.Quota'
foreach ($ns in $providers) {
    $state = az provider show -n $ns --query registrationState -o tsv
    if ($state -ne 'Registered') {
        Write-OpsLog -Message "Registering resource provider $ns."
        az provider register -n $ns --wait --only-show-errors | Out-Null
    }
}

# ---------- 2. pre-checks ----------
Write-OpsLog -Message "Pre-checks for $loc : DocumentDB $tier x $shards shards (HA $ha), vm-probe + $loadCount load VMs."
$failed = $false

# VM vCPU quota (D4s_v5 and D16s_v5 are both in the DSv5 family). VMs already in the RG are in currentValue.
$need = 4 + 16 * $loadCount
$have = Invoke-Az -AllowFail @('vm', 'list', '-g', $rg, '--query', "[?tags.reproRole!='mongo'].hardwareProfile.vmSize")
if ($have -and -not ($have | Where-Object { $_.PSObject.Properties['Failed'] })) {
    $need -= (@($have) | ForEach-Object { if ($_ -match '^Standard_D(\d+)') { [int]$Matches[1] } } | Measure-Object -Sum).Sum
    if ($need -lt 0) { $need = 0 }
}
$usage = Invoke-Az @('vm', 'list-usage', '-l', $loc)
foreach ($fam in @(@{ n = 'standardDSv5Family'; need = $need }, @{ n = 'cores'; need = $need })) {
    $u = $usage | Where-Object { $_.name.value -eq $fam.n }
    $free = [int]$u.limit - [int]$u.currentValue
    if ($free -lt $fam.need) { Write-OpsLog -Level FAIL -Message "vCPU quota $($fam.n): need $($fam.need), free $free (limit $($u.limit))."; $failed = $true }
    else { Write-OpsLog -Message "vCPU quota $($fam.n): need $($fam.need), free $free. OK" }
}
$wantSizes = @($p.probeVmSize, $p.loadVmSize | Where-Object { $_ })
if (-not $wantSizes) { $wantSizes = @('Standard_D4s_v5', 'Standard_D16s_v5') }
$skuResp = Invoke-Az @('rest', '--method', 'get', '--url', "https://management.azure.com/subscriptions/$sub/providers/Microsoft.Compute/skus?api-version=2021-07-01&`$filter=location eq '$loc'")
$skus = @($skuResp.value | Where-Object { $_.resourceType -eq 'virtualMachines' })
foreach ($size in ($wantSizes | Select-Object -Unique)) {
    $sku = $skus | Where-Object { $_.name -eq $size } | Select-Object -First 1
    # Zone-only restrictions do not block a non-zonal VM; Location restrictions do.
    $blocking = @($sku.restrictions | Where-Object { $_.type -eq 'Location' })
    if (-not $sku) { Write-OpsLog -Level FAIL -Message "VM size $size is not offered to this subscription in $loc ($($skus.Count) sizes listed)."; $failed = $true }
    elseif ($blocking) { Write-OpsLog -Level FAIL -Message "VM size $size is restricted for this subscription in $loc ($($blocking[0].reasonCode)). Request region/SKU access via a support ticket or choose another region."; $failed = $true }
    else { Write-OpsLog -Message "VM size $size available in $loc. OK" }
}

# DocumentDB: region/API support, cluster name, and vCore quota (best effort - see README)
$existing = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.DocumentDB/mongoClusters', '--query', "[?tags.benchPart!='true'].name") -AllowFail)
$haveCluster = ($existing.Count -gt 0 -and -not $existing[0].PSObject.Properties['Failed'] -and $existing[0])
if (-not $haveCluster) {
    $suffix = if ($p.suffix) { $p.suffix } else { $null }
    if ($suffix) {
        $body = Join-Path ([IO.Path]::GetTempPath()) 'repro-name.json'
        [IO.File]::WriteAllText($body, (@{ name = "docdb-repro-$suffix"; type = 'Microsoft.DocumentDB/mongoClusters' } | ConvertTo-Json -Compress))
        $na = Invoke-Az @('rest', '--method', 'post', '--url', "https://management.azure.com/subscriptions/$sub/providers/Microsoft.DocumentDB/locations/$loc/checkMongoClusterNameAvailability?api-version=$script:DocDbApi", '--body', "@$body")
        Remove-Item $body -ErrorAction SilentlyContinue
        if (-not $na.nameAvailable) { Write-OpsLog -Level FAIL -Message "Cluster name docdb-repro-$suffix is not available: $($na.reason)."; $failed = $true }
        else { Write-OpsLog -Message 'Cluster name available. OK' }
    }
    $q = Invoke-Az -AllowFail @('rest', '--method', 'get', '--url', "https://management.azure.com/subscriptions/$sub/providers/Microsoft.DocumentDB/locations/$loc/providers/Microsoft.Quota/quotas?api-version=2023-02-01")
    if ($q -and -not $q.PSObject.Properties['Failed'] -and $q.value) {
        foreach ($item in $q.value) { Write-OpsLog -Message ("DocumentDB quota {0}: limit {1}" -f $item.name, $item.properties.limit.value) }
    }
    else {
        $nodes = $shards * $(if ($ha -eq 'Disabled') { 1 } else { 2 })
        Write-OpsLog -Level WARN -Message ("DocumentDB vCore quota is not queryable via API in this subscription. Needed: {0} x {1} node(s) (2 shards x HA). If the deployment fails with a quota error, open a quota support request for Azure DocumentDB in {2}." -f $tier, $nodes, $loc)
    }
}
else { Write-OpsLog -Message 'DocumentDB cluster already exists in the RG; what-if will show changes to it.' }

if ($failed) { throw 'Pre-checks failed; nothing was deployed.' }

# ---------- 3. what-if ----------
$tmpParams = New-ReproParamFile
try {
Write-OpsLog -Message 'Running what-if (no changes are made).'
az deployment sub what-if -l $loc -n repro-main -f $template -p "@$tmpParams"
if ($LASTEXITCODE -ne 0) { throw 'what-if failed.' }
if ($WhatIfOnly) { Write-OpsLog -Level RESULT -Message 'What-if only: nothing deployed.'; return }

# ---------- 4. confirm + deploy ----------
Write-Host ''
Write-Host 'COST WARNING: this creates an M80 HA 2-shard cluster and VMs that bill per hour.' -ForegroundColor Yellow
$answer = Read-Host 'Type DEPLOY to continue'
if ($answer -cne 'DEPLOY') { Write-OpsLog -Level WARN -Message 'Not confirmed; nothing deployed.'; return }

$start = Get-Date
Write-OpsLog -Message 'Deployment started.'
$out = Invoke-Az @('deployment', 'sub', 'create', '-l', $loc, '-n', 'repro-main', '-f', $template, '-p', "@$tmpParams")
Write-OpsLog -Level RESULT -Message ("Deployment succeeded in {0:hh\:mm\:ss}." -f ((Get-Date) - $start))
}
finally { Remove-Item $tmpParams -ErrorAction SilentlyContinue }

# ---------- 5. post-deploy checks ----------
$clusterId = @(Invoke-Az @('resource', 'list', '-g', $rg, '--resource-type', 'Microsoft.DocumentDB/mongoClusters', '--query', "[?tags.benchPart!='true'].id"))[0]
$cs = Invoke-Az @('rest', '--method', 'post', '--url', "https://management.azure.com$($clusterId)/listConnectionStrings?api-version=$script:DocDbApi")
foreach ($c in $cs.connectionStrings) {
    $opts = ($c.connectionString -split '\?', 2)[1]
    $hasPlaceholders = ($c.connectionString -like '*<user>*' -and $c.connectionString -like '*<password>*')
    # Only the option part is printed (no host). Compare it with README "Connection string".
    Write-OpsLog -Message ("Portal connection string '{0}': options ?{1}; placeholders <user>/<password> present: {2}" -f $c.name, $opts, $hasPlaceholders)
    if (-not $hasPlaceholders) { Write-OpsLog -Level WARN -Message 'Connection string has no <user>/<password> placeholders: Key Vault secret docdb-conn may be missing credentials. Check docdb.bicep.' }
}

Import-GrafanaDashboards
& "$PSScriptRoot\setup-tag-guard.ps1"
Write-OpsLog -Level RESULT -Message ("Done. Grafana: {0}. Next: connectivity check from vm-probe via Bastion (README step 4)." -f $out.properties.outputs.grafanaEndpoint.value)
