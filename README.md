# azure-documentdb-connection-test

> [!WARNING]
> **COST WARNING.** The test environment deploys an Azure DocumentDB **M80 (32 vCore / 128 GiB) cluster with 2 shards and High Availability** (compute is billed for every shard and its HA replica), plus up to several D16s_v5 VMs, Azure Bastion, NAT Gateway and Azure Managed Grafana (Standard). This costs a lot **per hour** whether or not a test is running. Check the Azure pricing calculator before deploying.
>
> **Cleanup when you are done:**
> 1. Stop any running test (`Ctrl+C` on the VMs) and copy what you need from `L:\repro-logs\` and Log Analytics.
> 2. Run `./scripts/destroy.ps1` (deletes the whole resource group `rg-docdb-repro-krc`).
> 3. Confirm in the portal that the resource group is gone, and purge the soft-deleted Key Vault if you need the name again.

Reproducible lab to reproduce an intermittent `MongoConnectionException` (inner `EndOfStreamException`) / 30 s connect timeout seen by a customer batch workload on Azure DocumentDB (formerly Azure Cosmos DB for MongoDB vCore), and to identify **which connection phase** fails.

The earlier (June) metric-export script is kept unchanged in [legacy/2026-06-initial/](legacy/2026-06-initial/).

## Background (generic)

- Server: Azure DocumentDB M80, 2 shards, HA, 512 GB per shard, Korea Central, private connectivity only.
- Client: Windows Azure Batch pool with always-on nodes; C# `MongoDB.Driver` 3.11.1 + Polly retry; **a new `MongoClient` per task**; 2 calculations per task share one connection; connect timeout 30 s, 5 retries.
- Symptom: 2–3 days after go-live, `MongoConnectionException` / `EndOfStreamException` in `FindOne`. Queries are fast; connections stall or fail. Recreating the collections makes it go away for a while.
- Server side looked healthy: ≤ ~50 client IPs, new connections/s mostly < 30 (peak ~165 on Monday mornings), SaslStart/IsMaster mostly < 20 ms, no CPU/latency anomaly.
- Workload: `calc_input` insert-only, ~44–50 KB docs, ~12 GB per weekday, `FindOne` by `ReqId`; `calc_output` update-heavy (~125k updates/min at peak), ~300 B docs. Busy on weekdays, near-idle on weekends.

## Hypotheses

| ID | Hypothesis | Main test |
|----|-----------|-----------|
| H1 | **Connection accumulation**: per-task `MongoClient`s are not cleaned up on always-on nodes; sockets, ephemeral ports and monitor connections pile up until a limit is hit. | T2 |
| H2 | **Idle connection drop**: long-idle pooled connections are silently dropped on the network path (Private Endpoint / LB idle timeout); reuse gives `EndOfStreamException`. | T1, T4 |
| H3 | **Collection degradation**: churn on `calc_output` / growth of `calc_input` slows some queries; the shared-connection design turns that into cascading waits. | T3 |
| H4 | **TCP/TLS-phase stall**: waits happen before server auth (TCP accept / TLS handshake), so they are invisible in server-side metrics. | T0, T4 |

## Test scenarios

Every scenario is an independent CLI command. A *task* = create `MongoClient` → `calc_input.FindOne(ReqId)` → simulate 2 calculations (sleep) → `calc_output` update/insert → optional `Dispose`.

| Test | What | Where |
|------|------|-------|
| T0 Baseline | One connection at a time, every 1 min; times DNS, TCP, TLS, hello, SASL, first query separately. Reference for everything else. | `vm-probe` |
| T1 Idle drop | Connect, 1 query, idle N min (4/5/10/30/60, optional 12 h/48 h), then `FindOne` on the same client. `bp` vs `customer` profile. | `vm-probe` |
| T2 Accumulation | 176 concurrent task slots, `--dispose false` vs `true`; per-minute TCP state / ephemeral port / handle counts. Optional reduced port range to accelerate. | one `vm-load` |
| T3 Degradation | Max-rate inserts/updates on `*_aged` for hours; every 30 min an identical probe burst against aged and fresh collections. | `vm-load-*` |
| T4 Monday burst | Hold pools idle N hours, then burst 50/100/170/300 new conn/s against aged and fresh; T0 runs in parallel. | all VMs |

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
| Retry | – | Polly, 5 retries, exponential backoff |

Common: `MongoDB.Driver` **exactly 3.11.1**, .NET 8, new `MongoClient` per task, `MaxConnectionPoolSize=1`, `MinConnectionPoolSize=0`, `--dispose true|false`.

### Connection string

Use the portal's **global SRV** connection string (scheme `mongodb` + `+srv`), of the form:

```text
<srv-scheme>://<user>:<password>@<cluster>.global.<documentdb-host-suffix>/?tls=true&authMechanism=SCRAM-SHA-256&retrywrites=false&maxIdleTimeMS=120000
```

The real value is stored only in Key Vault (`kv-repro-<suffix>`) or the `MONGO_CONN` environment variable on the VMs — never in this repo. If the portal's options differ from the example above, the portal wins; differences are noted here:

- _(to be filled after deploy)_

## Repository layout

```text
legacy/2026-06-initial/   old README + metrics script (unchanged)
infra/                    Bicep (main.bicep + modules), parameters.example.json
src/                      .NET 8: Repro.Common, Repro.Probe, Repro.Load, Repro.Aging
scripts/                  deploy.ps1, destroy.ps1, collect-netstats.ps1, set-portrange.ps1 (+ revert), scan-staged.ps1
monitoring/               dcr/*.json, kql/*.kql, grafana/dashboards/*.json
docs/                     results-template.md
results/                  raw/ is git-ignored; only scrubbed summaries are committed
```

## How to run (draft)

1. **Prerequisites**: Azure CLI (logged in), Bicep, PowerShell 7, permission to create resources and role assignments in the target subscription, M80 quota in Korea Central.
2. **Parameters**: copy `infra/parameters.example.json` to `infra/parameters.local.json` (git-ignored) and fill in real values (admin password, your object ID for Grafana Admin, load VM count, auto-shutdown).
3. **Deploy**: `./scripts/deploy.ps1` — checks quota, runs `what-if`, asks for confirmation, deploys, then imports Grafana dashboards (substituting placeholder IDs at import time).
4. **Connectivity check** (via Bastion on `vm-probe`): `nslookup` of the global host must return a private IP; then a single T0 probe.
5. **Run tests**: see per-test commands in `src/` (added in later commits). Logs go to `L:\repro-logs\{runId}\` as `.jsonl` (machine) and `.log` (human); Azure Monitor Agent ships them to Log Analytics.
6. **Results**: fill `docs/results-template.md` with H1–H4 verdicts.
7. **Destroy**: `./scripts/destroy.ps1`.

## Logging and monitoring (non-interference)

- The test path writes to a bounded in-memory channel; one background writer flushes to local files. When full, events are dropped and counted — the test is never blocked.
- Test processes never send logs over the network; only Azure Monitor Agent ships local files (`ReproEvents_CL`, `ReproHuman_CL`) plus Windows perf counters.
- Grafana reads only Azure Monitor metrics and Log Analytics; it never connects to DocumentDB.
- A control run of T0 with AMA stopped vs running quantifies logging overhead.

## Public-repo rules

This repository is **public**. No customer/company names, subscription/tenant IDs, real cluster or host names, object IDs, private IPs or e-mails in committed files, commit messages or branch names. Real values live only in git-ignored files (`infra/parameters.local.json`, `*.env`, `appsettings.*.local.json`). Run `./scripts/scan-staged.ps1` before every commit.
