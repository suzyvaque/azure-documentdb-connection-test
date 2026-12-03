# Capability benchmark plan (branch `capabilities`) – DRAFT for review

Goal: give future Azure DocumentDB adopters measured numbers for sizing and operations: what an M50 / M60 / M80
2-shard cluster can sustain with and without HA, what scaling and HA changes cost in availability, and where the
query engine behaves differently from MongoDB. Builds on [documentdb-capabilities.md](documentdb-capabilities.md).

## What the documentation states (checked 2026-12-03)

| Item | Documented | Source |
|---|---|---|
| Tiers | M50 8 vCore / 32 GiB, M60 16 / 64, M80 32 / 128, M200 64 / 256 (per shard) | Compute and storage |
| Connections, ops/s, throughput per tier | **not documented** | – |
| Storage IOPS | Premium SSD v2 "configured with the highest achievable IOPS and bandwidth that the compute tier can push" – no number per tier | Compute and storage |
| Query time | default 120 s, overridable per query with `maxTimeMS` | Limits |
| Query memory | tier-dependent, ~150 MiB at M80; cross-node data per query 1 GB | Limits |
| Sort | "done in memory and doesn't push down to the index" | Limits |
| Transactions / cursors | 30 s / 10 min | Limits |
| Unique index build | foreground, blocks writes on the collection | Limits |
| Compute scaling | "at any time without interruption"; scaling down is "zero down-time" | Scale a cluster, Scalability overview |
| HA enable / disable | "no database downtime" | High availability |
| HA failover | reads no downtime; writes "may require internal service retries … seen as write slowness"; synchronous replication | High availability |

So the plan targets exactly the gaps: per-tier capacity, the HA write cost, and verifying the "no interruption"
claims from a client's point of view.

## Why the earlier numbers were not the cluster's limit

T3/T7 used synchronous threads (≤ 64 per VM). Client CPU was 13 % and the busiest shard reached 57 % CPU, so the
limit was round-trip latency × thread count. The new benchmark uses **async, in-flight-concurrency ramps** (e.g. 64 →
256 → 1,024 → 2,048 operations in flight in total) with a sized `maxPoolSize`, and adds load VMs only if a client VM
exceeds ~70 % CPU. The regional quota allows up to 6 × D16s_v5 load VMs (currently 2).

## B – Capacity per configuration (M50, M60, M80 × HA off / on)

Each configuration runs the same suite. A step lasts 3 min. A ramp stops when throughput stops rising
(< 5 % gain) or p99 > 10× the step-1 p99. Recorded per step: ops/s, p50/p95/p99, errors, and server CPU / memory / IOPS per shard.

| ID | Workload | Why |
|---|---|---|
| B1 | Indexed point read, **hot** key set (fits in RAM) | CPU-bound read ceiling |
| B2 | Indexed point read, **cold** random keys over the 463 GB collection | IOPS / RAM-bound; tier RAM differs 4× |
| B3 | Update of ~300 B docs by `_id` | write ceiling; HA synchronous-replication cost |
| B4 | Insert 47 KB docs into a scratch collection (dropped after the step) | write bandwidth; protects storage |
| B5 | Mixed customer-like (FindOne + update, 1 : 1) | realistic headline number |
| C1 | Held connections: open idle authenticated connections in steps of 2,000 until failure or 20,000 | undocumented connection ceiling per tier |
| C2 | New connections/s ramp beyond T4 (300 → 600 → 1,200/s) | handshake capacity per tier |

HA comparison = same config, same steps, HA on vs off: write p50/p99 and ceiling difference.

## S – Availability during scaling and HA changes

During every transition a **continuity probe** runs from 2 VMs: 4 clients each doing a write + read every 100 ms
on a pooled connection, plus one new connection per second. Two client variants:
`retryWrites=false` (the portal connection string) and `retryWrites=true`.
It records every error with its type, the gaps between successes (worst gap = observed downtime), and latency spikes.

Planned order (each scale step doubles as a transition test and avoids redundant HA toggles):

| # | Transition | Covers | Then bench |
|---|---|---|---|
| 1 | M30 → M50, HA off | scale up, no HA | M50 off |
| 2 | enable HA (M50) | HA enable | M50 on |
| 3 | M50 → M60, HA on | scale up, HA | M60 on |
| 4 | M60 → M80, HA on | scale up, HA | M80 on |
| 5 | M80 → M60, HA on | **scale down, HA** | – |
| 6 | disable HA (M60) | HA disable | M60 off |
| 7 | M60 → M80, HA off | scale up, no HA | M80 off + Q suite |
| 8 | M80 → M30, HA off (pause) | **scale down, no HA** | – |

A customer-triggered HA failover isn't exposed as far as we know. I'll check the API once (e.g. a restart or failover
operation) and only use it if it exists; otherwise failover behaviour stays "not covered".

## Q – Query engine vs MongoDB (once, at M80 HA off; Q8 at every tier)

| ID | Check |
|---|---|
| Q1 | Sort on an indexed field + `limit`: is the cost proportional to the matching set (in-memory sort, as documented) rather than the limit? Compare equality + sort, range + sort, and `_id` sort. |
| Q2 | Compound index: prefix use, equality-sort-range order, a non-prefix field |
| Q3 | `$in`, `$or` (index union?), `$ne` / `$nin`, `$exists`, `null` |
| Q4 | `$regex`: anchored prefix vs unanchored vs case-insensitive |
| Q5 | Covered query (projection of indexed fields only): FETCH or not |
| Q6 | Plan choice with two candidate indexes; `hint()` support and effect |
| Q7 | `countDocuments({})`, `estimatedDocumentCount`, `distinct` cost on 463 GB |
| Q8 | Aggregation memory limit per tier (`$group` high cardinality, unindexed `$sort`): threshold, error, `allowDiskUse` |
| Q9 | Cross-node 1 GB per-query data limit: error and message |
| Q10 | Index build on a ~20 GB collection under write load: build time, write-latency impact, unique (blocking) vs non-unique |
| Q11 | Limit behaviour: transaction > 30 s, cursor idle > 10 min, `maxTimeMS` override above 120 s |
| Q12 | Query from any node (multi-shard): enable it and compare latency / plan |

Each check compares the result with documented MongoDB behaviour and states "same" / "different" with evidence
(explain plan + timing).

## Constraints and safeguards

- Storage is ~60 % per shard: B4 writes only into a scratch collection that is dropped after each step. Q10 uses a
  ~20 GB collection that is dropped afterwards. Nothing else grows.
- Same rules as before: `--deadline-kst`, cost-control tags and the tag guard, no secrets, scan hooks.
  Lab values are masked in committed results.
- Results go to `results/` per configuration plus an updated `documentdb-capabilities.md` (sizing table per tier).

## Effort and cost (estimate)

- Code: new `Repro.Bench` project (async ramp, continuity probe, connection ceiling, Q suite) ~½ day before any cluster time.
- Runtime: ~1.5 h of benchmarks per configuration × 6, plus transitions (10–37 min each, ~2.5 h), plus ~2 h for the Q suite.
  That is about **2.5 daytime sessions** with the cluster at M50–M80, plus 0–4 extra D16s_v5 VMs only while a ramp needs them.
