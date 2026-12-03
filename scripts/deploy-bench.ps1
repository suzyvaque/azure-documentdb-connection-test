<#
.SYNOPSIS
    Deploys the capability benchmark (branch capabilities) INTO the existing lab RG: a new 1-shard DocumentDB
    cluster (docdb-bench-<suffix>) and MongoDB Community 8.0 node(s) mongo-01..0N, via infra/bench.bicep.
    Pre-checks (VM size / zones, regional vCPU quota from az vm list-usage, cluster name) -> what-if ->
    confirmation (type DEPLOY unless -Yes) -> deployment -> lab CA installed on the Windows client VMs ->
    smoke test from vm-load-01.

.DESCRIPTION
    First run: generates in memory a lab CA (RSA 3072, 1 year) + server certificate (SAN mongo-01..03), a replica-set
    keyfile and a MongoDB admin password, stored DPAPI-encrypted in %LOCALAPPDATA%\docdb-repro\bench-secrets.clixml
    (never in the OneDrive-synced repo). They reach Azure only through a temp parameters file in %TEMP% (deleted
    right after) and end up as Key Vault secrets created by ARM. VMs read them with their managed identity.

    Re-runs: every parameter you do NOT pass keeps its CURRENT value (tier, HA, VM size, disk IOPS / MB/s, node
    count), so a re-run changes nothing by accident. Use scripts/bench-ops.ps1 for scaling, resizing, disk
    performance, adding / removing replica-set members.

    The existing lab (2-shard cluster, vm-probe, vm-load-*) is not modified. The only shared object that changes is
    the snet-client NSG: rule AllowBenchMongoInVnet (TCP 27017 inside the VNet).

.EXAMPLE
    ./scripts/deploy-bench.ps1 -WhatIfOnly
    ./scripts/deploy-bench.ps1                                   # M50 HA off + 1 x D8as_v6 in zone 2, 15200 IOPS / 360 MB/s
    ./scripts/deploy-bench.ps1 -DocdbTier M40                    # MongoDB size follows the tier: D4as_v6, 7600 IOPS / 180 MB/s

.NOTES
    MongoDB nodes run on AMD Das_v6 in zone 2 (this subscription blocks zonal Intel Dsv5/v6 in West US 2; Premium
    SSD v2 needs a zonal VM): M40 D4as_v6, M50 D8as_v6, M60 D16as_v6, M80 D32as_v6. Without -MongoVmSize the size
    follows -DocdbTier; without -DiskIops / -DiskMBps a new disk gets the uncached limit of that size. The 3-node
    replica set is same-zone; DocumentDB HA is ZoneRedundantPreferred.
#>
[CmdletBinding()]
param(
    [ValidateSet(1, 3)][int]$MongoNodeCount = 1,
    [ValidatePattern('^(Standard_.+)?$')][string]$MongoVmSize = '',
    [ValidatePattern('^M\d+$')][string]$DocdbTier = 'M50',
    [ValidateSet('Disabled', 'SameZone', 'ZoneRedundantPreferred')][string]$DocdbHa = 'Disabled',
    [ValidateRange(0, 80000)][int]$DiskIops = 0,
    [ValidateRange(0, 1200)][int]$DiskMBps = 0,
    [ValidateSet('1', '2', '3')][string[]]$MongoZones = @('2', '2', '2'),
    [switch]$WhatIfOnly,
    [switch]$Yes
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP
$loc = $cfg.REPRO_LOCATION
$sub = $cfg.REPRO_SUBSCRIPTION_ID

# ---------- 1. existing lab + current benchmark state ----------
$lab = Get-ReproCluster -Cfg $cfg
$state = Get-BenchState -Cfg $cfg
Write-OpsLog -Message ("Lab cluster {0} (tier {1}, {2} shards) stays as is. Key Vault {3}." -f $lab.Name, $lab.Tier, $lab.ShardCount, $state.KeyVaultName)
$zone = Invoke-Az -AllowFail @('network', 'private-dns', 'zone', 'show', '-g', $rg, '-n', 'privatelink.mongocluster.cosmos.azure.com', '--query', 'name')
if ($zone -and $zone.PSObject.Properties['Failed']) { throw 'Private DNS zone privatelink.mongocluster.cosmos.azure.com not found in the RG (created by the lab deployment).' }
$nsg = Invoke-Az -AllowFail @('network', 'nsg', 'show', '-g', $rg, '-n', 'nsg-snet-client', '--query', 'name')
if ($nsg -and $nsg.PSObject.Properties['Failed']) { throw 'NSG nsg-snet-client not found in the RG.' }

$values = Get-BenchDeployValues -Cfg $cfg -State $state
$cur = $values.Clone()
$exists = [bool]$state.Cluster -or $state.MongoVms.Count -gt 0
# Explicit parameters win; on a re-run, the others keep the current values.
$map = @{ DocdbTier = 'docdbTier'; DocdbHa = 'docdbHaMode'; MongoNodeCount = 'mongoNodeCount'; MongoVmSize = 'mongoVmSize'; DiskIops = 'mongoDiskIops'; DiskMBps = 'mongoDiskMBps' }
foreach ($k in $map.Keys) {
    $val = Get-Variable -Name $k -ValueOnly
    if ($PSBoundParameters.ContainsKey($k) -or (-not $exists -and $k -notin 'MongoVmSize', 'DiskIops', 'DiskMBps')) { $values[$map[$k]] = $val }
}
# New MongoDB nodes: the size follows the DocumentDB tier; a new disk gets the uncached limit of that size.
if ($state.MongoVms.Count -eq 0 -and -not $PSBoundParameters.ContainsKey('MongoVmSize')) {
    $mapped = $script:BenchMongoSizeByTier[$values.docdbTier]
    $values.mongoVmSize = $(if ($mapped) { $mapped } else { $script:BenchMongoSizeByTier['M50'] })
}
$cap = $script:BenchVmDiskCap[$values.mongoVmSize]
if ($state.Disks.Count -eq 0 -and $cap) {
    if (-not $PSBoundParameters.ContainsKey('DiskIops')) { $values.mongoDiskIops = $cap.iops }
    if (-not $PSBoundParameters.ContainsKey('DiskMBps')) { $values.mongoDiskMBps = $cap.mbps }
}
if ($values.mongoDiskIops -lt 3000 -or $values.mongoDiskMBps -lt 125) { throw 'Premium SSD v2 needs at least 3000 IOPS and 125 MB/s (-DiskIops / -DiskMBps).' }
# Zones of existing VMs never change; -MongoZones applies to nodes that do not exist yet.
if ($PSBoundParameters.ContainsKey('MongoZones') -or $state.MongoVms.Count -eq 0) {
    $z = @($values.mongoZones)
    for ($i = 0; $i -lt 3; $i++) {
        if ($i -lt $MongoZones.Count -and -not ($state.MongoVms.name -contains ('mongo-0{0}' -f ($i + 1)))) { $z[$i] = $MongoZones[$i] }
    }
    $values.mongoZones = $z
}
$failed = $false

if ($state.MongoVms.Count -gt 0) {
    if ($values.mongoNodeCount -ne $state.MongoVms.Count) {
        Write-OpsLog -Level FAIL -Message ("MongoDB has {0} node(s); -MongoNodeCount {1} would change the replica set. Use bench-ops.ps1 -Action MongoAddMembers / MongoRemoveMembers." -f $state.MongoVms.Count, $values.mongoNodeCount)
        $failed = $true
    }
    if ($values.mongoVmSize -ne $cur.mongoVmSize) {
        Write-OpsLog -Level FAIL -Message ("MongoDB VMs are {0}; use bench-ops.ps1 -Action MongoResize -Size {1} (measured, rolling with HA)." -f $cur.mongoVmSize, $values.mongoVmSize)
        $failed = $true
    }
    $notRunning = @($state.MongoVms | Where-Object { $_.powerState -ne 'VM running' })
    if ($notRunning) {
        Write-OpsLog -Level FAIL -Message ("MongoDB VM(s) not running: {0}. Extensions cannot be re-applied to stopped VMs; run bench-ops.ps1 -Action StartOfDay first." -f ($notRunning.name -join ', '))
        $failed = $true
    }
}
if ($state.Cluster -and ($values.docdbTier -ne $cur.docdbTier -or $values.docdbHaMode -ne $cur.docdbHaMode)) {
    Write-OpsLog -Level WARN -Message ("This deployment changes the benchmark cluster ({0}/{1} -> {2}/{3}). For measured transitions use bench-ops.ps1 -Action DocdbTier / DocdbHa." -f $cur.docdbTier, $cur.docdbHaMode, $values.docdbTier, $values.docdbHaMode)
}

# ---------- 2. pre-checks ----------
Write-OpsLog -Message ("Pre-checks for {0}: DocumentDB {1} x 1 shard (HA {2}), MongoDB {3} x {4}, Premium SSD v2 512 GiB {5} IOPS / {6} MB/s." -f $loc, $values.docdbTier, $values.docdbHaMode, $values.mongoNodeCount, $values.mongoVmSize, $values.mongoDiskIops, $values.mongoDiskMBps)
$sku = (Get-VmSkuInfo -Cfg $cfg -Sizes @($values.mongoVmSize))[$values.mongoVmSize]
if (-not $sku) { Write-OpsLog -Level FAIL -Message "VM size $($values.mongoVmSize) is not offered to this subscription in $loc."; $failed = $true }
elseif ($sku.LocationBlock) { Write-OpsLog -Level FAIL -Message "VM size $($values.mongoVmSize) is restricted for this subscription in $loc."; $failed = $true }
else {
    $wantZones = @($values.mongoZones[0..($values.mongoNodeCount - 1)] | Select-Object -Unique)
    $missing = @($wantZones | Where-Object { $sku.Zones -notcontains $_ })
    if ($missing) { Write-OpsLog -Level FAIL -Message ("VM size {0} is not available in zone(s) {1} of {2} for this subscription (available: {3}). Premium SSD v2 needs zonal VMs: request zonal access for the size (support ticket), or choose another size / -MongoZones." -f $values.mongoVmSize, ($missing -join ','), $loc, $(if ($sku.Zones) { $sku.Zones -join ',' } else { 'none' })); $failed = $true }
    else { Write-OpsLog -Message ("VM size {0} ({1} vCPU, {2}) available in zone(s) {3}. OK" -f $values.mongoVmSize, $sku.VCpus, $sku.Family, ($wantZones -join ',')) }
    Test-BenchDiskCap -Size $values.mongoVmSize -Iops $values.mongoDiskIops -MBps $values.mongoDiskMBps
    $newVms = $values.mongoNodeCount - $state.MongoVms.Count
    if ($newVms -gt 0) {
        if (-not (Test-BenchVcpuQuota -Cfg $cfg -NeedByFamily @{ $sku.Family = $sku.VCpus * $newVms })) { $failed = $true }
    }
    else { Write-OpsLog -Message 'No new MongoDB VMs: no extra vCPU quota needed.' }
}

# Premium SSD v2: 4 performance changes per 24 h per disk (creation counts as one).
$diskChanged = ($state.Disks.Count -gt 0 -and ($values.mongoDiskIops -ne $cur.mongoDiskIops -or $values.mongoDiskMBps -ne $cur.mongoDiskMBps))
if ($diskChanged) {
    foreach ($d in $state.Disks) {
        $n = Get-BenchDiskChangeCount -Disk $d
        if ($n -ge 4) { Write-OpsLog -Level FAIL -Message "Disk $($d.name): $n performance changes in the last 24 h; a 5th is refused."; $failed = $true }
        else { Write-OpsLog -Message "Disk $($d.name): $n change(s) in the last 24 h; this would be #$($n + 1). OK" }
    }
}

if (-not $state.Cluster) {
    $body = Join-Path ([IO.Path]::GetTempPath()) ("bench-name-{0}.json" -f [guid]::NewGuid().ToString('N'))
    try {
        [IO.File]::WriteAllText($body, (@{ name = "docdb-bench-$($state.Suffix)"; type = 'Microsoft.DocumentDB/mongoClusters' } | ConvertTo-Json -Compress))
        $na = Invoke-Az @('rest', '--method', 'post', '--url', "https://management.azure.com/subscriptions/$sub/providers/Microsoft.DocumentDB/locations/$loc/checkMongoClusterNameAvailability?api-version=$script:DocDbApi", '--body', "@$body")
    }
    finally { Remove-Item $body -ErrorAction SilentlyContinue }
    if (-not $na.nameAvailable) { Write-OpsLog -Level FAIL -Message "Cluster name docdb-bench-$($state.Suffix) is not available: $($na.reason)."; $failed = $true }
    else { Write-OpsLog -Message 'Benchmark cluster name available. OK' }
    $nodes = $(if ($values.docdbHaMode -eq 'Disabled') { 1 } else { 2 })
    Write-OpsLog -Level WARN -Message ("DocumentDB vCore quota: {0} x {1} node(s) needed in addition to the lab cluster. If the deployment fails with a quota error, request more DocumentDB vCores in {2}." -f $values.docdbTier, $nodes, $loc)
}

if ($failed) { throw 'Pre-checks failed; nothing was deployed.' }

# ---------- 3. what-if + confirm + deploy ----------
$isNewSecrets = -not (Test-Path $script:BenchSecretsFile)
[void](Get-BenchSecrets)
if ($isNewSecrets -and $exists) { Write-OpsLog -Level WARN -Message 'New benchmark secrets were generated although the benchmark exists: the MongoDB admin password in Key Vault changes but the existing user keeps the old one. Restore bench-secrets.clixml if you have it.' }
$note = "COST WARNING: DocumentDB $($values.docdbTier) (HA $($values.docdbHaMode)) and $($values.mongoNodeCount) x $($values.mongoVmSize) bill per hour; Premium SSD v2 disks bill 24 h a day, also while the VMs are stopped."
$outputs = Invoke-BenchDeployment -Cfg $cfg -Values $values -WhatIfOnly:$WhatIfOnly -Yes:$Yes -CostNote $note
if ($WhatIfOnly -or -not $outputs) { return }

# ---------- 4. post-deploy ----------
$state = Get-BenchState -Cfg $cfg
foreach ($d in $state.Disks) {
    $created = ConvertTo-UtcDate $d.created
    if ($created -and $created -gt [DateTime]::UtcNow.AddHours(-3) -and -not @(Get-BenchDiskLog | Where-Object { $_.disk -eq $d.name -and $_.action -eq 'create' })) {
        Add-BenchDiskLog -Disk $d.name -Iops $d.iops -MBps $d.mbps -Action 'create'
    }
    elseif ($diskChanged) { Add-BenchDiskLog -Disk $d.name -Iops $d.iops -MBps $d.mbps -Action 'update' }
}
Write-OpsLog -Message ("Benchmark: cluster {0} ({1}, HA {2}, {3}); MongoDB {4}." -f $state.Cluster.Name, $state.Cluster.Tier, $state.Cluster.HaMode, $state.Cluster.ClusterStatus, (($state.MongoVms | ForEach-Object { "$($_.name) $($_.size) $($_.powerState)" }) -join '; '))

# Lab CA -> LocalMachine\Root on the Windows client VMs (read from Key Vault on the VM with its managed identity).
$caScript = @'
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$kv = [Environment]::GetEnvironmentVariable('REPRO_KV_NAME', 'Machine')
if (-not $kv) { 'CA-FAIL REPRO_KV_NAME is not set on this VM'; exit 0 }
$pem = $null
for ($i = 0; $i -lt 12 -and -not $pem; $i++) {
    try {
        $tok = (Invoke-RestMethod -Headers @{ Metadata = 'true' } -Uri 'http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fvault.azure.net').access_token
        $pem = (Invoke-RestMethod -Headers @{ Authorization = "Bearer $tok" } -Uri "https://$kv.vault.azure.net/secrets/bench-mongo-tls-ca?api-version=7.4").value
    }
    catch { $err = $_.Exception.Message; Start-Sleep -Seconds 10 }
}
if (-not $pem) { "CA-FAIL Key Vault read: $err"; exit 0 }
$der = [Convert]::FromBase64String((($pem -replace '-----(BEGIN|END) CERTIFICATE-----', '') -replace '\s', ''))
$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (, $der)
$store = New-Object System.Security.Cryptography.X509Certificates.X509Store -ArgumentList 'Root', 'LocalMachine'
$store.Open('ReadWrite')
try {
    $old = @($store.Certificates | Where-Object { $_.Subject -eq $cert.Subject -and $_.Thumbprint -ne $cert.Thumbprint })
    foreach ($o in $old) { $store.Remove($o) }
    if (-not @($store.Certificates | Where-Object { $_.Thumbprint -eq $cert.Thumbprint })) { $store.Add($cert) }
}
finally { $store.Close() }
"CA-OK thumbprint=$($cert.Thumbprint) notAfter=$($cert.NotAfter.ToString('yyyy-MM-dd')) replaced=$($old.Count)"
'@
$win = @(Get-ReproWindowsVms -Cfg $cfg)
$winRunning = @($win | Where-Object { $_.powerState -eq 'VM running' })
foreach ($w in @($win | Where-Object { $_.powerState -ne 'VM running' })) { Write-OpsLog -Level WARN -Message "$($w.name) is $($w.powerState): lab CA not installed; rerun deploy-bench.ps1 after resume.ps1." }
if ($winRunning) {
    $r = Invoke-VmScriptParallel -Cfg $cfg -VmNames $winRunning.name -Script $caScript
    foreach ($k in ($r.Keys | Sort-Object)) {
        $line = ("$($r[$k])" -split "`n" | Where-Object { $_ -match '^CA-' } | Select-Object -First 1)
        if (-not $line) { $line = "$($r[$k])".Trim() }
        Write-OpsLog -Level $(if ($line -like 'CA-OK*') { 'INFO' } else { 'FAIL' }) -Vm $k -Message "Lab CA -> LocalMachine\Root: $line"
    }
}

# Smoke test from vm-load-01: TCP + TLS (validated against the installed CA) to every MongoDB node, DNS of the cluster.
$c = Invoke-Az @('rest', '--method', 'get', '--url', "https://management.azure.com$($state.Cluster.Id)?api-version=$script:DocDbApi")
$docdbHost = if ("$($c.properties.connectionString)" -match '@([^/?,:]+)') { $Matches[1] } else { '' }
$smoke = @'
foreach ($n in @(__NODES__)) {
    $t = Test-NetConnection -ComputerName $n -Port 27017 -WarningAction SilentlyContinue
    $tls = 'skipped'
    if ($t.TcpTestSucceeded) {
        $tcp = New-Object Net.Sockets.TcpClient -ArgumentList $n, 27017
        try {
            $ssl = New-Object Net.Security.SslStream -ArgumentList $tcp.GetStream(), $false
            $ssl.AuthenticateAsClient($n)
            $tls = "OK $($ssl.SslProtocol)"
        }
        catch { $tls = 'FAIL ' + $(if ($_.Exception.InnerException) { $_.Exception.InnerException.Message } else { $_.Exception.Message }) }
        finally { $tcp.Close() }
    }
    "SMOKE $n tcp27017=$($t.TcpTestSucceeded) tls=$tls"
}
if ('__HOST__') {
    $ips = @(Resolve-DnsName -Name '__HOST__' -ErrorAction SilentlyContinue | Where-Object { $_.IP4Address } | ForEach-Object { $_.IP4Address })
    $private = @($ips | Where-Object { $_ -match '^(10\.|172\.(1[6-9]|2\d|3[01])\.|192\.168\.)' }).Count
    "SMOKE docdb-bench dns addresses=$($ips.Count) private=$private"
    nslookup '__HOST__' 2>&1 | Select-Object -Skip 2
}
'@
$smoke = $smoke.Replace('__NODES__', (($state.MongoVms.name | ForEach-Object { "'$_'" }) -join ', ')).Replace('__HOST__', $docdbHost)
if ($winRunning.name -contains 'vm-load-01') {
    $o = "$(Invoke-VmScript -Cfg $cfg -VmName 'vm-load-01' -Script $smoke)"
    foreach ($l in ($o -split "`n" | Where-Object { $_ -match '^SMOKE ' })) {
        $ok = ($l -notmatch 'False|FAIL|private=0')
        Write-OpsLog -Level $(if ($ok) { 'INFO' } else { 'FAIL' }) -Vm 'vm-load-01' -Message $l.Substring(6).Trim()
    }
    Write-Host ($o -split "`n" | Where-Object { $_ -notmatch '^SMOKE ' } | Out-String)
}
else { Write-OpsLog -Level WARN -Message 'vm-load-01 is not running: smoke test skipped.' }

Write-OpsLog -Level RESULT -Message 'Benchmark deployed. Next: bench-ops.ps1 -Action Status; the client VMs read bench-docdb-conn / bench-mongo-conn from Key Vault (REPRO_TARGET=docdb|mongo).'
Send-OpsLogToVms -Cfg $cfg -VmNames $winRunning.name -ScriptName 'deploy-bench'
