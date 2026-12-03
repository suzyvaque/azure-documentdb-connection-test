"""Writes tests/bench/fixture-bench.json: SYNTHETIC benchmark events (not measurements) for bench_report.py.

    python tests/bench/make_fixture.py
    python scripts/bench_report.py tests/bench/fixture-bench.json -o tests/bench/fixture-report.html

Covers both systems, M40/M50/M60/M80, all three event kinds, one missing metric (mongo H7 at M60), one
client-bound step (docdb H5 cold peak at M80), a 2-run spread > 15 % (mongo H6 insert at M50), a multi-VM step
(H6 update at M80) and null server metrics (M40).
"""
import json
import math
import os
import random
from datetime import datetime, timedelta, timezone

rnd = random.Random(42)
VCORES = {"M40": 4, "M50": 8, "M60": 16, "M80": 32}
INFLIGHT = [64, 128, 256, 512, 1024, 2048]
T0 = datetime(2026, 12, 7, 1, 0, tzinfo=timezone.utc)
clock = [T0]
events = []


def ts(dt):
    return dt.strftime("%Y-%m-%dT%H:%M:%S.000Z")


def add(phase, run_id, vm, extra, dur=120):
    start = clock[0]
    end = start + timedelta(seconds=dur)
    clock[0] = end + timedelta(seconds=10)
    if phase in ("bench.step", "bench.probe"):
        extra = dict(extra, startUtc=ts(start), endUtc=ts(end))
    events.append({"tsUtc": ts(end), "phase": phase, "runId": run_id, "vm": vm, "extra": extra})


def lat(base, load):
    p50 = base * (1 + load * 3)
    return {"avgMs": round(p50 * 1.15, 2), "p50Ms": round(p50, 2), "p95Ms": round(p50 * 2.2, 2),
            "p99Ms": round(p50 * 3.5, 2), "p999Ms": round(p50 * 6.0, 2), "maxMs": round(p50 * 14, 2)}


def step(system, tier, ha, tid, variant, run_no, step_no, inflight, ops_s, base_ms, load, cpu, srv, vm="vm-load-01",
         target=None, errors=0, ebt=None, phases=None, dur=120):
    x = {"system": system, "tier": tier, "ha": ha, "suite": "H", "id": tid, "variant": variant, "test": f"BENCH-{tid}",
         "runNo": run_no, "step": step_no, "inflight": inflight, "targetRate": target, "durationSec": dur,
         "ops": int(ops_s * dur), "opsPerSec": round(ops_s, 1), "errors": errors, "errorsByType": ebt or {},
         "clientCpuPct": cpu, "serverCpuPct": srv[0] if srv else None, "serverMemPct": srv[1] if srv else None,
         "serverIops": srv[2] if srv else None, "phases": phases}
    x.update(lat(base_ms, load))
    add("bench.step", f"SYNTH-{tier}-{ha}-{tid}-r{run_no}", vm, x, dur)


def ramp(system, tier, ha, tid, variant, peak, base_ms, run_no=1, noise=0.0, skew_step=None, skew=1.0,
         cpu_peak=45, vms=1):
    for i, inf in enumerate(INFLIGHT, 1):
        sat = 1 - math.exp(-inf / 300)
        ops = peak * sat * (1 + rnd.uniform(-noise, noise))
        if skew_step == i:
            ops *= skew
        load = inf / 2048
        cpu = round(cpu_peak * (0.4 + 0.6 * sat), 1)
        srv = None if tier == "M40" else (round(35 + 55 * sat, 1), round(60 + 10 * sat, 1), int(ops * 1.3))
        for v in range(vms):
            step(system, tier, ha, tid, variant, run_no, i, inf // vms, ops / vms, base_ms * (1 + v * 0.05), load,
                 cpu, srv, vm=f"vm-load-0{v + 1}")


def suite_h(tier, ha, runs):
    f = VCORES[tier] / 8
    write_cost = {"docdb": 0.75, "mongo": 0.65} if ha == "on" else {"docdb": 1.0, "mongo": 1.0}
    for run_no in range(1, runs + 1):
        noise = 0.03 if run_no == 2 else 0.0
        for s, peak_read, peak_upd, peak_ins, base in (("docdb", 9000, 7000, 1800, 0.9), ("mongo", 11000, 9500, 1740, 0.7)):
            cpu = 78 if (tier == "M80" and s == "docdb") else 45
            ramp(s, tier, ha, "H5", "cold", peak_read * f * (0.97 if ha == "on" else 1), base, run_no, noise, cpu_peak=cpu)
            ramp(s, tier, ha, "H6", "update", peak_upd * f * write_cost[s], base * 1.4, run_no, noise,
                 vms=2 if tier == "M80" else 1)
            skew = 1.25 if (tier == "M50" and ha == "off" and s == "mongo" and run_no == 2) else 1.0
            ramp(s, tier, ha, "H6", "insert", peak_ins * f * write_cost[s], base * 3, run_no, noise, skew_step=6, skew=skew)
            if not (tier == "M60" and s == "mongo"):  # missing metric on purpose
                tasks = (900 if s == "docdb" else 1300) * f * write_cost[s] * (1 + rnd.uniform(-noise, noise))
                step(s, tier, ha, "H7", "task", run_no, 1, 176, tasks, 25 if s == "docdb" else 18, 0.3, 50, (70, 65, 4000))


def suite_m50_extra():
    for s, peak, base in (("docdb", 30000, 0.5), ("mongo", 42000, 0.4)):
        ramp(s, "M50", "off", "H5", "hot", peak, base)
    phases = {"docdb": {"DNS": 0.4, "TCP": 1.1, "TLS": 4.8, "hello": 1.3, "SASL": 9.5, "first query": 1.6},
              "mongo": {"DNS": 0.4, "TCP": 1.0, "TLS": 4.1, "hello": 0.9, "SASL": 6.2, "first query": 1.2}}
    for s, ph in phases.items():
        pd = {k: {"p50Ms": v, "p99Ms": round(v * 2.8, 2), "p999Ms": round(v * 5, 2)} for k, v in ph.items()}
        step(s, "M50", "off", "H1", "newconn", 1, 1, 1, 600 / sum(ph.values()) * 10, sum(ph.values()) / 4, 0.33, 12,
             (20, 55, 300), phases=pd)


def suite_h2(tier, runs):
    f = VCORES[tier] / 8
    for run_no in range(1, runs + 1):
        for s, cap in (("docdb", 700 * f), ("mongo", 1500 * f)):
            for i, target in enumerate([100, 300, 600, 1200, 2400], 1):
                achieved = min(target * 0.99, cap * (1 + rnd.uniform(-0.02, 0.02)))
                errs = 0 if achieved >= target * 0.95 else int((target - achieved) * 3)
                ebt = {"MongoConnectionException": errs} if errs else {}
                step(s, tier, "off", "H2", "newconn", run_no, i, target, achieved, 18 if s == "docdb" else 12,
                     i / 5, 30 + 6 * i, (30 + 12 * i, 58, 800), target=target, errors=errs, ebt=ebt)


def suite_misc_m50():
    for s in ("docdb", "mongo"):
        step(s, "M50", "off", "H4", "burst", 1, 1, 176, 850, 30 if s == "docdb" else 22, 0.2, 35, (40, 60, 2000))
        step(s, "M50", "off", "H8", "neighbour", 1, 1, 512, 5200 if s == "docdb" else 6800, 2, 0.5, 40, (85, 62, 9000))
        for i, inf in enumerate([1, 16, 64, 256], 1):
            ops = (1200 if s == "docdb" else 4200) * min(1, inf / 16)
            step(s, "M50", "off", "H9", "hot-doc", 1, i, inf, ops, 1.5 if s == "docdb" else 0.8, inf / 64, 30, (50, 60, 1500))


def result(system, suite, tid, name, verdict, metrics, plan=None, tier="M50", ha="off"):
    x = {"system": system, "tier": tier, "ha": ha, "suite": suite, "id": tid, "name": name, "verdict": verdict,
         "metrics": metrics}
    if plan:
        x["plan"] = plan
    add("bench.result", f"SYNTH-{tier}-{ha}-{suite}", "vm-load-01", x, dur=30)


def suite_results():
    result("docdb", "Q", "Q16", "growth to timeout", "different",
           {"rows@30s": "5M", "rows@120s": "20M (extrapolated)", "p99Ms@1M": 2100, "p99Ms@5M": 31000, "p99Ms@20M": 118000,
            "indexedP99Ms@20M": 14.2, "exactMatchP99Ms@20M": 3.1}, "SINGLE_SHARD > FETCH > IXSCAN")
    result("mongo", "Q", "Q16", "growth to timeout", "different",
           {"rows@30s": "20M", "rows@120s": "none", "p99Ms@1M": 650, "p99Ms@5M": 7900, "p99Ms@20M": 29500,
            "indexedP99Ms@20M": 9.8, "exactMatchP99Ms@20M": 2.4}, "FETCH > IXSCAN")
    result("docdb", "Q", "Q14", "statistics warm-up", "different", {"planChangedAfter30min": "yes", "p99BeforeMs": 900, "p99AfterMs": 40})
    result("mongo", "Q", "Q14", "statistics warm-up", "different", {"planChangedAfter30min": "no", "p99BeforeMs": 35, "p99AfterMs": 34})
    result("docdb", "Q", "Q1", "sort + limit", "different", {"docsExamined": 250000, "p99Ms": 1800}, "SORT > IXSCAN")
    result("mongo", "Q", "Q1", "sort + limit", "different", {"docsExamined": 20, "p99Ms": 3.2}, "LIMIT > FETCH > IXSCAN")
    result("docdb", "Q", "Q6", "plan choice / hint", "same", {"hintHonoured": "yes", "p99Ms": 12})
    result("mongo", "Q", "Q6", "plan choice / hint", "same", {"hintHonoured": "yes", "p99Ms": 11})
    result("docdb", "Q", "Q15", "aggregation $set", "unsupported", {"error": "CommandNotSupported"})
    result("mongo", "Q", "Q15", "aggregation $set", "supported", {"p99Ms": 4.1})
    result("docdb", "L", "L1", "update churn 60 min", "different", {"storageGrowthPct": 38, "p99DriftPct": 22})
    result("mongo", "L", "L1", "update churn 60 min", "different", {"storageGrowthPct": 9, "p99DriftPct": 6})
    result("docdb", "L", "L3", "compression", "different", {"dataGB": 10, "storageGB": 8.3, "ratioPct": 17})
    result("mongo", "L", "L3", "compression", "different", {"dataGB": 10, "storageGB": 6.4, "ratioPct": 36})
    result("docdb", "M", "M1", "mongodump / mongorestore", "supported", {"GBperHour": 62, "failedOptions": "--oplogReplay"})
    result("mongo", "M", "M1", "mongodump / mongorestore", "n/a", {})
    result("docdb", "M", "M2", "change streams", "supported", {"lagP99Ms": 850})
    result("mongo", "M", "M2", "change streams", "supported", {"lagP99Ms": 120})
    for tier in ("M40", "M50"):
        result("docdb", "A", "A2", "failover", "n/a", {"note": "no customer-triggerable failover"}, tier=tier, ha="on")
        result("mongo", "A", "A2", "failover", "supported", {"stepDownGapMs": 4200, "restartGapMs": 11800}, tier=tier, ha="on")
    result("docdb", "A", "A3", "reads on standby", "unsupported", {}, tier="M50", ha="on")
    result("mongo", "A", "A3", "reads on standby", "supported", {"secondaryP99Ms": 3.4}, tier="M50", ha="on")
    result("docdb", "A", "A4", "read-after-write", "n/a", {"staleReadPct": 0}, tier="M50", ha="on")
    result("mongo", "A", "A4", "read-after-write", "different", {"staleReadPct": 0.8, "secondaryLagP99Ms": 210}, tier="M50", ha="on")


def suite_probes():
    gaps = [("S1 M50->M60 HA off", 8000, 95000), ("S1 M60->M80 HA off", 9500, 110000), ("S2 M80->M40 HA off", 7000, 102000),
            ("S3 enable HA at M40", 0, 0), ("S4 M40->M50 HA on", 6000, 9000), ("S5 M50->M40 HA on", 5500, 8500),
            ("S6 disable HA at M40", 0, 400)]
    for t, gd, gm in gaps:
        for s, g in (("docdb", gd), ("mongo", gm)):
            for rw in (False, True):
                worst = max(150, g * (0.4 if rw else 1.0))
                errs = 0 if worst < 1000 else int(worst / 400)
                add("bench.probe", "SYNTH-probe", "vm-probe" if not rw else "vm-load-02",
                    {"system": s, "transition": t, "retryWrites": rw, "test": "BENCH-S", "durationSec": 1200,
                     "attempts": 48000, "errors": errs, "errorsByType": {"MongoConnectionException": errs} if errs else {},
                     "worstGapMs": round(worst), "gapsOver1s": 1 if worst > 1000 else 0, "gapsOver5s": 1 if worst > 5000 else 0,
                     "p99Ms": 8.5, "maxMs": round(worst + 30), "newConnErrors": errs // 4,
                     "serverCpuPct": None, "serverMemPct": None, "serverIops": None}, dur=1200)


suite_h("M50", "off", 2)
suite_m50_extra()
suite_h2("M50", 2)
suite_misc_m50()
suite_results()
for tier in ("M60", "M80"):
    suite_h(tier, "off", 1)
    suite_h2(tier, 1)
suite_h("M40", "off", 1)
suite_h("M40", "on", 1)
suite_h("M50", "on", 1)
suite_probes()

out = os.path.join(os.path.dirname(os.path.abspath(__file__)), "fixture-bench.json")
with open(out, "w", encoding="utf-8", newline="\n") as f:
    json.dump(events, f, ensure_ascii=False, indent=1)
print(f"Wrote tests/bench/fixture-bench.json: {len(events)} synthetic events")
