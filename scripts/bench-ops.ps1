<#
.SYNOPSIS
    Capability-benchmark operations (branch capabilities) with timestamped ops-log lines for every step: the
    timings are measured results (README "Capability benchmark", docs/capability-bench-plan.md S1-S6, A2).

.DESCRIPTION
    -Action
      Status                      cluster tier / HA / state, MongoDB VMs (size, power, zone), rs.status summary,
                                  data disks (IOPS, MB/s, changes in 24 h), vCPU usage vs quota
      DocdbTier -Tier Mxx         PATCH the benchmark cluster tier (applied value verified)
      DocdbHa -Mode <mode>        Disabled | ZoneRedundantPreferred
      MongoResize -Size <size>|-Tier Mxx   (Das_v6 mapping: M40 D4as_v6, M50 D8as_v6, M60 D16as_v6, M80 D32as_v6)
                                  1 node: deallocate / resize / start, wait until mongod answers (downtime by design);
                                  3 nodes: rolling - secondaries one by one (wait SECONDARY + caught up), then
                                  rs.stepDown() on the primary, wait for a new primary, resize the old primary
      MongoDiskPerf -Iops -MBps   az disk update on every MongoDB data disk; refuses the 5th change within 24 h
                                  (creation counts as one; log in .state/bench-disk-changes.<config>.local.json)
      MongoAddMembers             redeploy bench.bicep with 3 nodes (current tier / HA / size / disk passed through),
                                  rs.add mongo-02 / mongo-03 (priority 1), wait until both are SECONDARY (initial sync)
      MongoRemoveMembers          rs.remove both secondaries, delete their VMs / NICs / disks, redeploy the
                                  connection-string secret with one host
      MongoStepDown               rs.stepDown() on the primary; time to a new primary (and priority takeover)
      MongoRestartPrimary         restart the VM of the current primary; time to a new primary / to ready
      EndOfDay                    benchmark cluster HA Disabled + M40; deallocate the MongoDB VMs (disks kept)
      StartOfDay [-Tier] [-Size]  start the MongoDB VMs (resized first while deallocated to -Size, default = the Das_v6
                                  size of -Tier), set the cluster tier (default M50)

    mongosh runs ON the MongoDB nodes through az vm run-command (bench-mongosh, installed by mongo-setup.sh); the
    admin password is read there from Key Vault with the VM identity and never leaves the VNet.
    The ops log is printed, appended to results/raw/bench-ops/ (git-ignored) and copied to the running Windows VMs.

.EXAMPLE
    ./scripts/bench-ops.ps1 -Action Status
    ./scripts/bench-ops.ps1 -Action DocdbTier -Tier M60
    ./scripts/bench-ops.ps1 -Action MongoResize -Tier M60           # = -Size Standard_D16as_v6
    ./scripts/bench-ops.ps1 -Action MongoDiskPerf -Iops 30400 -MBps 720
    ./scripts/bench-ops.ps1 -Action MongoAddMembers
    ./scripts/bench-ops.ps1 -Action EndOfDay
    ./scripts/bench-ops.ps1 -Action StartOfDay -Tier M50            # + MongoDB Standard_D8as_v6
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Status', 'DocdbTier', 'DocdbHa', 'MongoResize', 'MongoDiskPerf', 'MongoAddMembers', 'MongoRemoveMembers', 'MongoStepDown', 'MongoRestartPrimary', 'EndOfDay', 'StartOfDay')]
    [string]$Action,
    [ValidatePattern('^M\d+$')][string]$Tier,
    [ValidateSet('Disabled', 'ZoneRedundantPreferred')][string]$Mode,
    [ValidatePattern('^Standard_')][string]$Size,
    [ValidateRange(3000, 80000)][int]$Iops,
    [ValidateRange(125, 1200)][int]$MBps,
    [ValidateRange(10, 1440)][int]$TimeoutMin = 360,
    [switch]$Yes
)

. "$PSScriptRoot\common.ps1"

$cfg = Import-ReproEnv
Set-ReproContext -Cfg $cfg
$rg = $cfg.REPRO_RESOURCE_GROUP
$t0 = Get-Date

function Log([string]$Message, [string]$Level = 'INFO', [string]$Vm = 'operator') {
    Write-OpsLog -Level $Level -Test 'BENCH-OPS' -Vm $Vm -Message $Message
}
function Kst([DateTime]$Utc) { [TimeZoneInfo]::ConvertTimeFromUtc($Utc, $script:Kst).ToString('HH:mm:ss.fff') }
function Secs([DateTime]$From, [DateTime]$To) { [Math]::Round(($To - $From).TotalSeconds, 1) }

function Get-MongoVms { @(Get-ReproVms -Cfg $cfg | Where-Object { $_ -and $_.role -eq 'mongo' }) }

function Get-MongoTopology {
    <# hello (no auth) on the first running node that answers: me, primary, hosts. #>
    param([string[]]$Candidates)
    foreach ($n in $Candidates) {
        try {
            $h = @(Invoke-BenchMongosh -Cfg $cfg -VmName $n -NoAuth -Js @'
const h = db.hello();
print('BENCHJSON ' + JSON.stringify({ me: h.me, primary: h.primary || null, setName: h.setName || null, hosts: h.hosts || [], writable: h.isWritablePrimary, secondary: !!h.secondary }));
'@)[0]
            $primaryVm = if ($h.primary) { ($h.primary -split ':')[0] } else { $null }
            return [pscustomobject]@{ From = $n; Primary = $primaryVm; Hosts = @($h.hosts); SetName = $h.setName }
        }
        catch { Log "hello on $n failed: $($_.Exception.Message)" 'WARN' $n }
    }
    throw 'No MongoDB node answered hello.'
}

function Wait-MongoReady {
    <# Loops ON the node until mongod answers hello (1 s steps); returns the node's UTC time of the first answer or $null. #>
    param([string]$Name, [int]$MaxSec = 1200)
    $sh = @'
for i in $(seq 1 __N__); do
  r=$(/usr/local/sbin/bench-mongosh --noauth 'JSON.stringify({ok: db.hello().ok, writable: db.hello().isWritablePrimary, secondary: !!db.hello().secondary})' 2>/dev/null | tail -n1 || true)
  case "$r" in
    *'"ok":1'*) echo "BENCHJSON {\"ready\":\"$(date -u +%Y-%m-%dT%H:%M:%S.%3NZ)\",\"hello\":$r}"; exit 0;;
  esac
  sleep 1
done
echo 'BENCHJSON {"ready":null}'
'@
    $sh = $sh.Replace('__N__', "$MaxSec")
    $o = $null
    # run-command fails while the VM agent is still starting after a boot: retry (the timestamp comes from the node).
    for ($try = 1; $try -le 8 -and -not $o; $try++) {
        $out = Invoke-LinuxVmScript -Cfg $cfg -VmName $Name -Script $sh
        $o = @(foreach ($l in ("$out" -split "`n")) { if ($l -match '^BENCHJSON (.*)$') { $Matches[1] | ConvertFrom-Json } }) | Select-Object -First 1
        if (-not $o) { Start-Sleep -Seconds 20 }
    }
    if (-not $o -or -not $o.ready) { Log "$($Name): mongod did not answer within $MaxSec s. Output: $("$out".Trim())" 'FAIL' $Name; return $null }
    return (ConvertTo-UtcDate $o.ready)
}

function Wait-MongoMembers {
    <# Polls rs.status() on -OnVm until every host in -Hosts is SECONDARY and within -MaxLagSec of the primary.
       Each run-command loops up to 8 min on the node; repeats until -TimeoutMin. Returns @{ done; firstSecondary }. #>
    param([string]$OnVm, [string[]]$Hosts, [int]$MaxLagSec = 10, [int]$TimeoutMin = 60, [string]$What = 'members')
    $js = @'
const want = __HOSTS__; const maxLagMs = __LAG__ * 1000; const until = Date.now() + 480000;
const first = {}; let st = null; let ok = false;
while (true) {
  try { st = rs.status(); } catch (e) { st = null; }
  if (st) {
    const p = st.members.find(m => m.stateStr === 'PRIMARY');
    for (const h of want) { const m = st.members.find(x => x.name === h); if (m && m.stateStr === 'SECONDARY' && !first[h]) first[h] = new Date().toISOString(); }
    ok = !!p && want.every(h => { const m = st.members.find(x => x.name === h); return m && m.stateStr === 'SECONDARY' && (p.optimeDate - m.optimeDate) <= maxLagMs; });
  }
  if (ok || Date.now() > until) break;
  sleep(5000);
}
const p = st ? st.members.find(m => m.stateStr === 'PRIMARY') : null;
print('BENCHJSON ' + JSON.stringify({ done: ok, ts: new Date().toISOString(), first: first, members: st ? st.members.map(m => ({ name: m.name, state: m.stateStr, health: m.health, lagSec: p ? Math.round((p.optimeDate - m.optimeDate) / 1000) : null, info: m.infoMessage || '', syncSource: m.syncSourceHost || '' })) : [] }));
'@
    $js = $js.Replace('__HOSTS__', ('[' + (($Hosts | ForEach-Object { "'$_'" }) -join ',') + ']')).Replace('__LAG__', "$MaxLagSec")
    $deadline = (Get-Date).AddMinutes($TimeoutMin)
    $firstSeen = @{}
    while ($true) {
        $r = $null
        try { $r = @(Invoke-BenchMongosh -Cfg $cfg -VmName $OnVm -Js $js)[0] } catch { Log "rs.status on $OnVm failed: $($_.Exception.Message)" 'WARN' $OnVm }
        if ($r) {
            foreach ($p in $r.first.PSObject.Properties) { if (-not $firstSeen.ContainsKey($p.Name)) { $firstSeen[$p.Name] = ConvertTo-UtcDate $p.Value } }
            $summary = ($r.members | ForEach-Object { "$($_.name) $($_.state) lag $($_.lagSec)s$(if ($_.info) { " ($($_.info))" })" }) -join '; '
            Log "$What : $summary" 'INFO' $OnVm
            if ($r.done) { return @{ done = $true; firstSecondary = $firstSeen; doneUtc = (ConvertTo-UtcDate $r.ts) } }
        }
        if ((Get-Date) -gt $deadline) { return @{ done = $false; firstSecondary = $firstSeen; doneUtc = $null } }
    }
}

function Wait-NewPrimary {
    <# Loops ON -OnVm (hello, no auth, 200 ms) until the primary is a host other than -OldPrimary (or equals -Want).
       Returns @{ primary; utc } or $null. #>
    param([string]$OnVm, [string]$OldPrimary, [string]$Want = '', [int]$MaxSec = 300)
    $js = @'
const old = '__OLD__'; const want = '__WANT__'; const until = Date.now() + __MS__; let res = null;
while (Date.now() < until) {
  let h = null; try { h = db.hello(); } catch (e) { h = null; }
  if (h && h.primary && ((want && h.primary === want) || (!want && h.primary !== old))) { res = { primary: h.primary, ts: new Date().toISOString() }; break; }
  sleep(200);
}
print('BENCHJSON ' + JSON.stringify(res || { primary: null }));
'@
    $js = $js.Replace('__OLD__', "$OldPrimary").Replace('__WANT__', "$Want").Replace('__MS__', "$($MaxSec * 1000)")
    $r = @(Invoke-BenchMongosh -Cfg $cfg -VmName $OnVm -NoAuth -Js $js)[0]
    if (-not $r.primary) { return $null }
    return @{ primary = $r.primary; utc = (ConvertTo-UtcDate $r.ts) }
}

function Invoke-StepDown {
    param([string]$Primary)
    $js = @'
const t = new Date().toISOString(); let r;
try { r = rs.stepDown(60, 10); } catch (e) { r = { note: e.message }; }
print('BENCHJSON ' + JSON.stringify({ issued: t, result: r }));
'@
    $r = @(Invoke-BenchMongosh -Cfg $cfg -VmName $Primary -Js $js)[0]
    return (ConvertTo-UtcDate $r.issued)
}

function Test-ResizeQuota {
    param([object[]]$Vms, [string]$NewSize, [switch]$StartingFromDeallocated)
    $info = Get-VmSkuInfo -Cfg $cfg -Sizes (@($NewSize) + @($Vms.size))
    $new = $info[$NewSize]
    if (-not $new -or $new.LocationBlock) { Log "VM size $NewSize is not available in $($cfg.REPRO_LOCATION)." 'FAIL'; return $false }
    # The VMs are zonal (Premium SSD v2): the new size must be offered in their zones (default zone 2 for Das_v6).
    $vmZones = @(Invoke-Az @('vm', 'list', '-g', $rg, '--query', "[?tags.reproRole=='mongo'].zones[0]") | Where-Object { $_ } | Select-Object -Unique)
    $badZones = @($vmZones | Where-Object { $new.Zones -notcontains $_ })
    if ($badZones) { Log ("VM size {0} is not offered to this subscription in zone(s) {1} (offered: {2})." -f $NewSize, ($badZones -join ','), $(if ($new.Zones) { $new.Zones -join ',' } else { 'none' })) 'FAIL'; return $false }
    Log ("VM size {0} ({1} vCPU, {2}) offered in zone(s) {3}. OK" -f $NewSize, $new.VCpus, $new.Family, ($vmZones -join ','))
    $need = @{}
    foreach ($v in $Vms) {
        $old = $info[$v.size]
        if (-not $need.ContainsKey($new.Family)) { $need[$new.Family] = 0 }
        $need[$new.Family] += $new.VCpus
        # A running VM frees its old vCPUs when it is deallocated for the resize.
        if ($v.powerState -eq 'VM running' -and $old -and -not $StartingFromDeallocated) {
            if (-not $need.ContainsKey($old.Family)) { $need[$old.Family] = 0 }
            $need[$old.Family] -= $old.VCpus
        }
    }
    Test-BenchVcpuQuota -Cfg $cfg -NeedByFamily $need
}

function Resize-MongoNode {
    <# deallocate -> resize -> start -> wait until mongod answers. Returns @{ stopUtc; readyUtc }. #>
    param([string]$Name, [string]$NewSize)
    $vm = Get-MongoVms | Where-Object { $_.name -eq $Name }
    $stop = [DateTime]::UtcNow
    Log ("{0}: deallocate requested (resize {1} -> {2}); mongod stops now." -f $Name, $vm.size, $NewSize) 'INFO' $Name
    Invoke-Az @('vm', 'deallocate', '-g', $rg, '-n', $Name) | Out-Null
    Log ("{0}: deallocated (+{1} s)." -f $Name, (Secs $stop ([DateTime]::UtcNow))) 'INFO' $Name
    Invoke-Az @('vm', 'resize', '-g', $rg, '-n', $Name, '--size', $NewSize) | Out-Null
    Log ("{0}: resized to {1} (+{2} s)." -f $Name, $NewSize, (Secs $stop ([DateTime]::UtcNow))) 'INFO' $Name
    Invoke-Az @('vm', 'start', '-g', $rg, '-n', $Name) | Out-Null
    Log ("{0}: VM running (+{1} s)." -f $Name, (Secs $stop ([DateTime]::UtcNow))) 'INFO' $Name
    $ready = Wait-MongoReady -Name $Name
    if (-not $ready) { throw "$Name did not come back." }
    Log ("{0}: mongod answers hello at {1} KST, {2} s after the deallocate request." -f $Name, (Kst $ready), (Secs $stop $ready)) 'INFO' $Name
    return @{ stopUtc = $stop; readyUtc = $ready }
}

function Remove-MongoVm {
    <# Deletes one MongoDB VM (NIC / OS / data disk via deleteOption) and its Key Vault role assignment. #>
    param([string]$Name)
    $vm = Invoke-Az @('vm', 'show', '-g', $rg, '-n', $Name)
    if ("$($vm.tags.benchPart)" -ne 'true') { throw "$Name is not tagged benchPart=true; not deleting it." }
    $kvId = @(Invoke-Az @('keyvault', 'list', '-g', $rg, '--query', '[].id'))[0]
    $ras = @(Invoke-Az @('role', 'assignment', 'list', '--scope', $kvId, '--query', "[?principalId=='$($vm.identity.principalId)'].id") | Where-Object { $_ })
    foreach ($ra in $ras) { Invoke-Az @('role', 'assignment', 'delete', '--ids', $ra) | Out-Null }
    Invoke-Az @('vm', 'delete', '-g', $rg, '-n', $Name, '--yes') | Out-Null
    foreach ($n in @("nic-$Name")) { Invoke-Az -AllowFail @('network', 'nic', 'delete', '-g', $rg, '-n', $n) | Out-Null }
    foreach ($d in @("osdisk-$Name", "datadisk-$Name")) { Invoke-Az -AllowFail @('disk', 'delete', '-g', $rg, '-n', $d, '--yes') | Out-Null }
    Log "$($Name): VM, NIC, OS and data disk deleted; Key Vault role assignment removed ($($ras.Count))." 'INFO' $Name
}

function Show-Status {
    $c = Get-ReproCluster -Cfg $cfg -Bench -AllowMissing
    if ($c) { Log ("DocumentDB {0}: tier {1}, HA {2}, {3} shard(s), {4} GB, provisioning {5}, status {6}." -f $c.Name, $c.Tier, $c.HaMode, $c.ShardCount, $c.StorageGb, $c.ProvisioningState, $c.ClusterStatus) }
    else { Log 'No benchmark DocumentDB cluster (deploy-bench.ps1).' 'WARN' }
    $vms = @(Get-MongoVms)
    $zones = @{}
    foreach ($z in @(Invoke-Az @('vm', 'list', '-g', $rg, '--query', "[?tags.reproRole=='mongo'].{n:name, z:zones[0]}") | Where-Object { $_ })) { $zones[$z.n] = $z.z }
    foreach ($v in $vms) { Log ("{0}: {1}, {2}, zone {3}." -f $v.name, $v.size, $v.powerState, $zones[$v.name]) 'INFO' $v.name }
    $running = @($vms | Where-Object { $_.powerState -eq 'VM running' })
    if ($running) {
        try {
            $r = @(Invoke-BenchMongosh -Cfg $cfg -VmName $running[0].name -Js @'
const st = rs.status(); const p = st.members.find(m => m.stateStr === 'PRIMARY');
print('BENCHJSON ' + JSON.stringify({ set: st.set, version: db.version(), members: st.members.map(m => ({ name: m.name, state: m.stateStr, health: m.health, uptime: m.uptime, priority: (rs.conf().members.find(x => x.host === m.name) || {}).priority, lagSec: p ? Math.round((p.optimeDate - m.optimeDate) / 1000) : null })) }));
'@)[0]
            Log ("Replica set {0} (mongod {1}): {2}." -f $r.set, $r.version, (($r.members | ForEach-Object { "$($_.name) $($_.state) prio $($_.priority) health $($_.health) lag $($_.lagSec)s up $($_.uptime)s" }) -join '; ')) 'INFO' $running[0].name
        }
        catch { Log "rs.status failed: $($_.Exception.Message)" 'WARN' $running[0].name }
    }
    elseif ($vms) { Log 'No MongoDB VM is running (StartOfDay starts them).' 'WARN' }
    $state = Get-BenchState -Cfg $cfg
    foreach ($d in $state.Disks) { Log ("{0}: {1} IOPS, {2} MB/s, {3}, {4} performance change(s) in 24 h (max 4, creation counts)." -f $d.name, $d.iops, $d.mbps, $d.state, (Get-BenchDiskChangeCount -Disk $d)) }
    $usage = Invoke-Az @('vm', 'list-usage', '-l', $cfg.REPRO_LOCATION)
    $fams = @('cores') + @((Get-VmSkuInfo -Cfg $cfg -Sizes @(Get-ReproVms -Cfg $cfg | Where-Object { $_ } | ForEach-Object { $_.size })).Values | Where-Object { $_ } | ForEach-Object { $_.Family } | Select-Object -Unique)
    foreach ($f in $fams) {
        $u = $usage | Where-Object { $_.name.value -eq $f } | Select-Object -First 1
        if ($u) { Log ("vCPU {0}: {1} used of {2} (running VMs only)." -f $f, $u.currentValue, $u.limit) }
    }
}

$exitCode = 0
try {
    switch ($Action) {
        'Status' { Show-Status }

        'DocdbTier' {
            if (-not $Tier) { throw '-Tier is required.' }
            $c = Get-ReproCluster -Cfg $cfg -Bench
            if ($c.Tier -eq $Tier) { Log "DocumentDB already $Tier."; break }
            $ts = Get-Date
            Log ("DocumentDB {0}: tier {1} -> {2} requested (HA {3})." -f $c.Name, $c.Tier, $Tier, $c.HaMode)
            $err = Update-ReproCluster -Cfg $cfg -ClusterId $c.Id -Properties @{ compute = @{ tier = $Tier } } -Bench
            if ($err) { Log "Tier change failed after $(Secs $ts (Get-Date)) s: $($err.Substring(0, [Math]::Min(300, $err.Length)))" 'FAIL'; $exitCode = 1; break }
            Log ("DocumentDB tier {0} -> {1} applied in {2:hh\:mm\:ss} (provisioningState Succeeded, tier verified; 30 s polling)." -f $c.Tier, $Tier, ((Get-Date) - $ts)) 'RESULT'
        }

        'DocdbHa' {
            if (-not $Mode) { throw '-Mode is required.' }
            $c = Get-ReproCluster -Cfg $cfg -Bench
            if ($c.HaMode -eq $Mode) { Log "DocumentDB HA already $Mode."; break }
            $ts = Get-Date
            Log ("DocumentDB {0}: HA {1} -> {2} requested (tier {3})." -f $c.Name, $c.HaMode, $Mode, $c.Tier)
            $err = Update-ReproCluster -Cfg $cfg -ClusterId $c.Id -Properties @{ highAvailability = @{ targetMode = $Mode } } -Bench
            if ($err) { Log "HA change failed after $(Secs $ts (Get-Date)) s: $($err.Substring(0, [Math]::Min(300, $err.Length)))" 'FAIL'; $exitCode = 1; break }
            Log ("DocumentDB HA {0} -> {1} applied in {2:hh\:mm\:ss} (provisioningState Succeeded, HA verified; 30 s polling)." -f $c.HaMode, $Mode, ((Get-Date) - $ts)) 'RESULT'
        }

        'MongoResize' {
            if (-not $Size -and $Tier -and $script:BenchMongoSizeByTier[$Tier]) { $Size = $script:BenchMongoSizeByTier[$Tier] }
            if (-not $Size) { throw '-Size (or -Tier M40|M50|M60|M80 for the Das_v6 mapping) is required.' }
            $vms = @(Get-MongoVms)
            if ($vms.Count -eq 0) { throw 'No MongoDB VMs.' }
            $down = @($vms | Where-Object { $_.powerState -ne 'VM running' })
            if ($down) { throw "Not running: $($down.name -join ', '). Run -Action StartOfDay -Size $Size instead." }
            $todo = @($vms | Where-Object { $_.size -ne $Size })
            if ($todo.Count -eq 0) { Log "All MongoDB VMs are already $Size."; break }
            if (-not (Test-ResizeQuota -Vms $todo -NewSize $Size)) { throw 'vCPU quota / zone check failed; nothing changed.' }
            $d1 = @((Get-BenchState -Cfg $cfg).Disks | Where-Object { $_.name -eq 'datadisk-mongo-01' })
            if ($d1) { Test-BenchDiskCap -Size $Size -Iops $d1[0].iops -MBps $d1[0].mbps }
            if ($vms.Count -eq 1) {
                $r = Resize-MongoNode -Name $vms[0].name -NewSize $Size
                Log ("Single-node resize {0} -> {1}: MongoDB unavailable from {2} to {3} KST = {4} s (downtime by design: no online option without a replica set)." -f $vms[0].size, $Size, (Kst $r.stopUtc), (Kst $r.readyUtc), (Secs $r.stopUtc $r.readyUtc)) 'RESULT'
                break
            }
            $topo = Get-MongoTopology -Candidates $vms.name
            if (-not $topo.Primary) { throw 'No primary; fix the replica set first.' }
            $start = [DateTime]::UtcNow
            Log ("Rolling resize to {0}: primary {1}; secondaries first." -f $Size, $topo.Primary)
            foreach ($s in @($todo | Where-Object { $_.name -ne $topo.Primary })) {
                $r = Resize-MongoNode -Name $s.name -NewSize $Size
                $w = Wait-MongoMembers -OnVm $topo.Primary -Hosts @("$($s.name):27017") -TimeoutMin 60 -What "wait $($s.name) SECONDARY"
                if (-not $w.done) { throw "$($s.name) did not catch up within 60 min." }
                Log ("{0}: SECONDARY and caught up at {1} KST, {2} s after its stop." -f $s.name, (Kst $w.doneUtc), (Secs $r.stopUtc $w.doneUtc)) 'RESULT' $s.name
            }
            if ($todo.name -contains $topo.Primary) {
                $other = @($vms.name | Where-Object { $_ -ne $topo.Primary })[0]
                $issued = Invoke-StepDown -Primary $topo.Primary
                Log ("rs.stepDown(60) on {0} issued at {1} KST." -f $topo.Primary, (Kst $issued)) 'INFO' $topo.Primary
                $np = Wait-NewPrimary -OnVm $other -OldPrimary "$($topo.Primary):27017"
                if (-not $np) { throw 'No new primary within 5 min after stepDown.' }
                Log ("New primary {0} at {1} KST: {2} s after stepDown." -f $np.primary, (Kst $np.utc), (Secs $issued $np.utc)) 'RESULT'
                $newPrimaryVm = ($np.primary -split ':')[0]
                $r = Resize-MongoNode -Name $topo.Primary -NewSize $Size
                $w = Wait-MongoMembers -OnVm $newPrimaryVm -Hosts @("$($topo.Primary):27017") -TimeoutMin 60 -What "wait $($topo.Primary) SECONDARY"
                if (-not $w.done) { throw "$($topo.Primary) did not catch up within 60 min." }
                Log ("{0}: SECONDARY and caught up at {1} KST, {2} s after its stop." -f $topo.Primary, (Kst $w.doneUtc), (Secs $r.stopUtc $w.doneUtc)) 'RESULT' $topo.Primary
                # mongo-01 has priority 2: once caught up it calls an election and takes the primary back.
                if ($topo.Primary -eq 'mongo-01') {
                    $back = Wait-NewPrimary -OnVm 'mongo-01' -OldPrimary '' -Want 'mongo-01:27017' -MaxSec 180
                    if ($back) { Log ("Priority takeover: mongo-01 primary again at {0} KST (a second election the clients see)." -f (Kst $back.utc)) 'RESULT' }
                    else { Log 'No priority takeover by mongo-01 within 180 s.' 'WARN' }
                }
            }
            Log ("Rolling resize to {0} finished in {1} s." -f $Size, (Secs $start ([DateTime]::UtcNow))) 'RESULT'
        }

        'MongoDiskPerf' {
            if (-not $Iops -or -not $MBps) { throw '-Iops and -MBps are required.' }
            $state = Get-BenchState -Cfg $cfg
            if ($state.Disks.Count -eq 0) { throw 'No MongoDB data disks (benchPart=true, PremiumV2_LRS).' }
            $todo = @($state.Disks | Where-Object { [int]$_.iops -ne $Iops -or [int]$_.mbps -ne $MBps })
            if ($todo.Count -eq 0) { Log "All data disks already $Iops IOPS / $MBps MB/s."; break }
            $m1 = Get-MongoVms | Where-Object { $_.name -eq 'mongo-01' } | Select-Object -First 1
            if ($m1) { Test-BenchDiskCap -Size $m1.size -Iops $Iops -MBps $MBps }
            $refuse = $false
            foreach ($d in $todo) {
                $n = Get-BenchDiskChangeCount -Disk $d
                if ($n -ge 4) { Log "$($d.name): $n performance changes in the last 24 h (creation counts); a 5th is refused by Azure. Not changing any disk." 'FAIL'; $refuse = $true }
                else { Log "$($d.name): $($d.iops) IOPS / $($d.mbps) MB/s; $n change(s) in 24 h, this is #$($n + 1)." }
            }
            if ($refuse) { $exitCode = 1; break }
            foreach ($d in $todo) {
                $ts = [DateTime]::UtcNow
                Invoke-Az @('disk', 'update', '-g', $rg, '-n', $d.name, '--disk-iops-read-write', "$Iops", '--disk-mbps-read-write', "$MBps") | Out-Null
                Add-BenchDiskLog -Disk $d.name -Iops $Iops -MBps $MBps -Action 'update'
                $now = Invoke-Az @('disk', 'show', '-g', $rg, '-n', $d.name, '--query', '{iops:diskIOPSReadWrite, mbps:diskMBpsReadWrite}')
                Log ("{0}: {1}/{2} -> {3} IOPS / {4} MB/s applied in {5} s (online)." -f $d.name, $d.iops, $d.mbps, $now.iops, $now.mbps, (Secs $ts ([DateTime]::UtcNow))) 'RESULT'
            }
        }

        'MongoAddMembers' {
            $state = Get-BenchState -Cfg $cfg
            if ($state.MongoVms.Count -ne 1 -or $state.MongoVms[0].name -ne 'mongo-01') { throw "Expected exactly mongo-01, found: $($state.MongoVms.name -join ', ')." }
            if ($state.MongoVms[0].powerState -ne 'VM running') { throw 'mongo-01 is not running (StartOfDay).' }
            $values = Get-BenchDeployValues -Cfg $cfg -State $state
            $values.mongoNodeCount = 3
            $sku = (Get-VmSkuInfo -Cfg $cfg -Sizes @($values.mongoVmSize))[$values.mongoVmSize]
            $missingZones = @($values.mongoZones[1], $values.mongoZones[2] | Where-Object { $sku.Zones -notcontains $_ })
            if ($missingZones) { throw "$($values.mongoVmSize) is not available in zone(s) $($missingZones -join ',') for this subscription." }
            if (-not (Test-BenchVcpuQuota -Cfg $cfg -NeedByFamily @{ $sku.Family = 2 * $sku.VCpus })) { throw 'vCPU quota check failed; nothing changed.' }
            Log ("Adding mongo-02 / mongo-03 ({0}, disks {1} IOPS / {2} MB/s); cluster {3} HA {4} passed through unchanged." -f $values.mongoVmSize, $values.mongoDiskIops, $values.mongoDiskMBps, $values.docdbTier, $values.docdbHaMode)
            $ts = Get-Date
            $outputs = Invoke-BenchDeployment -Cfg $cfg -Values $values -Yes:$Yes -CostNote 'Creates 2 MongoDB VMs + 2 Premium SSD v2 disks (billed 24 h a day).'
            if (-not $outputs) { break }
            Log ("mongo-02 / mongo-03 deployed and mongod running in {0:hh\:mm\:ss}." -f ((Get-Date) - $ts))
            foreach ($d in @((Get-BenchState -Cfg $cfg).Disks | Where-Object { $_.name -in 'datadisk-mongo-02', 'datadisk-mongo-03' })) { Add-BenchDiskLog -Disk $d.name -Iops $d.iops -MBps $d.mbps -Action 'create' }
            $r = @(Invoke-BenchMongosh -Cfg $cfg -VmName 'mongo-01' -Js @'
const out = [];
for (const h of ['mongo-02:27017', 'mongo-03:27017']) {
  if (rs.conf().members.some(m => m.host === h)) { out.push({ host: h, skipped: true }); continue; }
  let res = null;
  for (let i = 0; i < 30; i++) { try { res = rs.add({ host: h, priority: 1 }); break; } catch (e) { res = { error: e.message }; sleep(2000); } }
  out.push({ host: h, ts: new Date().toISOString(), ok: !!(res && res.ok), error: res && res.error ? res.error : '' });
}
print('BENCHJSON ' + JSON.stringify(out));
'@)[0]
            $addUtc = $null
            foreach ($a in @($r)) {
                if ($a.skipped) { Log "$($a.host) already in the replica set." 'WARN' 'mongo-01'; continue }
                if (-not $a.ok) { throw "rs.add $($a.host) failed: $($a.error)" }
                $u = ConvertTo-UtcDate $a.ts
                if (-not $addUtc) { $addUtc = $u }
                Log ("rs.add {0} (priority 1) at {1} KST." -f $a.host, (Kst $u)) 'INFO' 'mongo-01'
            }
            if (-not $addUtc) { $addUtc = [DateTime]::UtcNow }
            $w = Wait-MongoMembers -OnVm 'mongo-01' -Hosts @('mongo-02:27017', 'mongo-03:27017') -TimeoutMin $TimeoutMin -What 'initial sync'
            foreach ($h in ($w.firstSecondary.Keys | Sort-Object)) { Log ("{0}: SECONDARY at {1} KST, initial sync {2:hh\:mm\:ss} after rs.add." -f $h, (Kst $w.firstSecondary[$h]), ($w.firstSecondary[$h] - $addUtc)) 'RESULT' }
            if (-not $w.done) { Log "Initial sync not finished within $TimeoutMin min; rerun -Action Status to follow it." 'FAIL'; $exitCode = 1; break }
            Log ("Replica set has 3 healthy members (both SECONDARY, lag <= 10 s) {0:hh\:mm\:ss} after rs.add: time-to-HA." -f ($w.doneUtc - $addUtc)) 'RESULT'
        }

        'MongoRemoveMembers' {
            $vms = @(Get-MongoVms)
            if (@($vms.name | Where-Object { $_ -in 'mongo-02', 'mongo-03' }).Count -eq 0) { Log 'mongo-02 / mongo-03 do not exist.'; break }
            $m1 = $vms | Where-Object { $_.name -eq 'mongo-01' }
            if (-not $m1 -or $m1.powerState -ne 'VM running') { throw 'mongo-01 must be running.' }
            $topo = Get-MongoTopology -Candidates @('mongo-01')
            if ($topo.Primary -ne 'mongo-01') { throw "Primary is $($topo.Primary), not mongo-01: run -Action MongoStepDown first (mongo-01 has priority 2)." }
            if (-not $Yes) {
                $answer = Read-Host 'Removes mongo-02 / mongo-03 from rs0 and DELETES their VMs and disks. Type REMOVE to continue'
                if ($answer -cne 'REMOVE') { Log 'Not confirmed; nothing changed.' 'WARN'; break }
            }
            $r = @(Invoke-BenchMongosh -Cfg $cfg -VmName 'mongo-01' -Js @'
const out = [];
for (const h of ['mongo-03:27017', 'mongo-02:27017']) {
  if (!rs.conf().members.some(m => m.host === h)) { out.push({ host: h, skipped: true }); continue; }
  let res = null;
  for (let i = 0; i < 30; i++) { try { res = rs.remove(h); break; } catch (e) { res = { error: e.message }; sleep(2000); } }
  out.push({ host: h, ts: new Date().toISOString(), ok: !!(res && res.ok), error: res && res.error ? res.error : '' });
}
print('BENCHJSON ' + JSON.stringify(out));
'@)[0]
            foreach ($a in @($r)) {
                if ($a.skipped) { Log "$($a.host) is not in the replica set." 'INFO' 'mongo-01'; continue }
                if (-not $a.ok) { throw "rs.remove $($a.host) failed: $($a.error)" }
                Log ("rs.remove {0} at {1} KST." -f $a.host, (Kst (ConvertTo-UtcDate $a.ts))) 'RESULT' 'mongo-01'
            }
            foreach ($n in @($vms.name | Where-Object { $_ -in 'mongo-02', 'mongo-03' })) { Remove-MongoVm -Name $n }
            $state = Get-BenchState -Cfg $cfg
            $values = Get-BenchDeployValues -Cfg $cfg -State $state
            $values.mongoNodeCount = 1
            $outputs = Invoke-BenchDeployment -Cfg $cfg -Values $values -Yes
            if ($outputs) { Log 'Replica set is mongo-01 only; bench-mongo-conn redeployed with one host.' 'RESULT' }
        }

        'MongoStepDown' {
            $vms = @(Get-MongoVms | Where-Object { $_.powerState -eq 'VM running' })
            if ($vms.Count -lt 2) { throw 'stepDown needs a running replica set with at least 2 members.' }
            $topo = Get-MongoTopology -Candidates $vms.name
            if (-not $topo.Primary) { throw 'No primary.' }
            $other = @($vms.name | Where-Object { $_ -ne $topo.Primary })[0]
            $issued = Invoke-StepDown -Primary $topo.Primary
            Log ("rs.stepDown(60) on {0} issued at {1} KST." -f $topo.Primary, (Kst $issued)) 'INFO' $topo.Primary
            $np = Wait-NewPrimary -OnVm $other -OldPrimary "$($topo.Primary):27017"
            if (-not $np) { Log 'No new primary within 5 min.' 'FAIL'; $exitCode = 1; break }
            Log ("New primary {0} at {1} KST: {2} s after stepDown." -f $np.primary, (Kst $np.utc), (Secs $issued $np.utc)) 'RESULT'
            if ($topo.Primary -eq 'mongo-01') {
                $back = Wait-NewPrimary -OnVm 'mongo-01' -OldPrimary '' -Want 'mongo-01:27017' -MaxSec 180
                if ($back) { Log ("Priority takeover: mongo-01 primary again at {0} KST, {1} s after stepDown (second election)." -f (Kst $back.utc), (Secs $issued $back.utc)) 'RESULT' }
                else { Log 'mongo-01 did not take the primary back within 180 s.' 'WARN' }
            }
        }

        'MongoRestartPrimary' {
            $vms = @(Get-MongoVms | Where-Object { $_.powerState -eq 'VM running' })
            if ($vms.Count -eq 0) { throw 'No running MongoDB VM.' }
            $topo = Get-MongoTopology -Candidates $vms.name
            $p = if ($topo.Primary) { $topo.Primary } else { $vms[0].name }
            $issued = [DateTime]::UtcNow
            Log ("Restarting VM {0} (current primary) at {1} KST." -f $p, (Kst $issued)) 'INFO' $p
            az vm restart -g $rg -n $p --no-wait --only-show-errors
            if ($LASTEXITCODE -ne 0) { throw "az vm restart $p failed." }
            if ($vms.Count -gt 1) {
                $other = @($vms.name | Where-Object { $_ -ne $p })[0]
                $np = Wait-NewPrimary -OnVm $other -OldPrimary "$($p):27017"
                if ($np) { Log ("New primary {0} at {1} KST: {2} s after the restart request." -f $np.primary, (Kst $np.utc), (Secs $issued $np.utc)) 'RESULT' }
                else { Log 'No new primary within 5 min.' 'FAIL'; $exitCode = 1 }
            }
            Start-Sleep -Seconds 30
            $ready = Wait-MongoReady -Name $p
            if ($ready) { Log ("{0}: mongod answers hello again at {1} KST, {2} s after the restart request." -f $p, (Kst $ready), (Secs $issued $ready)) 'RESULT' $p }
            else { $exitCode = 1 }
            if ($ready -and $vms.Count -gt 1) {
                $w = Wait-MongoMembers -OnVm $other -Hosts @("$($p):27017") -TimeoutMin 30 -What "wait $p SECONDARY"
                if ($p -eq 'mongo-01') {
                    $back = Wait-NewPrimary -OnVm 'mongo-01' -OldPrimary '' -Want 'mongo-01:27017' -MaxSec 180
                    if ($back) { Log ("Priority takeover: mongo-01 primary again at {0} KST, {1} s after the restart request." -f (Kst $back.utc), (Secs $issued $back.utc)) 'RESULT' }
                }
                elseif ($w.done) { Log ("{0} SECONDARY and caught up {1} s after the restart request." -f $p, (Secs $issued $w.doneUtc)) 'RESULT' $p }
            }
        }

        'EndOfDay' {
            $vms = @(Get-MongoVms | Where-Object { $_.powerState -ne 'VM deallocated' })
            if ($vms) {
                az vm deallocate --ids $vms.id --no-wait --only-show-errors
                Log "Deallocating MongoDB VM(s): $($vms.name -join ', ') (Premium SSD v2 disks kept; they bill 24 h a day)."
            }
            $c = Get-ReproCluster -Cfg $cfg -Bench -AllowMissing
            if ($c) {
                if ($c.HaMode -ne 'Disabled') {
                    $ts = Get-Date
                    $err = Update-ReproCluster -Cfg $cfg -ClusterId $c.Id -Properties @{ highAvailability = @{ targetMode = 'Disabled' } } -Bench
                    if ($err) { Log "HA disable failed: $($err.Substring(0, [Math]::Min(300, $err.Length)))" 'FAIL'; $exitCode = 1 }
                    else { Log ("DocumentDB HA {0} -> Disabled in {1:hh\:mm\:ss}." -f $c.HaMode, ((Get-Date) - $ts)) 'RESULT' }
                }
                if ($c.Tier -ne 'M40') {
                    $ts = Get-Date
                    $err = Update-ReproCluster -Cfg $cfg -ClusterId $c.Id -Properties @{ compute = @{ tier = 'M40' } } -Bench
                    if ($err) { Log "Scale to M40 failed: $($err.Substring(0, [Math]::Min(300, $err.Length)))" 'FAIL'; $exitCode = 1 }
                    else { Log ("DocumentDB {0} -> M40 in {1:hh\:mm\:ss}." -f $c.Tier, ((Get-Date) - $ts)) 'RESULT' }
                }
            }
            if ($vms) { Wait-VmPowerState -Cfg $cfg -Names $vms.name -State 'VM deallocated'; Log "MongoDB VM(s) deallocated." }
            Log 'End of day: benchmark cluster M40 HA off, MongoDB VMs deallocated. Lab VMs: scripts/pause.ps1.' 'RESULT'
        }

        'StartOfDay' {
            if (-not $Tier) { $Tier = 'M50' }
            # Without -Size the MongoDB size follows the tier (Das_v6 mapping); resized while still deallocated.
            if (-not $Size) { $m = $script:BenchMongoSizeByTier[$Tier]; if ($m) { $Size = $m; Log "MongoDB size for $Tier : $Size (Das_v6 mapping)." } }
            $vms = @(Get-MongoVms)
            $stopped = @($vms | Where-Object { $_.powerState -ne 'VM running' })
            if ($stopped) {
                $newSize = if ($Size) { $Size } else { $null }
                $check = @($stopped | ForEach-Object { [pscustomobject]@{ size = $(if ($newSize) { $newSize } else { $_.size }); powerState = $_.powerState } })
                $sz = $(if ($newSize) { $newSize } else { $stopped[0].size })
                if (-not (Test-ResizeQuota -Vms $check -NewSize $sz -StartingFromDeallocated)) { throw 'vCPU quota check failed; nothing started.' }
                if ($newSize) {
                    foreach ($v in @($stopped | Where-Object { $_.size -ne $newSize })) {
                        if ($v.powerState -ne 'VM deallocated') { throw "$($v.name) is $($v.powerState); deallocate it or use -Action MongoResize." }
                        Invoke-Az @('vm', 'resize', '-g', $rg, '-n', $v.name, '--size', $newSize) | Out-Null
                        Log "$($v.name): resized $($v.size) -> $newSize while deallocated." 'INFO' $v.name
                    }
                }
                az vm start --ids $stopped.id --no-wait --only-show-errors
                Log "Starting MongoDB VM(s): $($stopped.name -join ', ')."
            }
            elseif ($Size -and @($vms | Where-Object { $_.size -ne $Size })) { Log "MongoDB VMs are running at another size; use -Action MongoResize -Size $Size." 'WARN' }
            $c = Get-ReproCluster -Cfg $cfg -Bench
            if ($c.Tier -ne $Tier) {
                $ts = Get-Date
                $err = Update-ReproCluster -Cfg $cfg -ClusterId $c.Id -Properties @{ compute = @{ tier = $Tier } } -Bench
                if ($err) { Log "Scale to $Tier failed: $($err.Substring(0, [Math]::Min(300, $err.Length)))" 'FAIL'; $exitCode = 1 }
                else { Log ("DocumentDB {0} -> {1} in {2:hh\:mm\:ss}." -f $c.Tier, $Tier, ((Get-Date) - $ts)) 'RESULT' }
            }
            else { Log "DocumentDB already $Tier (HA $($c.HaMode))." }
            if ($stopped) {
                Wait-VmPowerState -Cfg $cfg -Names $stopped.name -State 'VM running'
                foreach ($v in $stopped) {
                    $ready = Wait-MongoReady -Name $v.name
                    if ($ready) { Log "$($v.name): mongod answers at $(Kst $ready) KST." 'INFO' $v.name } else { $exitCode = 1 }
                }
                if ($vms.Count -gt 1) {
                    $topo = Get-MongoTopology -Candidates $vms.name
                    $sec = @($vms.name | Where-Object { $_ -ne $topo.Primary } | ForEach-Object { "$($_):27017" })
                    $w = Wait-MongoMembers -OnVm $(if ($topo.Primary) { $topo.Primary } else { $vms[0].name }) -Hosts $sec -TimeoutMin 30 -What 'replica set after start'
                    if (-not $w.done) { $exitCode = 1 }
                }
            }
            Show-Status
        }
    }
}
catch {
    Log "$Action failed: $($_.Exception.Message)" 'FAIL'
    $exitCode = 1
}
finally {
    Log ("{0} finished in {1:hh\:mm\:ss}." -f $Action, ((Get-Date) - $t0))
    if ($script:OpsLines.Count -gt 0) {
        $dir = Join-Path $script:RepoRoot 'results\raw\bench-ops'
        New-Item -ItemType Directory -Force $dir | Out-Null
        Add-Content -Encoding UTF8 -Path (Join-Path $dir ("bench-ops{0}-{1}.log" -f $script:Cfx, (Get-KstNow).ToString('yyyyMMdd'))) -Value $script:OpsLines
        if ($Action -ne 'Status') {
            $win = @(Get-ReproWindowsVms -Cfg $cfg | Where-Object { $_.powerState -eq 'VM running' })
            if ($win) { Send-OpsLogToVms -Cfg $cfg -VmNames $win.name -ScriptName 'bench-ops' }
        }
    }
}
exit $exitCode
