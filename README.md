# azure-documentdb-connection-test

> [!WARNING]
> **COST WARNING.** The test environment deploys an Azure DocumentDB **M80 (32 vCore / 128 GiB) cluster with 2 shards and High Availability** (compute is billed for every shard and its HA replica), plus up to several D16s_v5 VMs, Azure Bastion, NAT Gateway and Azure Managed Grafana (Standard). This costs a lot **per hour** whether or not a test is running. Check the Azure pricing calculator before deploying.
>
> **Between test sessions:** `./scripts/pause.ps1` deallocates all VMs and scales the cluster down (HA off, lowest tier). `./scripts/resume.ps1` brings it back. See [Pause / resume](#pause--resume-cost-saving).
>
> **Cleanup when you are done:**
> 1. Stop any running test (`Ctrl+C` on the VMs) and copy what you need from `L:\repro-logs\` and Log Analytics.
> 2. Run `./scripts/destroy.ps1` (deletes the whole resource group `rg-docdb-repro-krc`).
> 3. Confirm in the portal that the resource group is gone, and purge the soft-deleted Key Vault if you need the name again.

Reproducible lab to reproduce an intermittent `MongoConnectionException` (inner `EndOfStreamException`) / 30 s connect timeout seen by a customer batch workload on Azure DocumentDB (formerly Azure Cosmos DB for MongoDB vCore), and to identify **which connection phase** fails.

> **Update – root cause and capability perspective.** The customer's failures were traced to a query that walked the
> `ReqId` index until the server's 120 s limit cancelled it (408 / code 50); an exact-match query shape fixed it. The lab
> is now also used to characterize DocumentDB itself: see **[docs/documentdb-capabilities.md](docs/documentdb-capabilities.md)**
> (connection capacity, idle behaviour, throughput headroom, query shape vs cost, operations) and the day-1 results in
> [results/2026-12-01-wus2-day1.md](results/2026-12-01-wus2-day1.md).

The earlier (June) metric-export script is kept unchanged in [legacy/2026-06-initial/](legacy/2026-06-initial/).

## Background (generic)

- Server: Azure DocumentDB M80, 2 shards, HA, 512 GB per shard, Korea Central, private connectivity only.
- Client: Windows Azure Batch pool with always-on nodes; C# `MongoDB.Driver` 3.11.1 + Polly retry; **a new `MongoClient` per task**; 2 calculations per task share one connection; connect timeout 30 s, 5 retries.
- Symptom: 2â€“3 days after go-live, `MongoConnectionException` / `EndOfStreamException` in `FindOne`. Queries are fast; connections stall or fail. Recreating the collections makes it go away for a while.
- Server side looked healthy: â‰¤ ~50 client IPs, new connections/s mostly < 30 (peak ~165 on Monday mornings), SaslStart/IsMaster mostly < 20 ms, no CPU/latency anomaly.
- Workload: `calc_input` insert-only, ~44â€“50 KB docs, ~12 GB per weekday, `FindOne` by `ReqId`; `calc_output` update-heavy (~125k updates/min at peak), ~300 B docs. Busy on weekdays, near-idle on weekends.

## Hypotheses

| ID | Hypothesis | Main test |
|----|-----------|-----------|
| H1 | **Connection accumulation**: per-task `MongoClient`s are not cleaned up on always-on nodes; sockets, ephemeral ports and monitor connections pile up until a limit is hit. | T2 |
| H2 | **Idle connection drop**: long-idle pooled connections are silently dropped on the network path (Private Endpoint / LB idle timeout); reuse gives `EndOfStreamException`. | T1, T4 |
| H3 | **Collection degradation**: churn on `calc_output` / growth of `calc_input` slows some queries; the shared-connection design turns that into cascading waits. | T3 |
| H4 | **TCP/TLS-phase stall**: waits happen before server auth (TCP accept / TLS handshake), so they are invisible in server-side metrics. | T0, T4 |

## Test scenarios

Every scenario is an independent CLI command. A *task* = create `MongoClient` â†’ `calc_input.FindOne(ReqId)` â†’ simulate 2 calculations (sleep) â†’ `calc_output` update/insert â†’ optional `Dispose`.

| Test | What | Where |
|------|------|-------|
| T0 Baseline | One connection at a time, every 1 min; times DNS, TCP, TLS, hello, SASL, first query separately. Reference for everything else. | `vm-probe` |
| T1 Idle drop | Connect, 1 query, idle N min (2/4/5/8/10/15/30/60/120, 3 reps), then `FindOne` on the same client. `bp` vs `customer` profile; all clients concurrent with staggered starts (~2.2 h). | `vm-probe` |
| T2 Accumulation | 176 concurrent task slots, `--dispose false` (≤ 3 h) vs `true` (≤ 2 h) with a reduced port range (default); per-minute TCP state / ephemeral port / handle counts; stops 30 min after the first failure. | one `vm-load` |
| T3 Degradation | Max-rate inserts/updates on `*_aged` until a cumulative op target (≤ 6 h/day, resumes next day); every 30 min an identical probe burst against aged and fresh collections. | `vm-load-*` |
| T4 Connection capacity | Hold pools idle 30 min, then 60 s bursts of 50/170/300 new full TLS + SCRAM connections/s (total across VMs) against fresh and aged, 150 s apart; handshake phases timed per connection. | all `vm-load` |
| T5 Query shape vs cost | Explain per shape (exact, key type mismatch, prefix walks, skip/sort, full index walk, collection scan); server time cap; 1/4/16 concurrent collection scans / index walks while an indexed probe runs; walk vs exact throughput. | one `vm-load` |
| T7 Update ceiling (optional) | Update-only churn (64 threads per VM) on both load VMs for 20 min; server CPU/IOPS. | all `vm-load` |

**Success** = the target exception or the 30 s connect timeout is reproduced **and** the failing connection phase is identified.

### Client profiles (`--profile`)

| Setting | `bp` (recommended) | `customer` (best guess) |
|---|---|---|
| ServerSelectionTimeout | 30 s | driver default |
| HeartbeatInterval | 5 s | driver default |
| ConnectTimeout | 10 s | 30 s |
| SocketTimeout | 60 s | driver default |
| MaxConnectionIdleTime | 60 s | driver default |
| RetryReads | true | driver default |
| Retry | â€“ | Polly, 5 retries, exponential backoff |

Common: `MongoDB.Driver` **exactly 3.11.1**, .NET 8, new `MongoClient` per task, `MaxConnectionPoolSize=1`, `MinConnectionPoolSize=0`, `--dispose true|false`.

### Connection string

Use the portal's **global SRV** connection string (scheme `mongodb` + `+srv`), of the form:

```text
<srv-scheme>://<user>:<password>@<cluster>.global.<documentdb-host-suffix>/?tls=true&authMechanism=SCRAM-SHA-256&retrywrites=false&maxIdleTimeMS=120000
```

The real value is stored only in Key Vault (`kv-repro-<suffix>`) or the `MONGO_CONN` environment variable on the VMs â€” never in this repo. If the portal's options differ from the example above, the portal wins; differences are noted here:

- Checked after the first deploy (West US 2 lab, API 2026-09-01): the portal's `GlobalReadWrite` and `Self` strings use exactly the options above. No difference.

## Repository layout

```text
legacy/2026-06-initial/   old README + metrics script (unchanged)
infra/                    Bicep (main.bicep + modules), parameters.example.json
src/                      .NET 8: Repro.Common, Repro.Probe, Repro.Load, Repro.Aging
scripts/                  deploy, destroy, pause, resume, add-load-vm, vm-setup (CSE), set/revert-portrange,
                          collect-netstats, precommit-scan, common helpers
monitoring/               dcr/*.json, kql/*.kql, grafana/dashboards/*.json
docs/                     results-template.md
results/                  raw/ is git-ignored; only scrubbed summaries are committed
```

## How to run (draft)

1. **Prerequisites**: Azure CLI (logged in to the lab tenant), Bicep (`az bicep install`), Windows PowerShell 5.1+ or PowerShell 7, gitleaks (`winget install Gitleaks.Gitleaks`), permission to create resources and role assignments in the target subscription, DocumentDB M80 and DSv5 vCPU quota in Korea Central.
2. **One-time local setup** (all of these files are git-ignored):
   - `git config core.hooksPath .githooks` (enables the public-repo scan hooks)
   - copy `.scan-denylist.example` â†’ `.scan-denylist.local` and add the real customer-side values
   - copy `repro.env.example` â†’ `repro.env` (tenant ID, subscription ID); scripts refuse to run in any other tenant
   - copy `infra/parameters.example.json` â†’ `infra/parameters.local.json` (suffix, your object ID for Grafana Admin, `loadVmCount`, sizes). **No passwords in this file**: the repo folder may be synced to OneDrive. On first use, `deploy.ps1` generates the DocumentDB and VM admin passwords, stores them DPAPI-encrypted in `%LOCALAPPDATA%\docdb-repro\secrets.clixml`, and passes them through a temporary file in `%TEMP%` that is deleted right after. After deploy they are also in Key Vault.
3. **Deploy**: `./scripts/deploy.ps1 -WhatIfOnly` first (pre-checks + what-if; nothing is created). Then `./scripts/deploy.ps1` registers providers, checks vCPU quota / VM SKUs / cluster name, runs what-if, asks you to type `DEPLOY`, deploys, prints the portal connection-string options and imports the Grafana dashboards (placeholder IDs are substituted at import time).
   - DocumentDB vCore quota cannot be queried via API in every subscription; the pre-check prints what is needed and the deployment fails clearly if quota is missing.
4. **Connectivity check** (Bastion â†’ `vm-probe`): `nslookup <cluster>.global.<documentdb-host-suffix>` must return an address from `snet-pe`; then a single T0 probe.
5. **Run tests**: see [Test commands](#test-commands). Logs go to `L:\repro-logs\{runId}\` as `.jsonl` (machine) and `.log` (human); Azure Monitor Agent ships them to Log Analytics.
6. **Results**: fill `docs/results-template.md` with H1â€“H4 verdicts. Replace lab-generated values (VM private IPs, cluster name) with `<lab-ip>` / `<lab-cluster>`.
7. **Destroy**: `./scripts/destroy.ps1` (type the RG name to confirm; `-PurgeKeyVault` to free the vault name).

### Network notes

- `snet-client` NSG denies all inbound **except RDP (3389) from Bastion**: `168.63.129.16` for the Developer SKU, `AzureBastionSubnet` for Basic. Without this rule Bastion cannot reach the VMs.
- Outbound from the VMs (package downloads, GitHub, Key Vault, Azure Monitor) goes through the NAT Gateway when `useNatGateway=true`. Subscriptions that cannot create public IP resources (`AllowBringYourOwnPublicIpAddress` not registered) use `useNatGateway=false`: no NAT, and `snet-client` uses platform default outbound access. In both cases DocumentDB traffic goes through the private endpoint only, as in production.
- `bastionSku`: `Developer` (no public IP; region-limited), `Basic` (needs a public IP) or `None` (operate the VMs with `az vm run-command` only).
- Named lab configs: `$env:REPRO_CONFIG='wus2'` selects `repro.wus2.env`, `infra/parameters.wus2.local.json` and its own pause state. This lets an interim lab (e.g. West US 2, while Korea Central region access is pending) run next to the Korea Central config (`krc`). **Results from a non-production region must state the region in the run header and in the results doc.**
- No auto-shutdown on any VM, and Windows automatic updates are off, so long runs are not interrupted. Use pause/resume instead.

## Pause / resume (cost saving)

| Script | What it does |
|---|---|
| `./scripts/pause.ps1 [-WhatIf] [-Force]` | Refuses if any `L:\repro-logs\RUNNING-{runId}` marker exists on a VM (unless `-Force`). Saves the cluster config and VM list to `.state/pause-state.local.json`. Deallocates **all** VMs tagged `purpose=conn-timeout-repro` in parallel, disables HA, then scales compute to the lowest tier the cluster accepts (tries M10 first, falls back upward). Shard count and storage cannot be reduced and stay as they are. |
| `./scripts/resume.ps1 [-WhatIf]` | Restores the saved tier (expected M80), then HA (defaults: M80 + HA on if no state file). Starts all tagged VMs and runs one T0 probe from `vm-probe` as a health check. |

- Both scripts are idempotent, never touch data or collections, never delete resources, discover VMs by tag (no hard-coded list), and log to the console and to `L:\repro-logs\ops\` on running VMs.
- **The cluster was rescaled/restarted after a resume: do not compare T1/T2/T4 results across a pause.**
- `deploy.ps1` refuses to run while paused (re-applying `main.bicep` would scale the cluster back up).

### Adding load VMs

`./scripts/add-load-vm.ps1 -Count <n> [-WhatIf]` deploys **only** `infra/modules/vm.bicep` (never `main.bicep`). It then checks each new VM and prints a checklist: tag, subnet, no public IP, no auto-shutdown, `L:` disk, .NET 8 SDK, Git, repo on `test`, Key Vault secret read, AMA plus the same DCRs, same TCP dynamic port range as the other load VMs, and clock offset recorded. If the lab is paused, the new VM is left deallocated; run `resume.ps1` before testing. New VMs appear automatically in pause/resume and in Grafana. Every run header records `loadVmCount`.

- Default `loadVmCount` is 2 (Standard_D16s_v5). Scale to 4 only if a T4 burst level cannot reach its target new-connections/s, or if the T3 aging write rate is limited by client CPU (> 70%) rather than by the server. The T4 "Burst result" line logs achieved vs target rate so this is visible.

## Test commands

Run on the VMs from `C:\repro`. Long runs are started from the operator workstation with `./scripts/start-vm-job.ps1 -VmName <vm> -Name <job> -Command '<command>'`: it pulls `test` and runs the command as a SYSTEM scheduled task (`-State` shows the task state and log tail). The connection string comes from Key Vault through the VM's managed identity (`REPRO_KV_NAME`, set by `vm-setup.ps1`), or from `MONGO_CONN`. It is never logged. Every run writes a `RUNNING-{runId}` marker (so `pause.ps1` refuses to pause) and a header with `region`, `loadVmCount`, the clock offset and the deadline.

**Window-aware runs:** every test CLI takes `--deadline-kst HH:mm` (default `23:30`; `none` disables). The run stops cleanly at the next occurrence of that KST time, and warns at start if the planned duration does not fit. The footer then says `stopped at deadline`.

```powershell
# once: create, shard ({ReqId: hashed}) and index the aged/fresh collections, then seed them
dotnet run -c Release --project src\Repro.Aging -- setup
dotnet run -c Release --project src\Repro.Aging -- seed --variant aged  --count 20000
dotnet run -c Release --project src\Repro.Aging -- seed --variant fresh --count 20000

# T0 baseline (vm-probe): one probe per minute; DNS / TCP / TLS / hello / SASL / first query timed separately
dotnet run -c Release --project src\Repro.Probe -- t0 --profile bp
dotnet run -c Release --project src\Repro.Probe -- t0 --once            # health check (used by resume.ps1)

# T0 logging-overhead control (vm-probe, ~50 min): OFF/ON blocks of 75 probes, 150 per arm, every 10 s
./scripts/run-t0-overhead-control.ps1 -LaunchOnVm -DryRunMinutes 5      # first: AMA must be Stopped on 100% of probes
./scripts/run-t0-overhead-control.ps1 -LaunchOnVm

# T1 idle drop (vm-probe, ~2.2 h): N = 2,4,5,8,10,15,30,60,120 min x bp/customer x 3 reps,
# one independent client each, all concurrent, starts staggered by 20 s (longest idle first)
dotnet run -c Release --project src\Repro.Probe -- t1

# T2 accumulation (one vm-load): reduced port range 49152/2000, collect-netstats, stops 30 min after the first
# failure; dispose=false max 3 h, dispose=true max 2 h; the port range is ALWAYS reverted
.\scripts\run-t2.ps1 -Dispose false
.\scripts\run-t2.ps1 -Dispose true

# T3 degradation: churn on vm-load-02 until a cumulative op target (resumes the next day on the same *_aged
# collections; max 6 h per day), checkpoints every 30 min from another VM
dotnet run -c Release --project src\Repro.Aging -- churn --variant aged --target-ops 20000000 --duration-min 360
dotnet run -c Release --project src\Repro.Load  -- t3 --checkpoint-min 30 --burst 50 --target-ops 20000000 --max-hours 6 --load-vm-count 2

# T4 connection capacity (every vm-load, same --start-at): idle 30 min, then 60 s bursts of
# 50 / 170 / 300 new conn/s (TOTAL, split by --load-vm-count) against fresh and aged, 150 s apart
dotnet run -c Release --project src\Repro.Load -- t4 --load-vm-count 2 --start-at <UTC ISO time>

# T5 query shape vs cost (one vm-load, ~1.5 h): 1 explain, 2 server time cap, 3 1/4/16 concurrent heavy
# queries with an indexed probe, 4 walk vs exact throughput. --steps 3,4 --cap-sec 120 reruns part of it.
dotnet run -c Release --project src\Repro.Load -- t5 --variants fresh,aged --scan-concurrency 1,4,16

# T7 update-only ceiling (optional, every vm-load at the same time, 20 min)
dotnet run -c Release --project src\Repro.Aging -- churn --variant aged --insert-threads 0 --update-threads 64 --duration-min 20
```

`REPRODUCED` is only used for the target symptom: `MongoConnectionException` / `EndOfStreamException` / socket or IO errors, or the 30 s connect timeout. Other failures (DNS NXDOMAIN, auth, config) make a run `INCONCLUSIVE`. Unit checks: `dotnet test src\Repro.Tests`.

### Shortened test plan (one daytime window)

The lab subscription deallocates VMs at night (see [Governance](#governance-nightly-vm-deallocation)), so every test fits a daytime window. **Idle periods of 12 h+ and multi-day accumulation were replaced by accelerated equivalents:** T1 tops out at 120 min idle (3 reps per N), T2 uses a reduced ephemeral port range for 3 h / 2 h instead of days, T3 ages to a cumulative operation count across days (max 6 h per day), and T4 idles 30 min and 2 h instead of a weekend.

| Slot | VM | Test | Duration |
|---|---|---|---|
| Morning | vm-probe | T0 overhead control (dry run 5 min, then 50 min) + T1 sweep | ~3.5 h |
| Afternoon | vm-load-01 / vm-load-02 | T2 dispose=false (≤ 3 h) then dispose=true (≤ 2 h), while T3 churn runs on vm-load-02 | ≤ 5 h |
| Evening | vm-load-01 + 02 (+ T0 on vm-probe) | T4 30 min + 2 h idles with bursts | ≤ 3 h |

## Capability benchmark (branch capabilities)

Head-to-head of a new 1-shard DocumentDB cluster vs self-managed MongoDB Community 8.0 on the same hardware, deployed **into the existing lab RG** ([plan](docs/capability-bench-plan.md)). Every benchmark resource is tagged `benchPart=true`; the lab cluster and VMs are not changed (`Get-ReproCluster`, `pause.ps1`, `resume.ps1` keep targeting the lab cluster). Run with `$env:REPRO_CONFIG='wus2'`.

```powershell
./scripts/deploy-bench.ps1 -WhatIfOnly                 # quota / SKU / zone checks + what-if
./scripts/deploy-bench.ps1                             # M50 HA off + mongo-01 (D8as_v6, zone 2, Premium SSD v2 15200 IOPS / 360 MB/s)
./scripts/bench-ops.ps1 -Action Status
./scripts/bench-ops.ps1 -Action DocdbTier -Tier M60    # also DocdbHa -Mode ZoneRedundantPreferred|Disabled
./scripts/bench-ops.ps1 -Action MongoDiskPerf -Iops 30400 -MBps 720   # max 4 changes / 24 h per disk (creation counts)
./scripts/bench-ops.ps1 -Action MongoResize -Tier M60       # D16as_v6; 1 node: stop/resize/start; 3 nodes: rolling
./scripts/bench-ops.ps1 -Action MongoAddMembers        # mongo-02/03 + initial sync (time-to-HA); MongoRemoveMembers undoes it
./scripts/bench-ops.ps1 -Action MongoStepDown          # also MongoRestartPrimary
./scripts/bench-ops.ps1 -Action EndOfDay               # cluster M40 HA off, MongoDB VMs deallocated (disks kept)
./scripts/bench-ops.ps1 -Action StartOfDay -Tier M50       # + MongoDB D8as_v6
./scripts/destroy-bench.ps1                            # deletes only benchPart=true resources, verifies none remain
```

- Secrets: the MongoDB admin password, replica-set keyfile and a lab CA + server certificate are generated on the first `deploy-bench.ps1` run and stored DPAPI-encrypted in `%LOCALAPPDATA%\docdb-repro\bench-secrets.clixml`. They reach Key Vault only through ARM (`bench-mongo-*`, `bench-docdb-conn`); VMs read them with their managed identity. `deploy-bench.ps1` installs the lab CA into `LocalMachine\Root` on the running Windows VMs (rerun it after `resume.ps1` if a VM was stopped).
- Clients pick the target with `REPRO_TARGET=docdb|mongo` (Key Vault secrets `bench-docdb-conn` / `bench-mongo-conn`).
- `bench-ops.ps1` writes a timestamped ops log for every step (the timings are results) to the console, `results/raw/bench-ops/` and the running Windows VMs. mongosh runs on the MongoDB nodes via `az vm run-command`.
- `pause.ps1` / `resume.ps1` also deallocate / start the MongoDB VMs (same `purpose` tag) but never touch the benchmark cluster or the Premium SSD v2 disks. Use `EndOfDay` / `StartOfDay` for the benchmark.
- `snet-client` gets the NSG rule `AllowBenchMongoInVnet` (TCP 27017 within the VNet). Re-applying `main.bicep` removes it; rerun `deploy-bench.ps1`.
- MongoDB nodes run on AMD Das_v6 in zone 2 (this subscription blocks zonal Intel Dsv5/v6 in West US 2; Premium SSD v2 needs a zonal VM): M40 `D4as_v6`, M50 `D8as_v6`, M60 `D16as_v6`, M80 `D32as_v6`. The 3-node replica set is same-zone; DocumentDB HA is ZoneRedundantPreferred. The pre-check verifies the size is offered in the node zones (`-MongoZones`, default 2/2/2) and the Dav6 + regional vCPU quota.

## Governance (nightly VM deallocation)

The lab subscription runs an external cost-governance job that deallocates VMs at night (seen at about 00:45 KST). All lab resources carry the tag `CostControl=Ignore` (Bicep `tags`, applied to the RG and every resource). An Automation runbook (`Set-ReproTags`, `infra/modules/tagguard.bicep`, `scripts/runbooks/Set-ReproTags.ps1`) re-applies the tags every 5 minutes. Automation schedules are at most hourly, so `scripts/setup-tag-guard.ps1` (called by `deploy.ps1`) links 12 hourly schedules offset by 5 minutes. All runs still default to `--deadline-kst 23:30`, in case the exemption is not honored.
## Logging and monitoring (non-interference)

- The test path writes to a bounded in-memory channel; one background writer flushes to local files. When full, events are dropped and counted â€” the test is never blocked.
- Test processes never send logs over the network; only Azure Monitor Agent ships local files (`ReproEvents_CL`, `ReproHuman_CL`) plus Windows perf counters.
- Grafana reads only Azure Monitor metrics and Log Analytics; it never connects to DocumentDB.
- A control run of T0 with AMA stopped vs running quantifies logging overhead: `./scripts/run-t0-overhead-control.ps1 -LaunchOnVm` (blocks OFFâ†’ONâ†’OFFâ†’ON, 150 probes every 10 s each, first 5 after each switch excluded; AMA is always restarted). It ends with `Logging overhead: ... -> NEGLIGIBLE|NOT NEGLIGIBLE`; NEGLIGIBLE = (p50 diff < 1 ms or < 5 %) and p99 diff < 10 %. AMA on Windows is not a Windows service, so OFF/ON uses the extension handler's `disable`/`enable`. The AMA state is sampled every 5 s, and probes that ran in the wrong state are excluded. **Do not use `az vm run-command` on vm-probe during the control:** each run-command creates a guest-agent goal state that re-enables every extension, including AMA. `-Status` therefore reads progress from Log Analytics only.
- Grafana dashboards (`monitoring/grafana/dashboards/`, imported by `deploy.ps1` or `deploy.ps1 -DashboardsOnly`): 1 Overview (DocumentDB metrics, VM perf, runs), 2 Connection phases (T0/T4), 3 Per-test views (T1â€“T4 + control), 4 Human log. All have `test` / `runId` / `vm` variables (queries, not static lists). Reusable KQL is in `monitoring/kql/`.

## Public-repo rules

This repository is **public**. No customer/company names, subscription/tenant IDs, real cluster or host names, object IDs, private IPs or e-mails in committed files, commit messages or branch names. Real values live only in git-ignored files (`repro.env`, `infra/parameters.local.json`, `*.env`, `appsettings.*.local.json`, `.scan-denylist.local`, `.state/`).

The `pre-commit` and `commit-msg` hooks (`.githooks/`, implemented in `scripts/precommit-scan.ps1`) block a commit when they find:

| Rule | Blocks |
|---|---|
| `denylist` | any literal from git-ignored `.scan-denylist.local` (case-insensitive) in staged lines, paths, branch name or commit message |
| `cred-uri` | a Mongo connection string with inline `user:password@` |
| `cluster-host` | a concrete `<name>[.global]` DocumentDB host (the `privatelink` zone name and `<placeholders>` are allowed) |
| `guid` | any GUID not in `.scan-allowlist` (built-in role IDs + zero GUID only) |
| `gitleaks` | gitleaks default secret rules |

Allowed as-is: the lab address space `10.50.0.0/16` and its subnets, the Private DNS zone name, built-in role definition GUIDs (each commented with its role name), and placeholders such as `<cluster>`, `<user>`, `<password>`, `<subscriptionId>`. The hooks print the rule and location only, never the matched value. Lab-generated values (VM private IPs, the lab cluster name) are not customer data, but committed result summaries replace them with `<lab-ip>` / `<lab-cluster>`.
