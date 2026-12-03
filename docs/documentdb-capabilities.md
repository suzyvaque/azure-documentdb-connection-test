# Azure DocumentDB – capability insights from the connection-test lab

> Perspective: what this lab shows about Azure DocumentDB (vCore) itself, not about the incident.
> Context: the customer's 408 / code 50 failures were traced to a query that **walked the `ReqId` index** (179–11,273
> rows fetched per scan) until the server's 120 s limit cancelled it; they changed the query to an exact `ReqId` lookup.
> The reproduction tests T0–T4 used indexed point reads, so they characterize DocumentDB under *healthy* query patterns;
> T5 measures the cost of the bad shapes and what they do to other traffic.
> Public repo: lab values are `<lab-cluster>` / `<lab-ip>`. Numbers are from one lab, one region (West US 2), two days.

## Setup measured

M80 (32 vCore / 128 GiB per node), 2 shards, HA (ZoneRedundantPreferred), 512 GB Premium SSD per shard, private
endpoint only, MongoDB.Driver 3.11.1 (.NET 8) on Windows D4s_v5 / D16s_v5 clients in the same region.
Data: `calc_input_*` 44–50 KB documents sharded on `{ReqId: hashed}` with index `{ReqId: 1}`; `calc_output_*` ~300 B.

## 1. Connection establishment (T0, T0 control, T2, T4)

| Phase (client view, private endpoint) | p50 | p99 | Notes |
|---|---|---|---|
| DNS (SRV + A, uncached) | ~32 ms | ~56 ms | client-side resolver cost; the driver caches it |
| TCP connect | ~5 ms | ~16 ms | |
| TLS handshake | ~9 ms | ~18 ms | |
| hello | ~1 ms | ~14 ms | |
| SASL (SCRAM-SHA-256) | ~3 ms | ~4–18 ms | server-side auth is cheap |
| First indexed query | ~6 ms | ~42 ms | |
| **Total new connection** | **~62 ms** | **~103 ms** | 280 probes, 0 failures |

- The server is not the bottleneck for connection setup at the rates measured. With ~2,000 connections held open by one
  client VM (T2), server CPU peaked at 24 % and memory stayed at ~30 %.
- **New-connection rate capacity (T4):** 50 / 170 / 300 new full TLS + SCRAM connections per second (from 2 VMs, 60 s per
  level, against fresh and aged collections) were all reached on target. Handshake (TCP+TLS+hello+SASL) p50 stayed flat at
  ~17–20 ms and p99 at ~39–52 ms at every level. **Server CPU peaked at 4.6 %** and memory was unchanged. 4 failures out of
  62,592 were client-side DNS resolver timeouts (uncached SRV lookups), not server errors. 300/s is ~1.8× the customer's
  observed peak (~165/s), with no sign of a server limit; the true ceiling was not reached.
- Pooled connections held idle for 30 min and then reused at burst start: 0 failures.
- No connection-count metric exists in Azure Monitor for the cluster. `MongoRequestDurationMs` counts by
  `Operation` (IsMaster/hello, SaslStart) approximate new connections, and the `VCoreMongoRequests` diagnostic log has
  `ClientIp` / `OperationName` / `DurationMs` / `ErrorCode` per request.

## 2. Idle connections on the private-endpoint path (T1, T1b)

- An idle pooled connection was reused successfully after 2, 4, 5, 8, 10 and 15 min (27/27, 3–40 ms). No silent drop was observed.
- Longer idle times were not reachable through the driver: its defaults retire connections first (`maxIdleTimeMS=120000`
  from the portal connection string, 30 min `MaxConnectionLifeTime`) and reconnect transparently (81/81 OK up to 120 min).
- The portal connection string (`tls=true&authMechanism=SCRAM-SHA-256&retrywrites=false&maxIdleTimeMS=120000`) is a
  sensible default; keep `maxIdleTimeMS` below any network idle timeout you add on the path.

## 3. Throughput and resource headroom (T3, T2)

- One D16s_v5 client with 8 insert + 32 update threads sustained **~42k inserts/min of ~47 KB (~33 MB/s, ~2 GB/min)
  plus ~390k updates/min of ~300 B docs** – ~7,200 write ops/s – for 3 h 50 min with **0 errors**.
- Server side during that load: CPU avg 12 % / max 24.5 % (shard 0) and avg 6.5 % / max 13 % (shard 1); memory flat at
  ~30 %; IOPS avg ~2.6k / max ~8.1k per shard. **The client, not the M80 cluster, was the limit.** That is >3× the
  customer's peak update rate (~125k/min), with most of the cluster capacity unused.
- Shard 0 carries ~2× the CPU of shard 1 under the same hashed workload (it also hosts the unsharded metadata collection
  and coordinates). Keep this in mind when sizing: the busiest shard sets the ceiling.
- **Update-only ceiling (T7):** 2 × D16s_v5, 64 update threads each, ~300 B docs on the aged collection for 20 min:
  **29.0 M updates, ~1.45 M/min (~24k/s), 0 errors** (~12× the customer's peak update rate). Server: shard 0 CPU avg
  28 % / max 57 %, shard 1 avg 14 % / max 28 %, IOPS ~1.1k per shard, memory flat at 29 %. Client CPU was only 13 %, so
  the limit was per-thread round-trip latency (64 synchronous threads per VM), not the cluster; the ceiling was still not
  reached. Again shard 0 does ~2× the work of shard 1.

## 4. Query latency vs collection size (T3)

- Indexed point reads by `ReqId` do **not** degrade with collection growth or churn: from 1.8 GB to 463 GB and 100 M
  write operations, the aged/fresh p99 ratio stayed between 0.78 and 1.34 with no trend, and there were 0 timeouts (408) or exceptions
  (900 reads, each on a new connection; the latency includes connection setup).
- Pure indexed query time on a warm connection: 3–6 ms (T1).

## 5. Query shape vs cost (T5) – the customer's actual root cause

Confirmed root cause (customer backend telemetry): no collection scans. The slow query **used the `ReqId` index but walked
it** (179–11,273 rows fetched per index scan), and the server cancelled it at 120 s (408 / code 50). The fix on 11/23 changed
the query shape to an exact `ReqId` lookup (~1 row per scan), with no index change.

**Server-side time cap: 120 s.** An unbounded collection scan and an unbounded full `_id` index walk on the 463 GB
collection were both ended by the server at **120.0 s / 120.1 s** with `MongoExecutionTimeoutException` ("Operation
exceeded time limit"; the 408 / code 50 seen by the customer). The client does not need `maxTimeMS` to be protected,
but any query shape that cannot finish in 120 s fails *every time*, whatever the client timeouts are.

**Explain by shape** (aged = 9.8 M docs / 463 GB; executionStats):

| Shape | Plan | Docs examined* | Execution |
|---|---|---|---|
| exact `ReqId` (fix shape) | SINGLE_SHARD > FETCH > IXSCAN | 1 | 41 ms (2.6 ms p50 on a warm client) |
| `ReqId` type mismatch (Int32 / UUID binary vs string) | SINGLE_SHARD > IXSCAN | 0 | 32–35 ms, returns nothing |
| `ReqId` prefix range ~1/65536 + unindexed filter | SHARD_MERGE > FETCH > IXSCAN | 10 | 0.29 s |
| `ReqId` prefix range ~1/4096 + unindexed filter | SHARD_MERGE > FETCH > IXSCAN | 90 | 1.0 s (2.3 s p50 measured) |
| `ReqId` prefix range ~1/256 + unindexed filter | SHARD_MERGE > FETCH > IXSCAN | 1,256 | 8.5 s |
| `{}` sort `_id` skip 10,000 | SORT > SHARD_MERGE > FETCH > IXSCAN | 320,032 | 37.5 s |
| unindexed filter + sort `_id` (full index walk) | SORT > SHARD_MERGE > FETCH > IXSCAN | – | **cancelled at 120 s** |
| unindexed filter (collection scan) | SHARD_MERGE > COLLSCAN | – | **cancelled at 120 s** |

\* DocumentDB's explain counters are not directly comparable to MongoDB's (`totalKeysExamined` is reported as 0 for
range walks, and docs examined is lower than the keys in range). Use them to compare shapes, not as exact row counts.

- **Any range or walk on a hashed shard key fans out to every shard** (SHARD_MERGE); only exact matches stay SINGLE_SHARD.
- `skip` + `sort` on a sharded collection is expensive: each shard returns skip+limit rows, so `skip 10000` examined 320k documents.
- A type mismatch on the key (int/UUID vs string) is cheap but silently returns nothing. It is a correctness risk, not a performance one.
- The same 1 GB collection (fresh, 20k docs) was scanned in 0.3 s, so collection scans only become a problem at size.
  On 463 GB the same scan cannot complete inside the 120 s cap.

**Shape before/after on the same data, no index change** (aged, 463 GB):

| Shape | Sequential p50 / p99 | 16 concurrent for 120 s |
|---|---|---|
| prefix walk ~1/4096 (bad shape) | 2,289 / 2,596 ms | **5.8 queries/s**, p50 3.1 s, p99 4.0 s |
| exact `ReqId` (fix) | 4.1 / 23 ms | **4,928 queries/s**, p50 3.3 ms, p99 6.9 ms |

Changing only the query shape gave ~560× lower latency and ~850× more throughput, without an index build.

**Heavy queries vs everyone else** (6 min per phase, K heavy queries kept running in parallel on their own connections,
plus a probe running an indexed `FindOne` every 0.5 s and a new connection every 0.5 s; baseline FindOne p50 5.4 ms /
p99 10.5 ms):

| Load | Heavy queries | Indexed FindOne p50 / p99 / max | Handshake p99 | Server (busiest shard) |
|---|---|---|---|---|
| 1 × collection scan | 0 done, 2 cancelled at 120 s | 5.5 / 12.7 / 153 ms | 51 ms | CPU 5–18 %, IOPS ~15.3k |
| 4 × collection scan | 0 done, 8 cancelled | 5.5 / 17.7 / 178 ms | 32 ms | CPU 46 %, IOPS ~15.3k |
| 16 × collection scan | 0 done, 32 cancelled | 5.6 / **50.2** / 508 ms | 196 ms | CPU **73 %**, IOPS ~15.2k |
| 1 × walk ~1/4096 | 165 done, p50 2.3 s | 5.4 / 47.0 / 54 ms | 39 ms | CPU 7 %, IOPS ~15.5k |
| 4 × walk | 659 done, p50 2.4 s | 5.1 / 40.7 / 55 ms | 70 ms | CPU 11 %, IOPS ~24k (both shards) |
| 16 × walk | 2,149 done, p50 2.9 s, p99 4.0 s | 5.5 / 20.8 / 27 ms | 48 ms | CPU 10–11 %, IOPS ~24k (both shards) |

- **Neighbours stay healthy.** Indexed reads and new connections never failed and their median never moved, even with
  16 collection scans that the server kept cancelling. Only the tail grew: FindOne p99 ~5× and handshake p99 ~4× at
  16 scans. The walk phases' p99 (21–47 ms) is in the noise of a 720-sample run (max ≤ 55 ms).
- **Collection scans are I/O-bound.** IOPS stayed flat at ~15.3k on the shard doing the scan from 1 to 16 scans (the
  disk's ceiling), while CPU rose to 73 %. More concurrent scans don't finish faster; they queue for the same disk and all
  hit the 120 s cap. Only shard 001 showed load during the collection-scan phases (we didn't investigate why). Size the
  busiest shard, not the average.
- **Index walks degrade gracefully, but cost a lot.** 16 concurrent walks still finished (p50 2.3 → 2.9 s) at ~6 queries/s
  using ~24k IOPS on *every* shard; the exact lookup served ~850× more queries per second (table above).
- The server's 120 s cap works as a safety valve: it bounds how long any bad query holds resources, but the application
  sees a hard failure (408 / code 50) on every slow-shape call.

**Client-side insight from the first (invalid) T5 run.** Our first concurrency run gave every heavy worker identical
client settings. With MongoDB.Driver 3.11.1 those clients share one cached cluster, and with `maxPoolSize=1` all 16
"concurrent" queries serialized on one connection. Other tasks then failed after 120 s with *"Timed out waiting for a
connection"* while the server was nearly idle. In an application, a slow query shape on a small pool blocks every
other operation in the process: one slow shape plus a small pool can look like a connection or database outage.

**Recommendations**
- Query by exact shard key / index key wherever possible; treat any range, prefix or `$regex` on a hashed shard key as a
  fan-out walk.
- Avoid `skip` + `sort` pagination on large sharded collections; use range-based pagination on an indexed key.
- Check key *types* in filters (string vs Int32 / UUID binary); mismatches return nothing without an error.
- Assume a hard 120 s server limit and set `maxTimeMS` lower for user-facing paths so the failure is controlled.
- Use `explain("executionStats")` to compare shapes (SINGLE_SHARD vs SHARD_MERGE, COLLSCAN), not to count rows exactly.
## 6. Operations (observed while running the lab)

| Operation | Observed | Notes |
|---|---|---|
| Deploy M80 2-shard HA + PE | ~15 min (whole template) | API `2026-09-01`; `serverVersion` must be omitted (not null) to get the latest |
| Disable HA | ~4–5 min | online |
| Scale down M80 → M30 | ~12–15 min | burstable tiers (M10/M20/M25) are rejected from M80 |
| Scale up M30 → M80 | ~10 min | |
| Enable HA (ZoneRedundantPreferred) | ~15–37 min | the slowest step of a resume |
| Shard count / storage size | cannot be reduced | pausing lowers compute only |
| Index build `{ReqId:1}` on an empty sharded collection | ~1 s | |
| `shardCollection` (hashed) | ~0.4 s on an empty collection | |

- Pause/resume (HA off + lowest tier + VMs deallocated) is a practical cost lever for test clusters. Each resume rescales
  the cluster, so results are not comparable across a pause.
- Private connectivity works end to end with only the `privatelink.mongocluster.cosmos.azure.com` zone. The global SRV
  name resolves to the private endpoint, and SRV gives one target on port 10260.

## 7. Client-side behaviour that matters for DocumentDB users

- **MongoDB.Driver 3.11.1: `MongoClient.Dispose()` does not close connections.** Clients with *identical* settings share
  one cached cluster, so a client per task is harmless (470k tasks, ~114 sockets). Clients with *differing* settings
  (per-client event subscriber, `ClusterConfigurator`, logger, application name, credential) each keep their own
  cluster and sockets until process exit. On a busy client that exhausts ephemeral ports within minutes and surfaces as
  `MongoConnectionException`/`SocketException` or 30 s connect timeouts – errors that look like a database problem but
  never reach the server. Recommendation: one `MongoClient` per process.
- Client-side monitoring (`\TCPv4\Connections Established`, ephemeral port use) is needed in addition to server metrics.

**Query engine vs MongoDB 8.0 (same data, same vCores):** see [query-engine-findings.md](query-engine-findings.md). Highlights: plans can be wrong for 10–30 min after a bulk load (a COLLSCAN on an indexed equality); no sort merge for `` + sort; ``/``/`` don't use indexes; `skip` + sort on `_id` is ~60× slower than MongoDB; index-walk queries were faster than MongoDB once warm.

## 8. Not covered

- HA failover behaviour (no customer-triggerable failover was used), cross-region replicas, Entra ID auth.
- Korea Central specifically (lab ran in West US 2); the write ceiling of the cluster itself (T3/T7 reached ~7.2k mixed
  writes/s and ~24k updates/s at ≤ 57 % CPU on the busiest shard; the client threads were the limit, not the cluster).
