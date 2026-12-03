# Capability benchmark plan (branch `capabilities`) – DRAFT v3 for review

Goal: give future Azure DocumentDB adopters measured numbers for sizing and operations, **head-to-head against
self-managed MongoDB Community 8.0 with the same vCores and RAM**. The focus is metrics that matter to HPC / batch
workloads (connection setup and storms, many short tasks, point reads and small updates), plus HA behaviour,
scaling downtime and query-engine differences. Builds on [documentdb-capabilities.md](documentdb-capabilities.md).
The report is a static HTML in the same style as a head-to-head load-test report: headline ratio cards,
throughput and latency-percentile charts, and a per-task table (avg / p99 / p99.9).

## What the documentation states (checked 2026-12-03)

| Item | Documented | Source |
|---|---|---|
| Tiers | M40 4 vCore / 16 GiB, M50 8 / 32, M60 16 / 64, M80 32 / 128 (per shard) | Compute and storage |
| Connections, ops/s, throughput per tier | **not documented** | – |
| Storage IOPS | Premium SSD v2 "configured with the highest achievable IOPS and bandwidth that the compute tier can push", no number per tier | Compute and storage |
| Query time | default 120 s, overridable per query with `maxTimeMS` | Limits |
| Query memory | tier-dependent, ~150 MiB at M80; cross-node data per query 1 GB | Limits |
| Sort | "done in memory and doesn't push down to the index" | Limits |
| Transactions / cursors | 30 s / 10 min | Limits |
| Unique index build | foreground, blocks writes on the collection | Limits |
| Compute scaling | "at any time without interruption"; scaling down is "zero down-time" | Scale a cluster, Scalability overview |
| HA enable / disable | "no database downtime" | High availability |
| HA failover | reads no downtime; writes "may require internal service retries … seen as write slowness"; synchronous replication | High availability |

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
| Plan choice is poor right after a bulk load until statistics warm up | PostgreSQL statistics come from ANALYZE / autovacuum | Q14 |
| Hot document: concurrent `$inc` on one document causes lock contention, worse than WiredTiger | row-level locking in PostgreSQL | H9 |
| MVCC garbage collection runs at unpredictable times; long transactions / open cursors block it | PostgreSQL MVCC + vacuum: dead tuples, bloat under update churn | L1, L2 |
| Lower compression ratio than MongoDB (17.6 % vs 35.3 % with zstd) | different storage format | L3 |
| Unsupported operators (`$set` in aggregation, pipeline updates, `$lookup` sub-pipelines) | compatibility differs per engine | Q15 |
| Failover recovered in ~30 s with `serverSelectionTimeoutMS=30000` | HA design differs | A2 |
| Write ceiling of a single writer must be tested | one primary per shard | H6 |
| `mongorestore` option incompatibility; online migration via change streams | migration tooling | M1, M2 |
| MongoDB WiredTiger checkpoints (every 60 s) caused IOPS spikes and replication lag | storage-engine difference | H6 (1 s IOPS / p99.9 jitter on both) |

## Systems under test

| | DocumentDB | MongoDB Community 8.0 |
|---|---|---|
| Topology | **new 1-shard cluster** (the existing 2-shard cluster can't reduce its shard count) | 1 replica set (no sharding: avoids mongos / config servers) |
| No HA | primary only | single-node replica set (`w:1`) |
| HA | primary + synchronous standby (ZoneRedundantPreferred) | 3-node replica set across zones, `w:majority` |
| Compute | M40 / M50 / M60 / M80 | D4s_v5 / D8s_v5 / D16s_v5 / D32s_v5 (same vCPU and 4 GiB per vCPU) |
| Storage | 512 GiB | Premium SSD v2 512 GiB, IOPS / MB/s set to the DocumentDB maximum measured at the same tier |
| Network | private endpoint, same VNet | private IP, same VNet and subnet class, Linux (Ubuntu 24.04), XFS |
| Security | TLS 1.2+, SCRAM-SHA-256 | TLS 1.2+ (lab CA installed on the client VMs), SCRAM-SHA-256 with default settings |
| Client | same VMs, MongoDB.Driver 3.11.1, identical code and settings; only the connection string differs | same |

Data on both: the same seed (`calc_input` 44–50 KB docs plus `calc_output` ~300 B docs, index `{ReqId: 1}`), sized to
~160 GB so that it exceeds RAM at every tier (cold reads are real). Same document count on both, verified before the run.

## Fairness rules

- Same client VMs, region, driver, connection options, pool sizes, warm-up (2 min) and step lengths. The run order
  alternates (A-B, then B-A at the next tier) to cancel time-of-day effects.
- Each system keeps its defaults; anything tuned is listed in the report (e.g. MongoDB `wiredTigerCacheSizeGB` stays default).
- Every number is from at least 2 runs. If the runs differ by > 15 %, a third run decides.
- What isn't comparable is stated, not hidden: managed-service features (backups, patching, HA automation) vs
  self-managed effort, and the price per hour of each configuration (listed next to the results).

## HPC / batch comparison suite (both systems, M50 / M60 / M80, HA off)

Each step lasts 3 min. A ramp stops when throughput rises < 5 % or p99 > 10× the step-1 p99. Recorded: ops/s,
avg / p50 / p99 / p99.9, errors by type, server CPU / memory / IOPS. MongoDB server metrics come from a
node_exporter-like collector into the same Log Analytics workspace.

| ID | Metric | HPC relevance |
|---|---|---|
| H1 | New-connection phases (DNS, TCP, TLS, hello, SASL, first query) p50 / p99 / p99.9 | one connection per task; SCRAM cost differs per server |
| H2 | New connections/s ramp 100 → 300 → 600 → 1,200 → 2,400: achieved rate, handshake p99, errors | connection storm at batch start |
| H3 | Held idle authenticated connections in steps of 2,000 up to 20,000: ceiling, server memory per connection | nodes × pool size |
| H4 | Burst after 30 min idle: first-operation latency, error rate | Monday-morning pattern |
| H5 | Indexed `FindOne` by `ReqId`, async in-flight ramp 64 → 2,048: QPS ceiling and percentiles, hot vs cold keys | core read |
| H6 | Update ~300 B by `_id` ramp; insert 47 KB ramp into a scratch collection (dropped afterwards) | calc_output / calc_input |
| H7 | **Customer task** (new client → FindOne → 2 updates → dispose) at 176 concurrent slots: tasks/s, per-phase latency | headline "task" row |
| H8 | Slow query vs neighbours: 4 concurrent index walks during H5 at 50 % load, neighbour p99 | noisy batch jobs; MongoDB has no default time limit |
| H9 | Hot document: 1 / 16 / 64 / 256 concurrent `$inc` on one document vs spread over 10k documents: ops/s, p99, errors / write conflicts | shared counters, job-status documents |

## L – Long-run storage behaviour (both systems, M50, HA off)

| ID | Check |
|---|---|
| L1 | Update churn for 2 h at a fixed 70 % of the H6 ceiling on `calc_output`: storage used, update p99 and IOPS over time (bloat / vacuum vs WiredTiger) |
| L2 | Same as L1 with an idle open cursor / long transaction kept for the first hour: does it block cleanup (storage growth, latency)? Is cleanup visible after it closes? |
| L3 | Compression: load the same 10 GB of realistic JSON-like documents (text, repeated field names, numbers; not the random seed payload) into both and compare data size, storage size and index size |

The extra load VMs (up to 2) are added only if a client VM exceeds ~70 % CPU.

## HA behaviour (both systems, M40 and M50 only)

The purpose is to see how HA changes behaviour, not to rank tiers.

| ID | Check |
|---|---|
| A1 | H5 / H6 / H7 with HA on vs off: write latency and ceiling cost of synchronous replication (DocumentDB standby vs MongoDB `w:majority`) |
| A2 | Failover: DocumentDB, if a customer-triggerable failover / restart API exists (checked once; otherwise "not covered"); MongoDB `rs.stepDown()` and primary VM restart. Measured by the continuity probe |
| A3 | Read behaviour on the standby / secondaries: DocumentDB standby isn't readable; MongoDB `secondaryPreferred` |
| A4 | Read-after-write: write then immediately read with each read preference; stale-read rate and MongoDB secondary lag under H6 load. A DocumentDB replica cluster (readable) is **not** planned (extra cluster cost); it's listed as not covered |

## S – Availability during scaling and HA changes (continuity probe)

During every transition a **continuity probe** runs from 2 VMs: 4 clients doing a write + read every 100 ms on a pooled
connection, plus one new connection per second, once with `retryWrites=false` (the portal connection string) and once
with `retryWrites=true`. It records every error with its type, the gaps between successes (worst gap = observed
downtime) and latency spikes.

| # | DocumentDB transition | MongoDB equivalent |
|---|---|---|
| S1 | M50 → M60 → M80, HA off (scale up) | single node VM resize (stop / resize / start) |
| S2 | M80 → M40, HA off (scale down) | VM resize down |
| S3 | enable HA at M40 | add 2 members + initial sync |
| S4 | M40 → M50, HA on (scale up with HA) | rolling resize: secondaries, then stepDown + primary |
| S5 | M50 → M40, HA on (scale down with HA) | rolling resize down |
| S6 | disable HA at M40 | remove 2 members |

## Q – Query engine: DocumentDB vs MongoDB 8.0 on the same data (M50 or M60, HA off)

Each check runs on both systems: explain plan, timing and result, judged "same" / "different" with evidence.

| ID | Check |
|---|---|
| Q1 | Sort on an indexed field + `limit`: cost proportional to the matching set (in-memory sort, as documented) or to the limit; equality + sort, range + sort, `_id` sort |
| Q2 | Compound index: prefix use, equality-sort-range order, non-prefix field |
| Q3 | `$in`, `$or` (index union?), `$ne` / `$nin`, `$exists`, `null` |
| Q4 | `$regex`: anchored prefix vs unanchored vs case-insensitive |
| Q5 | Covered query (projection of indexed fields only): FETCH or not |
| Q6 | Plan choice with two candidate indexes; `hint()` support and effect; plan cache |
| Q7 | `countDocuments({})`, `estimatedDocumentCount`, `distinct` on ~160 GB |
| Q8 | Aggregation memory limit (`$group` with high cardinality, unindexed `$sort`): threshold, error, `allowDiskUse` (at every tier on DocumentDB) |
| Q9 | Index walk / skip + sort / collection scan (T5 shapes): time and time-limit behaviour |
| Q10 | Index build on ~20 GB under write load: build time, write-latency impact, unique vs non-unique |
| Q11 | Limits: transaction > 30 s, idle cursor > 10 min, `maxTimeMS` above 120 s |
| Q12 | Partial index: `partialFilterExpression {f: {$exists: true}}` with queries `f: {$in}`, `f: value`, exact-match filter: IXSCAN or not |
| Q13 | Plan fixes reported for Amazon DocumentDB: equality + sort with/without a range on the sort field, a redundant sort matching the index order, an extra (unneeded) filter field: plan and time on both |
| Q14 | Statistics warm-up: create a new collection, bulk load it, then immediately explain the Q6 / Q13 queries; repeat after 30 min of normal load and after a manual stats refresh if one is exposed. Does the plan change? |
| Q15 | Compatibility list: aggregation `$set` / `$unset`, update with an aggregation pipeline, `$lookup` with a sub-pipeline, `$merge` / `$out`, `$facet`, change streams, `collMod`, `db.setProfilingLevel` / `system.profile`, `currentOp` / `killOp`. Each is marked supported / unsupported / different |

## M – Migration tooling (once, M50)

| ID | Check |
|---|---|
| M1 | `mongodump` from MongoDB 8.0 → `mongorestore` into DocumentDB (current mongo-tools): options that fail, throughput (GB/h) with `--numParallelCollections` / `--numInsertionWorkersPerCollection`, index build at the end vs before |
| M2 | Change streams on DocumentDB: supported or not; if yes, lag under H6 load (the basis for online migration) |

## Observability

Also recorded for both systems: how slow queries are found (DocumentDB: diagnostic logs `VCoreMongoRequests` and
whether the profiler works; MongoDB: profiler / log), which connection count is visible (DocumentDB has no
connection-count metric; MongoDB `serverStatus.connections`), and the effort to set each up.

## Safeguards, cost and schedule

- Quota (West US 2, 100 vCPU, 36 in use): MongoDB runs one size at a time (≤ D32s_v5 single node = 68 vCPU in use;
  3 × D8s_v5 = 60). Up to 2 extra load VMs fit only when MongoDB is ≤ D16s_v5.
- New resources: 1-shard DocumentDB cluster, MongoDB VMs + Premium SSD v2 disks, all in the lab RG with the same
  tags and tag guard. Scratch collections are dropped after each step. Same rules as before: `--deadline-kst`, no
  secrets, scan hooks, lab values masked.
- Results: `results/` per configuration (JSON + markdown) and `results/compare-documentdb-vs-mongodb.html`, plus an
  updated `documentdb-capabilities.md` (sizing table per tier).
- Code: `infra/modules/mongovm.bicep`, `Repro.Bench` (async ramps, H1–H9, L, continuity probe, Q and M suites), a MongoDB
  metrics collector and an HTML report generator. About 1 day before any cluster time.
- Runtime: day 1 deploy + seed both (~2 × 1.5 h in parallel), M1 (seeding DocumentDB by mongorestore doubles as the
  test) and H at M50; day 2 L1–L3 and H at M60 / M80, S1–S2; day 3 HA (A1–A4, S3–S6) at M40 / M50; day 4 (half) Q and M2.
  **About 3.5 daytime sessions.**
- The existing 2-shard cluster stays paused at M30 (unchanged) and is not used.
