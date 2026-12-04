# Query engine findings: Azure DocumentDB vs MongoDB 8.0 (same data, same vCores)

Running record of query-planner and execution differences found by the capability benchmark
([plan](capability-bench-plan.md), Q suite). Each finding states the evidence and how sure we are. Raw data:
`results/bench/bench-*.json` (`bench.result` events). The interactive report
[compare-documentdb-vs-mongodb.html](../results/compare-documentdb-vs-mongodb.html) has the per-check table.

**Setup (2026-12-03, West US 2):** DocumentDB M50 (8 vCore / 32 GiB), 1 shard, HA off, vs MongoDB Community 8.0
single-node replica set on Standard_D8as_v6 (8 vCPU / 32 GiB), Premium SSD v2 at the VM's uncached limit
(15,200 IOPS / 360 MB/s). Same client code, MongoDB.Driver 3.11.1. Collections: `bench_q` (2 M documents of ~1 KB,
7 indexes), `bench_q14` (same, freshly bulk-loaded), `bench_growth` (1 M → 5 M → 20 M documents of ~2 KB) and
`calc_input_aged` (5.3 M documents of 44–50 KB, ~250 GB).

**How to read the numbers**
- *p50* is the median of 3 executions after `explain`, so the cache is warm. *exec* is `executionTimeMillis` from
  `explain("executionStats")`, usually the first and coldest execution. The two can differ by 10–100×. Both are given
  where it matters.
- DocumentDB's examined counters don't follow MongoDB's semantics (`totalKeysExamined` is often 0 for index range
  walks; it sometimes equals `nReturned`). Compare **plan shape and time**, not counters.
- Single run per check. Treat differences under ~2× in milliseconds as noise.

## Summary

| # | Finding | DocumentDB | MongoDB 8.0 | Confidence |
|---|---|---|---|---|
| F1 | Plans right after a bulk load are unstable | wrong plan for 10–30 min (COLLSCAN on an indexed equality) | stable | **high** (4 queries, 2 collections) |
| F2 | No SORT_MERGE for `$in` + sort | fetches all matches, sorts in memory | merges sorted index streams | high |
| F3 | `$ne` / `$nin` / `$exists` don't use an index | COLLSCAN | IXSCAN | high (plan), low (impact) |
| F4 | Index intersection (`AND` stage) | used | not used | high |
| F5 | Index-walk queries (customer shape) | ~3–7× faster warm; planner picks the better index | slower; planner's choice ~20× slower than the hinted index | medium |
| F6 | `skip` + sort on `_id` | ordered collection scan: 162 ms for skip 10,000 | covered `_id` index: 2.6 ms | high |
| F7 | Unindexed sort | parallel scan + `PARALLEL_SORT_MERGE`, faster | single-threaded sort | medium |
| F8 | Partial index, prefix regex | uses the index (Amazon DocumentDB issues **not** seen) | uses the index | high |
| F9 | Time limit | default 120 s, `maxTimeMS` above it is honoured | no default limit | high |

## F1. Plans right after a bulk load (statistics warm-up)

Reported for Amazon DocumentDB (poor plans after a migration until statistics warm up). **Confirmed on Azure
DocumentDB**, and absent on MongoDB:

| Query | Right after the load | 10–30 min later | MongoDB |
|---|---|---|---|
| exact `ReqId` (unique values), 1 M documents | **COLLSCAN**, 390,078 docs examined, 283 ms | IXSCAN, 1 doc, 1.3 ms | IXSCAN, 0.4 ms, both times |
| `tenant` + `updatedAt` range (two candidate indexes) | **COLLSCAN**, 133,708 docs, 71 ms | index intersection, 4 ms | IXSCAN on one index, 8 ms, both times |
| compound equality + an extra unindexed field | index intersection over 400,001 keys, exec 129 ms | single IXSCAN, 0.9 ms | IXSCAN, 1 ms |
| range + sort on an unindexed field | IXSCAN + fetch of all 2 M docs + sort, 7.6 s exec / 1.8 s p50 | parallel COLLSCAN + sort merge, 0.6 s | COLLSCAN + sort, 1.0 s |

- At 5 M and 20 M documents the exact lookup was already IXSCAN right after loading. The effect is largest on a
  collection that was just created and filled.
- `planCacheClear` is accepted on both, but the plans had already changed before it ran, so it's not shown to be the fix.
- **Guidance:** after a migration or bulk load, expect wrong plans for some minutes. Run `explain` on the key queries
  after load and again ~30 min later. Watch slow-query logs during cut-over, or warm up with representative queries
  before switching traffic.

## F2. `$in` / `$or` + sort: no sort merge

`{tenant: {$in: [t1, t2, t3]}, type: X}` sorted by `createdAt`, limit 20, with index `{tenant, type, createdAt}`:

- **MongoDB** uses `SORT_MERGE` over three index ranges: 20 docs, 0.75 ms.
- **DocumentDB** fetches all 5,999 matches, sorts them in memory and returns 20: 17.7 ms. That is consistent with the
  documented "sorting is done in memory and doesn't push down to the index".

The cost grows with the number of matches, not with the limit. `$or` on the second key field
(`tenant: t7, $or: [{type: A}, {type: B}]`) stayed cheap on DocumentDB (87 docs, 2.4 ms) because the matching set was
small. **Guidance:** for `$in`/`$or` + sort + limit over large match sets, split into one query per value and merge in
the application, or fold the value into an equality prefix.

## F3. Negation and existence predicates

`status: {$ne: S0}`, `status: {$nin: [...]}` and `f: {$exists: true}` (with a partial index on `f`) were **COLLSCAN on
DocumentDB** and IXSCAN on MongoDB. With limit 20 and most documents matching, the cost was tiny on both (≈2 ms). The
risk is a *selective* negation (few matches), where DocumentDB scans the collection. `f == null` was COLLSCAN on both.

## F4. Index intersection

DocumentDB combines two indexes (`AND` stage). Examples: `tenant` + `updatedAt` range (4 ms, vs MongoDB's single
index, 8 ms), and right after loading the compound + extra-field query (400 k keys, slower). MongoDB never chose it.
Not good or bad by itself, but plans differ from what MongoDB users expect, so check them with `explain`.

## F5. Index walks (the customer's query shape) as the collection grows

Range on `ReqId` + an unindexed filter, index `{ReqId: 1}` only. "Right index" = `{ReqId: 1, CreatedAt: 1}`.
Warm p50 after the settle wait:

| Documents | Shape | DocumentDB | MongoDB |
|---|---|---|---|
| 1 M | walk ~1/16 of keys, `{ReqId:1}` | 102 ms | 130 ms |
| 5 M | same | 561 ms | 956 ms |
| 20 M | same | **2.2 s** (first run 21–55 s) | **16 s** (first run > 150 s, cancelled) |
| 20 M | right index, hinted | 208 ms | 1.3 s |
| 20 M | no hint (planner) | 208 ms (chose the right index) | **28 s** |
| 20 M | exact `ReqId` | 1.4 ms | 0.4 ms |

- Cost grows roughly linearly with the walked range on both. Cold first executions are 10–100× slower than warm ones,
  which is how a "sometimes fast, sometimes > 30 s / 120 s" symptom appears.
- MongoDB's planner without a hint was ~20× slower than the hinted right index at 20 M (identical stage chain; cause
  not investigated yet). DocumentDB's planner matched the hinted plan.
- On both systems the real fix is the query shape (exact match) or the right compound index (10–100× faster).

## F6. `skip` + sort on `_id`

`{}` sort `_id` skip 10,000 on `calc_input`: DocumentDB 162 ms p50 (10.3 s cold), using an ordered collection scan.
MongoDB 2.6 ms, a covered `_id` index scan. `{}` sort `_id` limit 20 is cheap on both. **Guidance:** use range
pagination (`_id > lastSeen`) instead of `skip` on DocumentDB.

## F7. Unindexed sort

Range on an unindexed field + sort, limit 20, 2 M documents: DocumentDB parallel collection scan + `PARALLEL_SORT_MERGE`
0.5–0.65 s vs MongoDB single-threaded COLLSCAN + SORT 0.94–0.96 s (once the DocumentDB plan had settled, see F1).

## F8. Not reproduced from the Amazon DocumentDB reports

- **Partial index:** the index `{f, type}` with `partialFilterExpression {f: {$exists: true}}` was used for `f: {$in}`,
  `f: value` and the exact filter. Exact matching with `partialFilterExpression` was **not** required.
- **Prefix regex:** `^DRIVE:/folder-42/` used the index (4 ms). The `$gte`/`$lt` rewrite was a bit faster (2.8 ms) but
  not needed. Unanchored and case-insensitive regex walk the whole index on both: DocumentDB 0.42 s vs MongoDB 0.75 s.
- **Covered queries** work on both (no FETCH stage).

## F9. Time limits

Unbounded collection scans and full `_id` walks on ~250 GB: with a client `maxTimeMS` of 150 s both systems stopped
at 150 s (`MongoExecutionTimeoutException`). So DocumentDB honours `maxTimeMS` above its 120 s default (default
verified in T5). MongoDB has no default limit: without `maxTimeMS` such a query runs until it finishes.

## F10. `count` / `estimatedDocumentCount` are estimates on DocumentDB

On `calc_input_aged` (5,300,000 documents, verified by an aggregation `$group` count on both systems), DocumentDB's
`count` command without a filter, `estimatedDocumentCount` and `collStats.count` returned **4,652,666 (12 % low)**,
answered in ~30 ms from metadata. MongoDB's estimate returns the exact number. The exact aggregation count took
0.3 s on DocumentDB (parallel scan) and didn't finish within 150 s on MongoDB (cold collection scan of ~250 GB).
**Guidance:** don't use `estimatedDocumentCount` for reconciliation after a migration on DocumentDB; use
`countDocuments({})`.

## Open / next

- Q2–Q5, Q7, Q8, Q10, Q11, Q15 (aggregation memory, index build under load, transactions, compatibility list) are
  scheduled for a later session.
- F5: reason for MongoDB's slow unhinted plan (`allPlansExecution`).
- F1: repeat on a larger fresh collection and time how long the wrong plan lasts.
