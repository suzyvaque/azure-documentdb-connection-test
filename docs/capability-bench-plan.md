# Capability benchmark plan (branch `capabilities`) – DRAFT v4 for review

Goal: give future Azure DocumentDB adopters measured numbers for sizing and operations, **head-to-head against
self-managed MongoDB Community 8.0 with the same vCores and RAM**. The focus is metrics that matter to HPC / batch
workloads (connection setup and storms, many short tasks, point reads and small updates), query behaviour as
collections grow, HA behaviour, scaling downtime and query-engine differences. Builds on
[documentdb-capabilities.md](documentdb-capabilities.md). The report is a static HTML in the same style as a
head-to-head load-test report: headline ratio cards, throughput and latency-percentile charts, and a per-task table
(avg / p99 / p99.9).

## What the documentation and the service state (checked 2026-12-03)

| Item | Documented / observed | Source |
|---|---|---|
| Tiers | M40 4 vCore / 16 GiB, M50 8 / 32, M60 16 / 64, M80 32 / 128 (per shard) | Compute and storage |
| Connections, ops/s, throughput per tier | **not documented** | – |
| Storage IOPS | Premium SSD v2 "configured with the highest achievable IOPS and bandwidth that the compute tier can push", no number per tier | Compute and storage |
| Query time | default 120 s, overridable per query with `maxTimeMS` | Limits |
| Query memory | tier-dependent, ~150 MiB at M80; cross-node data per query 1 GB | Limits |
| Sort | "done in memory and doesn't push down to the index" | Limits |
| Transactions / cursors | 30 s / 10 min | Limits |
| Unique index build | foreground, blocks writes on the collection | Limits |
| Compute scaling | "You can change the cluster tier to suit your needs at any time without interruption"; scaling down "is a zero down-time operation with no disruption to the service" | Scale or configure a cluster; Scalability overview |
| HA enable / disable | "There's no database downtime when high availability is enabled or disabled" | High availability |
| HA failover | "The switch to standby is done with no downtime for reads. Write operations may require internal service retries during the switch phase. These retries might be seen as write slowness on the application side." | High availability, section "What happens during a failover" |
| Azure Monitor metrics | `CpuPercent`, `MemoryPercent`, `CommittedMemoryPercent`, `IOPS`, `AutoscaleUtilizationPercent`, `StoragePercent`, `StorageUsed`, `NetworkBytesIngress/Egress`, `MongoRequestDurationMs` (dimensions incl. `Operation`, `ErrorCode`). Finest grain **1 minute**. **No connection-count metric.** | `az monitor metrics list-definitions` on the lab cluster |

The plan targets the gaps: per-tier capacity, the HA write cost, and checking the "no interruption" claims from a
client's point of view, each against MongoDB on identical hardware.

## Lessons from MongoDB → Amazon DocumentDB migration reports (hypotheses to verify)

Two public AWS Korea blog posts (2026-04) describe a production migration from MongoDB Atlas to **Amazon DocumentDB**
(index tuning; performance / cost). Amazon DocumentDB is a different product: it is built on Aurora storage, while
Azure DocumentDB is built on the open-source DocumentDB engine on PostgreSQL. Each lesson is therefore a **hypothesis
to test on Azure DocumentDB vs MongoDB 8.0**, not an assumption:

| Reported for Amazon DocumentDB | Why it may apply to Azure DocumentDB | Test |
|---|---|---|
| No SORT_MERGE: `$or` / `$in` + sort fetches all matches and sorts in memory | Azure docs: "sorting is done in memory and doesn't push down to the index" | Q1, Q3 |
| Partial index used only when the filter matches `partialFilterExpression` exactly | different planner | Q12 |
| Prefix `$regex` doesn't reliably use the index; a `$gte` / `$lt` range does | different planner | Q4 |
| Planner picks an index that matches neither filter nor sort; adding a range on the sort field or removing a redundant sort or shard-key filter fixes it | different planner | Q6, Q13 |
| Plan choice is poor right after a bulk load until statistics warm up | PostgreSQL statistics come from ANALYZE / autovacuum | Q14, Q16 |
| Hot document: concurrent `$inc` on one document causes lock contention, worse than WiredTiger | row-level locking in PostgreSQL | H9 |
| MVCC garbage collection runs at unpredictable times; long transactions / open cursors block it | PostgreSQL MVCC + vacuum: dead tuples, bloat under update churn | L1, L2 |
| Lower compression ratio than MongoDB (17.6 % vs 35.3 % with zstd) | different storage format | L3 |
| Unsupported operators (`$set` in aggregation, pipeline updates, `$lookup` sub-pipelines) | compatibility differs per engine | Q15 |
| Failover recovered in ~30 s with `serverSelectionTimeoutMS=30000` | HA design differs | A2 |
| Write ceiling of a single writer must be tested | one primary per shard | H6 |
| `mongorestore` option incompatibility; online migration via change streams | migration tooling | M1, M2 |
| MongoDB WiredTiger checkpoints (every 60 s) caused IOPS spikes and replication lag | storage-engine difference | H6 (1-minute IOPS on both; 1-second client-side latency jitter on both) |

## Systems under test

| | DocumentDB | MongoDB Community 8.0 |
|---|---|---|
| Topology | **new 1-shard cluster** (the existing 2-shard cluster can't reduce its shard count; it stays paused and unused) | 1 replica set (no sharding: avoids mongos / config servers) |
| No HA | primary only | single-node replica set (`w:1`) |
| HA | primary + synchronous standby (ZoneRedundantPreferred) | 3-node replica set in zone 2 (same zone, see below), `w:majority` |
| Compute | M40 / M50 / M60 / M80 | AMD Das_v6: D4as_v6 / D8as_v6 / D16as_v6 / D32as_v6 (same vCPU and 4 GiB per vCPU), zone 2 |
| Storage | 512 GiB | Premium SSD v2 512 GiB; IOPS / MB/s set per tier from the DocumentDB measurement (below) |
| Network | private endpoint, same VNet | private IP, same VNet, Linux (Ubuntu 24.04), XFS |
| Security | TLS 1.2+, SCRAM-SHA-256 | TLS 1.2+ (lab CA installed on the client VMs), SCRAM-SHA-256 with default settings |
| Client | same VMs, MongoDB.Driver 3.11.1, identical code and settings; only the connection string differs | same |

MongoDB nodes run on AMD Das_v6 in zone 2 (this subscription blocks zonal Intel Dsv5/v6 in West US 2; Premium SSD v2 needs a zonal VM). The 3-node replica set is therefore same-zone, while DocumentDB HA is ZoneRedundantPreferred; the report states this.

**Data:** the same generator seeds both systems (no dump / restore): `calc_input` 44–50 KB documents plus
`calc_output` ~300 B documents, index `{ReqId: 1}`, about **250 GB**. That is ~1.8× the RAM of M80 (128 GiB ≈ 137 GB)
and ~7× that of M50, so cold reads happen at every tier. Same document count on both, verified before any run.
Storage use stays ≤ ~60 % of 512 GiB including the L and Q16 collections.

**MongoDB disk performance, per tier.** At each tier the DocumentDB H6 insert ramp runs first. Its peak 1-minute
`IOPS` (Max) and the matching MB/s (from `NetworkBytesIngress`) set the MongoDB disk, capped by the VM's own disk
limit, before MongoDB runs. Both the measured value and any VM cap are reported (Das_v6 uncached Premium SSD v2 limits,
Microsoft Learn Dasv6-series, burst not used: D4as_v6 7,600 IOPS / 180 MB/s, D8as_v6 15,200 / 360, D16as_v6 30,400 /
720, D32as_v6 57,600 / 1,440; a new disk starts at the limit of its size). Premium SSD v2
performance can change **4 times per 24 h, and disk creation counts as one**. Changes planned: day 1 creation + M50
(2); day 3 M60, M80, M40 (3, > 24 h after creation); day 4 new secondaries created at the M40 value, then M50 on all 3
disks (1 change each). This fits.

## Fairness rules

- Same client VMs, region, driver, connection options, pool sizes and warm-up (1 min). Steps last **2 min**.
- **M50 runs the two systems in parallel**, one identical load VM each (removes time-of-day effects, halves the
  time). If a load VM exceeds ~70 % CPU, that test is rerun sequentially with both load VMs. M60 / M80 / M40 run
  sequentially with all load VMs, alternating which system goes first.
- **Repeat runs:** at M50 the headline tests (H2, H5, H6, H7) run twice per system. If the runs differ by > 15 %, a
  third run decides. Other tiers run once, so their results are labelled "single run".
- **M80 client capacity:** the regional quota is 100 vCPU. At M80 both systems use the same 4 load VMs: 4 × D16s_v5 +
  vm-probe D4s_v5 = 68 vCPU in the DSv5 family, MongoDB D32as_v6 = 32 vCPU in the Dav6 family; the 100 vCPU regional
  total still applies (68 + 32 = 100). If a load VM still exceeds ~70 % CPU, that M80 result is labelled
  "client-bound" and a quota increase is requested before any rerun.
- Each system keeps its defaults; anything tuned is listed in the report (e.g. MongoDB `wiredTigerCacheSizeGB` stays default).
- What isn't comparable is stated, not hidden: managed-service features (backups, patching, HA automation) vs
  self-managed effort, and the price per hour of each configuration (listed next to the results).

## H – HPC / batch suite (HA off)

Ramps stop when throughput rises < 5 % or p99 > 10× the step-1 p99. Recorded: ops/s, avg / p50 / p99 / p99.9, errors
by type, server CPU / memory / IOPS (1-minute on both systems). The MongoDB host also reports 1-second IOPS, but only
1-minute values are compared. 1-second **client-side** latency jitter is compared for both.

| ID | Metric | HPC relevance | Tiers |
|---|---|---|---|
| H1 | New-connection phases (DNS, TCP, TLS, hello, SASL, first query) p50 / p99 / p99.9 | one connection per task; SCRAM cost differs per server | M50 |
| H2 | New connections/s ramp 100 → 300 → 600 → 1,200 → 2,400: achieved rate, handshake p99, errors | connection storm at batch start | M50 ×2, M60, M80 |
| H3 | Held idle authenticated connections in steps of 2,000 up to 20,000: ceiling, server memory per connection | nodes × pool size | M50 |
| H4 | Burst after 30 min idle: first-operation latency, error rate (the idle half overlaps the other system's run) | Monday-morning pattern | M50 |
| H5 | Indexed `FindOne` by `ReqId`, async in-flight ramp 64 → 2,048, cold keys (hot keys too at M50 only) | core read | M50 ×2, M60, M80, M40 |
| H6 | Update ~300 B by `_id` ramp; insert 47 KB ramp into a scratch collection (dropped afterwards) | write ceiling; sets the MongoDB disk | M50 ×2, M60, M80, M40 |
| H7 | **Customer task** (new client → FindOne → 2 updates → dispose) at 176 concurrent slots: tasks/s, per-phase latency | headline "task" row | M50 ×2, M60, M80, M40 |
| H8 | Slow query vs neighbours: 4 concurrent index walks during H5 at 50 % load, neighbour p99 | noisy batch jobs; MongoDB has no default time limit | M50 |
| H9 | Hot document: 1 / 16 / 64 / 256 concurrent `$inc` on one document vs spread over 10k documents | shared counters, job-status documents | M50 |

## Q – Query engine and growth: DocumentDB vs MongoDB 8.0 on the same data (M50, HA off)

Each check runs on both systems: explain plan, timing and result, judged "same" / "different" with evidence.
**Early block (day 1–2, right after seeding):** Q16, Q14, Q1, Q6, Q9, Q13, the items most relevant to the customer case.

| ID | Check |
|---|---|
| Q16 | **Growth to timeout** (reproduces the customer symptom). A separate collection with ~2 KB documents grows 1 M → 5 M → 20 M. At each step, run the customer's query shape (range on `ReqId` + unindexed filter, i.e. the index walk) with only `{ReqId: 1}`, and the same query with the right index (`{ReqId: 1, <filter field>: 1}`) and the exact-match shape. Record explain() and p50 / p99 per step. Report the size where each crosses 30 s (client timeout) and 120 s (DocumentDB limit; MongoDB has none). If 120 s isn't reached at 20 M, extrapolate from the curve rather than grow storage. Paired with Q14: explain immediately after each load step and again after 30 min |
| Q14 | Statistics warm-up: right after a bulk load, explain the Q6 / Q13 / Q16 queries; repeat after 30 min of normal load and after a manual stats refresh if one is exposed. Does the plan change? |
| Q1 | Sort on an indexed field + `limit`: cost proportional to the matching set (in-memory sort, as documented) or to the limit; equality + sort, range + sort, `_id` sort |
| Q6 | Plan choice with two candidate indexes; `hint()` support and effect; plan cache |
| Q9 | Index walk / skip + sort / collection scan (T5 shapes): time and time-limit behaviour |
| Q13 | Plan fixes reported for Amazon DocumentDB: equality + sort with/without a range on the sort field, a redundant sort matching the index order, an extra (unneeded) filter field |
| Q2 | Compound index: prefix use, equality-sort-range order, non-prefix field |
| Q3 | `$in`, `$or` (index union? sort merge?), `$ne` / `$nin`, `$exists`, `null` |
| Q4 | `$regex`: anchored prefix vs unanchored vs case-insensitive, and the `$gte` / `$lt` rewrite |
| Q5 | Covered query (projection of indexed fields only): FETCH or not |
| Q7 | `countDocuments({})`, `estimatedDocumentCount`, `distinct` on ~250 GB |
| Q8 | Aggregation memory limit (`$group` with high cardinality, unindexed `$sort`) at M50: threshold, error, `allowDiskUse` |
| Q10 | Index build on ~20 GB under write load: build time, write-latency impact, unique vs non-unique |
| Q11 | Limits: transaction > 30 s, idle cursor > 10 min, `maxTimeMS` above 120 s |
| Q12 | Partial index: `partialFilterExpression {f: {$exists: true}}` with queries `f: {$in}`, `f: value`, exact-match filter |
| Q15 | Compatibility list: aggregation `$set` / `$unset`, update with an aggregation pipeline, `$lookup` with a sub-pipeline, `$merge` / `$out`, `$facet`, change streams, `collMod`, `db.setProfilingLevel` / `system.profile`, `currentOp` / `killOp`: supported / unsupported / different |

## L – Long-run storage behaviour (both systems in parallel, M50, HA off)

| ID | Check |
|---|---|
| L1 | Update churn for 60 min at a fixed 70 % of the H6 update ceiling on `calc_output`: storage used, update p99 and IOPS over time (bloat / vacuum vs WiredTiger) |
| L2 | 60 min like L1, with an idle open cursor / long transaction held for the first 30 min: does it block cleanup? Is cleanup visible after it closes? |
| L3 | Compression: the same 10 GB of realistic JSON-like documents (text, repeated field names, numbers; not the random seed payload) on both: data, storage and index size |

## M – Migration tooling (M50)

| ID | Check |
|---|---|
| M1 | A ~20 GB subset collection: `mongodump` from MongoDB 8.0 (to a load VM's disk, ≥ 25 GB free checked first) → `mongorestore` into DocumentDB with current mongo-tools: options that fail, GB/h with `--numParallelCollections` / `--numInsertionWorkersPerCollection`, index build at the end vs before |
| M2 | Change streams on DocumentDB: supported or not; if yes, lag under H6 load (the basis for online migration) |

## A – HA behaviour (both systems, M40 and M50)

The purpose is to see how HA changes behaviour, not to rank tiers. HA-off baselines: M50 from day 2, M40 from day 3.

| ID | Check |
|---|---|
| A1 | H5 / H6 / H7 with HA on vs off: write latency and ceiling cost of synchronous replication (DocumentDB standby vs MongoDB `w:majority`) |
| A2 | Failover: DocumentDB, if a customer-triggerable failover / restart API exists (checked once; otherwise "not covered"); MongoDB `rs.stepDown()` and primary VM restart. Measured by the continuity probe |
| A3 | Reads on the standby / secondaries: DocumentDB standby isn't readable; MongoDB `secondaryPreferred` |
| A4 | Read-after-write: write then immediately read with each read preference; stale-read rate and MongoDB secondary lag under H6 load. A DocumentDB replica cluster (readable) is **not** planned (extra cluster cost) and is listed as not covered |

## S – Availability during scaling and HA changes (continuity probe)

During every transition, **two continuity probes run at the same time**: `retryWrites=false` (portal connection
string) on vm-probe and `retryWrites=true` on vm-load-02 (no load runs during transitions). Each has 4 clients doing a
write + read every 100 ms on a pooled connection plus one new connection per second, and records every error with
its type, the gaps between successes (worst gap = observed downtime) and latency spikes.

| # | DocumentDB transition | MongoDB equivalent | Report as |
|---|---|---|---|
| S1 | M50 → M60 → M80, HA off (scale up) | single node VM resize (stop / resize / start) | MongoDB: **downtime by design** (no online option without HA); gap duration listed for information, not ranked |
| S2 | M80 → M40, HA off (scale down) | VM resize down | same as S1 |
| S3 | enable HA at M40 | add 2 members; real initial sync of ~250 GB (time-to-HA measured) | measured on both |
| S4 | M40 → M50, HA on (scale up with HA) | rolling resize: secondaries, then stepDown + primary | **the fair online-scaling comparison** |
| S5 | M50 → M40, HA on (scale down with HA) | rolling resize down | measured on both |
| S6 | disable HA at M40 | remove 2 members | measured on both |

## Observability

Recorded for both systems: how slow queries are found (DocumentDB: diagnostic logs `VCoreMongoRequests` and whether
the profiler works; MongoDB: profiler / log), which connection count is visible (DocumentDB: no Azure Monitor metric,
so `serverStatus` / `currentOp` support is checked; MongoDB: `serverStatus.connections`), and the effort to set each up.

## Schedule (daytime sessions, deadline 23:30 KST each day)

| Day | Work | Hours |
|---|---|---|
| 0 | Code: `infra/modules/mongovm.bicep`, `Repro.Bench` (async ramps, H, L, continuity probe, Q / M suites), MongoDB metrics collector, HTML report generator; unit tests. No new Azure resources | ~1 day |
| 1 | Deploy 1-shard DocumentDB M50 + MongoDB D8as_v6 (~0.5 h); seed both in parallel, ~250 GB each (~2.5 h); DocumentDB H6 insert ramp → set MongoDB disk; **Q early block** (Q16 + Q14, Q1, Q6, Q9, Q13; ~2.5 h, parallel) | ~6 h |
| 2 | M50 H run 1 (all H, parallel, ~2 h) + run 2 of H2 / H5 / H6 / H7 (~1 h); L1–L3 (~2.2 h, parallel); M1 (~1 h); Q8 | ~6.5 h |
| 3 | S1 (M50 → M60): H2 / H5 / H6 / H7 at M60 (~1.7 h); S1 (M60 → M80): same at M80 with 4 load VMs (~1.7 h); S2 (M80 → M40); H5 / H6 / H7 at M40 HA off (~1.5 h) | ~6.5 h |
| 4 | S3 at M40 (MongoDB initial sync ~1–1.5 h runs in the background while DocumentDB HA enables, 15–37 min); A1 at M40 HA on (~1.5 h); A2–A4 (~1 h); S4 (M40 → M50 HA); A1 at M50 HA on (~1.5 h); S5; S6 | ~7.5 h |
| 5 (half) | Remaining Q (Q2–Q5, Q7, Q10–Q12, Q15) and M2 at M50 HA off; report; **teardown** | ~4 h |

**If the schedule slips, cut in this order:** M2 → Q15 → Q10 → H9 → L2 → A4 → second M50 run of H2.
**Hard deadline:** all new resources deleted by day 5, 23:30 KST (target 2026-12-11 if day 1 is 2026-12-07).

## Cost estimate (USD, pay-as-you-go retail prices, West US 2, from the public Azure retail price API)

Hourly rates used: DocumentDB compute per physical node M30 0.29, M40 0.57, M50 1.14, M60 2.29, M80 4.57
(HA = ×2; confirm in the pricing calculator), storage 512 GiB ≈ $2 per day per node. MongoDB Linux VMs (Das_v6) D4as 0.18,
D8as 0.36, D16as 0.73, D32as 1.45. Premium SSD v2 512 GiB at ~15-60k IOPS ≈ $0.20 per hour per disk, **billed
24 h a day, also while the VM is stopped**. Windows load VMs D16s 1.50 (×2, ×4 at M80) plus vm-probe D4s 0.38. The
existing paused 2-shard cluster (M30, kept by decision) ≈ $17.5 per day. Log Analytics / Grafana ingestion isn't included.

| Day | Main items | ≈ USD |
|---|---|---|
| 0 | existing paused cluster only | 18 |
| 1 | DocumentDB M50 10 h + M40 overnight, MongoDB D8as 10 h, load + probe VMs 10 h, 1 disk, existing cluster | 80 |
| 2 | same as day 1 | 80 |
| 3 | M60 / M80 / M40 ~3 h each, MongoDB D16as / D32as / D4as, 2 extra load VMs 3 h, existing cluster | 105 |
| 4 | M40 HA 5 h + M50 HA 4 h, 3 × D4as then 3 × D8as, 3 disks, existing cluster | 95 |
| 5 | M50 5 h, D8as 5 h, clients 5 h, then teardown | 50 |
| **Total** | | **≈ 430** |

**End of each day:** the new cluster is scaled to M40 with HA off (cheap overnight, and the scale-down is a measured
transition anyway). The MongoDB VMs and load VMs are deallocated. MongoDB disks are **kept** overnight: they cost
~$5 per disk per day, while reseeding 250 GB costs ~2.5 h of the whole lab. **Teardown on day 5** (`scripts/destroy-bench.ps1`): deletes the new cluster,
the MongoDB VMs, disks, NICs and the lab CA secret, and verifies none remain. The existing lab and its paused
2-shard cluster stay as decided.

## Reporting

1. `./scripts/bench-export.ps1 [-Days 7 | -Since <utc> -Until <utc>]` (lab config via `$env:REPRO_CONFIG`): read-only Log Analytics query of `bench.step` / `bench.result` / `bench.probe`, fills server CPU / memory / IOPS per step (DocumentDB: `AzureMetrics` Maximum; MongoDB: `Perf`, max across `mongo-*` nodes), scrubs host names / IPs / connection strings / GUIDs, writes `results/bench/bench-<yyyyMMdd>.json`.
2. `python scripts/bench_report.py results/bench/*.json -o results/compare-documentdb-vs-mongodb.html` (stdlib only; Chart.js 4 from the CDN): ratio cards, ramp charts and tables with an M40–M80 tier selector. Events present in several export files are used once (key: tsUtc + phase + runId + step / name). Error counts are split into client-side (`skipped:*`, `MongoWaitQueueFullException`, `SocketException:AddressAlreadyInUse` / `NoBufferSpaceAvailable`, `TCP:SocketException`, `TimeoutException:checkout`, `DNS:*`) and server-side (everything else). Steps with `extra.runNo` = 0 are client calibration runs: left out of ratios and charts and listed in the footer as "calibration". Client-bound steps (client CPU > 70 %, `extra.clientBound`, `skipped:*` > 1 % of attempts, or any other client-side error) never decide a ratio card. H7 is compared on the findOne phase p99 (fallback: DB ms per task), not on tasks/s, which is capped by the simulated calculation.
   Optional hand-written `results/bench/annotations.json` (next to the first input, or `--annotations <path>`): a list of `{system: "docdb"|"mongo"|"*", tier, id, variant, runNo?, before?, note, excludeFromRatio}`; `before` (ISO UTC) matches events with `tsUtc` earlier than it. The note is shown on matching cards / rows; `excludeFromRatio` steps are left out of ratios and charts and listed in the footer.
3. Synthetic sample: `python tests/bench/make_fixture.py` → `tests/bench/fixture-bench.json`; render it to `tests/bench/fixture-report.html` with step 2.

## Review changes (v3 → v4)

| # | Review point | Change |
|---|---|---|
| 1 | Schedule didn't fit | 2-min steps; repeats only at M50 and only for H2 / H5 / H6 / H7; M50 runs both systems in parallel; M60 / M80 run H2 / H5 / H6 / H7 once; hot keys only at M50; honest schedule of 5.5 days incl. code |
| 2 | Seeding vs M1 conflict | both seeded by the generator; M1 measured on a ~20 GB subset |
| 3 | Q too late | Q early block on day 1 right after seeding |
| 4 | Customer symptom not reproduced | Q16 growth-to-timeout, paired with Q14 |
| 5 | HA citation | exact quote and section name added |
| 6 | 1-second IOPS | 1-minute IOPS on both; 1-second client-side jitter only |
| 7 | MongoDB disk IOPS | DocumentDB H6 insert ramp first per tier, VM caps listed, SSD v2 change limit (4 / 24 h incl. creation) planned |
| 8 | Data size vs M80 RAM | 250 GB |
| 9 | Connection-count metric | verified against the metric list (none); `serverStatus` / `currentOp` support checked |
| 10 | M80 clients | same 4 load VMs for both (fits 100 vCPU exactly); "client-bound" label + quota request if needed |
| 11 | Continuity probe | both retryWrites variants at the same time on two VMs |
| 12 | S1 / S2 fairness | MongoDB single-node resize reported as "downtime by design"; S4 / S5 are the fair comparison |
| 13 | Initial sync | real initial sync measured as time-to-HA, scheduled in the background on day 4 |
| 14 | Q8 scope | Q8 at M50 only |
| 15 | Cost / teardown | daily cost table, end-of-day policy, hard deadline, teardown script |