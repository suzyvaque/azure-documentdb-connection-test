# Results – DocumentDB connection-failure reproduction

> PUBLIC REPO: before committing, replace lab values with `<lab-ip>` / `<lab-cluster>`, and never include customer names, IDs, hosts, private IPs or e-mails. The pre-commit hook blocks known values, but review anyway.

## 1. Environment

| Item | Value |
|---|---|
| Lab config / region | `<wus2 \| krc>` / `<region>` (production: Korea Central) |
| Cluster | M80, 2 shards, HA `<mode>`, 512 GB/shard, server version `<x>` |
| Client VMs | vm-probe D4s_v5; `loadVmCount=<n>` × D16s_v5; Windows Server 2022; .NET `<sdk>` |
| Driver | MongoDB.Driver 3.11.1 |
| Connection string options | `tls=true&authMechanism=SCRAM-SHA-256&retrywrites=false&maxIdleTimeMS=120000` (portal, unchanged) |
| Outbound path | `<NAT Gateway \| default outbound access>`; DocumentDB over private endpoint |
| Paused/resumed between runs? | `<list>` (do not compare T1/T2/T4 across a pause) |
| Logging overhead control | `<RESULT line from T0CTRL>` - or, if not measured: "not measured, expected negligible" + fallback below |

## 2. Runs

| runId | Test | Start (KST) | Duration | Key params | VERDICT (footer) |
|---|---|---|---|---|---|
| `<runId>` | T0 | | | profile=bp | |
| | T1 | | | idle=2,4,5,8,10,15,30,60,120 min, 3 reps, staggered | |
| | T2 | | | dispose=false, slots=176, ports 49152/2000, max 3 h | |
| | T2 | | | dispose=true, slots=176, ports 49152/2000, max 2 h | |
| | T3 | | | checkpoint=30 min, burst=50, target ops `<n>` (day `<k>`) | |
| | T4 | | | idle=30 min and 2 h, rates=50/170/300 | |

## 3. Findings per test

Paste the relevant human-log lines (they are already scrubbed of hosts/IPs/credentials).

### T0 – baseline
- 15-min windows (p50 / p99 / max, slowest phase):
- Failures (phase, exType):

### T1 – idle drop (H2)
- `Idle threshold: ...` line(s):
- bp vs customer:

### T2 – accumulation (H1)
- dispose=false: first failure line, ports %, ESTABLISHED / CLOSE_WAIT trend, live MongoClients:
- dispose=true:

### T3 – collection degradation (H3)
- Checkpoint lines (aged/fresh p99 ratio vs cumulative ops, collStats):

### T4 – Monday-morning burst (H2 + H4)
- `Burst result` lines (achieved vs target, slowest phase, failures):
- T0 on vm-probe during bursts:

### Logging-overhead fallback (only if the control was not measured)

- AMA cost on vm-probe from `Perf` during T0/T1: `\Process(MonAgent*)` CPU % / working set, disk and network bytes (`monitoring/kql/vm-perf.kql`):
- ON-arm T0 stats (n, p50/p95/p99/max per phase):
- Conclusion: "not measured, expected negligible" (reason: ...)

## 4. Hypotheses

| ID | Hypothesis | Verdict (supported / rejected / open) | Evidence (runId + line) |
|---|---|---|---|
| H1 | Connection accumulation (per-task MongoClients not cleaned up) | | |
| H2 | Idle connection drop on the network path | | |
| H3 | Collection degradation + shared-connection cascade | | |
| H4 | TCP/TLS-phase stall before server auth | | |

**Reproduced?** `<yes/no>` – symptom `<MongoConnectionException/EndOfStreamException | 30 s connect timeout>`, failing phase `<DNS | TCP | TLS | hello | SASL | first query | pooled reuse>`.

## 5. Deviations from production

- Region `<...>` instead of Korea Central (subscription region restriction), if applicable.
- Accelerated equivalents instead of long durations: T1 max idle 120 min (no 12 h / 48 h), T2 reduced port range for 3 h / 2 h instead of days, T3 aging to an op-count target over several 6-h days, T4 idles of 30 min / 2 h instead of a weekend. All runs fit one daytime window (`--deadline-kst 23:30`).
- `<NAT / Bastion / other>`.
- Workload is synthetic (ReqId GUIDs, 44–50 KB payloads); customer node count and connection options are parameters, not known values.

## 6. Recommendations

- `<e.g. reuse one MongoClient per process / dispose per-task clients / MaxConnectionIdleTime below the path idle timeout / retry policy>`
