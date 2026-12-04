#!/usr/bin/env python3
"""Head-to-head HTML report: Azure DocumentDB vs MongoDB 8.0 (self-managed) on the same vCores.

Input: one or more JSON files written by scripts/bench-export.ps1 (array of {tsUtc, phase, runId, vm, extra}
with phase bench.step / bench.result / bench.probe). Output: one self-contained static HTML file (only Chart.js 4
from a CDN). Standard library only.

    python scripts/bench_report.py results/bench/*.json -o results/compare-documentdb-vs-mongodb.html
"""
import argparse
import glob
import html
import json
import os
import re
import sys
from collections import defaultdict
from datetime import datetime, timezone

SYSTEMS = ("docdb", "mongo")
SYS_LABEL = {"docdb": "Azure DocumentDB", "mongo": "MongoDB 8.0"}
TIER_ORDER = ["M40", "M50", "M60", "M80"]
DRIVER = "MongoDB.Driver 3.11.1"
CLIENT_BOUND_CPU = 70.0
SPREAD_FLAG_PCT = 15.0
NO_DIFF_PCT = 5.0
HEADLINE = [("H5", "cold", "H5 FindOne · cold keys"), ("H5", "hot", "H5 FindOne · hot keys"),
            ("H6", "update", "H6 update ~300 B"), ("H6", "insert", "H6 insert 47 KB"), ("H7", "task", "H7 customer task")]
RAMP_CHARTS = [("H5", "cold"), ("H5", "hot"), ("H6", "update"), ("H6", "insert")]
A1_TESTS = [("H5", "cold"), ("H6", "update"), ("H6", "insert"), ("H7", "task")]
H1_PHASES = ["DNS", "TCP", "TLS", "hello", "SASL", "first query"]
NUM_FIELDS = ["inflight", "targetRate", "durationSec", "ops", "opsPerSec", "avgMs", "p50Ms", "p95Ms", "p99Ms",
              "p999Ms", "maxMs", "clientCpuPct", "serverCpuPct", "serverMemPct", "serverIops", "calcMsPerTask",
              "dbMsPerTaskAvg"]
# errorsByType keys that are raised by the load client itself (not by the server).
CLIENT_ERR_SUBSTR = ("MongoWaitQueueFullException", "SocketException:AddressAlreadyInUse",
                     "SocketException:NoBufferSpaceAvailable", "TimeoutException:checkout")
SKIPPED_BOUND_PCT = 1.0
H7_DEFAULT_CALC_MS = 400.0
H7_CAP_LABEL = "capped by the simulated calculation (2 × calc per task)"
ANNOTATIONS_FILE = "annotations.json"
PCT_FIELDS = ["p50Ms", "p95Ms", "p99Ms", "p999Ms", "maxMs"]
MAX_FIELDS = ["clientCpuPct", "serverCpuPct", "serverMemPct", "serverIops"]

# Defensive scrub (the exporter already scrubs): same rules as scripts/bench-export.ps1.
SCRUB_RX = [
    re.compile(r"mongodb(\+srv)?://", re.I),
    re.compile(r"[a-z0-9-]+\.(global\.)?mongocluster\.cosmos\.azure\.com", re.I),
    re.compile(r"\.(cosmos|azure|windows|cloudapp|azurewebsites|vault|core)\.(com|net)\b", re.I),
    re.compile(r"\b[a-z0-9-]+(\.[a-z0-9-]+)*\.(com|net|org|io|internal|local|lan|corp|cloud)(?![.\w-])"),
    re.compile(r"\b(\d{1,3}\.){3}\d{1,3}\b"),
    re.compile(r"\b([0-9a-f]{1,4}:){7}[0-9a-f]{1,4}\b|\b[0-9a-f]{1,4}::[0-9a-f]{1,4}\b", re.I),
    re.compile(r"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", re.I),
    re.compile(r"(password|pwd|accountkey|sharedaccesssignature|sig)\s*=", re.I),
    re.compile(r"/subscriptions/|/resourcegroups/", re.I),
]
SENSITIVE_KEY_RX = re.compile(r"^(host|hosts|hostname|hostnames|server|servers|ip|ips|ipaddress|address|addresses|endpoint|"
                              r"endpoints|fqdn|uri|url|connectionstring|connstr|resourceid|subscriptionid|tenantid|"
                              r"clustername|resourcegroup)$", re.I)
_DROP = object()


class Scrubber:
    def __init__(self):
        self.dropped = 0

    @staticmethod
    def sensitive(text):
        return bool(text) and any(rx.search(text) for rx in SCRUB_RX)

    def clean(self, value, key=None):
        if key is not None and (SENSITIVE_KEY_RX.match(key) or self.sensitive(key)):
            return _DROP
        if isinstance(value, str):
            return _DROP if self.sensitive(value) else value
        if isinstance(value, dict):
            out = {}
            for k, v in value.items():
                r = self.clean(v, str(k))
                if r is _DROP:
                    self.dropped += 1
                else:
                    out[k] = r
            return out
        if isinstance(value, list):
            out = []
            for v in value:
                r = self.clean(v)
                if r is _DROP:
                    self.dropped += 1
                else:
                    out.append(r)
            return out
        return value


# ------------------------------------------------------------------ helpers
def num(x):
    if isinstance(x, bool) or not isinstance(x, (int, float)):
        return None
    return float(x)


def mean(values):
    vals = [v for v in values if v is not None]
    return sum(vals) / len(vals) if vals else None


def fmt_int(v):
    return "—" if v is None else f"{v:,.0f}"


def fmt_ms(v):
    if v is None:
        return "—"
    if v < 10:
        return f"{v:.2f}"
    if v < 100:
        return f"{v:.1f}"
    return f"{v:,.0f}"


def fmt_num(v):
    if v is None:
        return "—"
    if isinstance(v, str):
        return v
    if float(v).is_integer():
        return f"{v:,.0f}"
    return f"{v:,.2f}"


def fmt_pct(v):
    return "—" if v is None else f"{v:.0f} %"


def test_sort_key(test_id, variant=""):
    m = re.match(r"([A-Za-z]+)(\d+)", test_id or "")
    return (m.group(1), int(m.group(2)), variant or "") if m else (test_id or "", 0, variant or "")


def tier_sort_key(t):
    return (TIER_ORDER.index(t) if t in TIER_ORDER else 99, t)


def esc(s):
    return html.escape("" if s is None else str(s), quote=True)


def is_client_error(key):
    k = str(key)
    return (k.startswith("skipped:") or k == "TCP:SocketException" or k.endswith(":TCP:SocketException")
            or k.startswith("DNS:") or any(s in k for s in CLIENT_ERR_SUBSTR))


def split_errors(total, by_type):
    """(client-side, server-side) error counts. Server-side = total minus the client-side errorsByType keys."""
    by_type = by_type or {}
    client = sum(num(v) or 0 for k, v in by_type.items() if is_client_error(k))
    if num(total) is None:
        server = sum(num(v) or 0 for k, v in by_type.items() if not is_client_error(k))
    else:
        server = max(num(total) - client, 0)
    return client, server


def fmt_errs(client, server):
    return f"client {fmt_int(client)} · server {fmt_int(server)}"


def parse_ts(s):
    if not isinstance(s, str) or len(s) < 19:
        return None
    try:
        return datetime.strptime(s[:19].replace(" ", "T"), "%Y-%m-%dT%H:%M:%S")
    except ValueError:
        return None


# ------------------------------------------------------------------ loading
def event_key(e):
    x = e.get("extra") or {}
    return (e.get("tsUtc"), e.get("phase"), e.get("runId"), e.get("vm"), str(x.get("step")), str(x.get("name")),
            str(x.get("id")), str(x.get("system")), str(x.get("transition")))


def load_events(patterns, scrubber):
    paths = []
    for p in patterns:
        hits = sorted(glob.glob(p))
        paths.extend(h for h in (hits if hits else [p]) if os.path.basename(h).lower() != ANNOTATIONS_FILE)
    events, sources, seen, dupes = [], [], set(), 0
    for path in paths:
        with open(path, encoding="utf-8-sig") as f:
            data = json.load(f)
        if isinstance(data, dict):
            data = data.get("events", [])
        sources.append(os.path.basename(path))
        for e in data:
            if not isinstance(e, dict) or e.get("phase") not in ("bench.step", "bench.result", "bench.probe"):
                continue
            extra = e.get("extra")
            if not isinstance(extra, dict):
                continue
            # Daily exports overlap (a later export can contain the earlier day): keep each event once.
            k = event_key(e)
            if k in seen:
                dupes += 1
                continue
            seen.add(k)
            ev = scrubber.clean({"tsUtc": e.get("tsUtc"), "phase": e["phase"], "runId": e.get("runId"),
                                 "vm": e.get("vm"), "extra": extra})
            if isinstance(ev.get("extra"), dict):
                events.append(ev)
    return events, sources, dupes


def load_annotations(path, scrubber):
    """Optional hand-written notes: [{system, tier, id, variant, runNo?, before?, note, excludeFromRatio}]."""
    if not path or not os.path.isfile(path):
        return []
    with open(path, encoding="utf-8-sig") as f:
        data = json.load(f)
    if isinstance(data, dict):
        data = data.get("annotations", [])
    out = []
    for a in data if isinstance(data, list) else []:
        if not isinstance(a, dict):
            continue
        a = scrubber.clean(a)
        out.append({"system": a.get("system") or "*", "tier": a.get("tier"), "id": a.get("id"),
                    "variant": a.get("variant"), "runNo": a.get("runNo"), "before": a.get("before"),
                    "beforeTs": parse_ts(a.get("before")), "note": a.get("note") or "",
                    "excludeFromRatio": a.get("excludeFromRatio") is True, "events": 0, "keys": set()})
    return out


def annotation_matches(a, e):
    x = e["extra"]
    if a["system"] not in ("*", None) and a["system"] != x.get("system"):
        return False
    for f in ("tier", "id", "variant"):
        if a[f] not in (None, "*") and a[f] != (x.get(f) or ""):
            return False
    if a["runNo"] is not None and a["runNo"] != x.get("runNo"):
        return False
    if a["before"]:
        ts = parse_ts(e.get("tsUtc"))
        if a["beforeTs"] is None or ts is None or not ts < a["beforeTs"]:
            return False
    return True


def annotate(events, annotations):
    """Marks step events with matching annotations / calibration (runNo 0); returns ({key: [annotation index]},
    {key: [calibration event count, total event count]})."""
    by_key = defaultdict(list)
    calib = defaultdict(lambda: [0, 0])
    for e in events:
        if e["phase"] != "bench.step":
            continue
        e["_ann"] = [i for i, a in enumerate(annotations) if annotation_matches(a, e)]
        e["_calibration"] = e["extra"].get("runNo") == 0 and not isinstance(e["extra"].get("runNo"), bool)
        e["_excluded"] = e["_calibration"] or any(annotations[i]["excludeFromRatio"] for i in e["_ann"])
        k = ramp_key(e["extra"])
        calib[k][1] += 1
        if e["_calibration"]:
            calib[k][0] += 1
        for i in e["_ann"]:
            annotations[i]["events"] += 1
            annotations[i]["keys"].add(k)
            if i not in by_key[k]:
                by_key[k].append(i)
    return by_key, {k: v for k, v in calib.items() if v[0]}


# ------------------------------------------------------------------ ramp steps
def combine_vms(items):
    """Several load VMs in one run at the same step: totals are summed, percentiles use the worst VM."""
    base = {k: num(items[0].get(k)) for k in NUM_FIELDS}
    ebt = defaultdict(float)
    for x in items:
        for k, v in (x.get("errorsByType") or {}).items():
            if num(v) is not None:
                ebt[k] += v
    base["errors"] = sum(num(x.get("errors")) or 0 for x in items)
    base["errorsByType"] = dict(ebt)
    base["phases"] = items[0].get("phases") if isinstance(items[0].get("phases"), dict) else None
    base["vms"] = len(items)
    base["clientBoundFlag"] = any(x.get("clientBound") is True for x in items)
    if len(items) == 1:
        return base
    for k in ("ops", "opsPerSec", "inflight", "targetRate"):
        vals = [num(x.get(k)) for x in items]
        base[k] = sum(v for v in vals if v is not None) if any(v is not None for v in vals) else None
    for k in ("avgMs", "dbMsPerTaskAvg"):
        ops = [(num(x.get("ops")) or 0, num(x.get(k))) for x in items]
        total = sum(o for o, a in ops if a is not None)
        base[k] = sum(o * a for o, a in ops if a is not None) / total if total else mean(a for _, a in ops)
    for k in PCT_FIELDS + MAX_FIELDS:
        vals = [num(x.get(k)) for x in items if num(x.get(k)) is not None]
        base[k] = max(vals) if vals else None
    return base


def merge_runs(step_no, runs):
    row = {"step": step_no, "runs": len(runs)}
    for k in NUM_FIELDS:
        row[k] = mean(r.get(k) for r in runs)
    row["clientCpuPct"] = max((r["clientCpuPct"] for r in runs if r.get("clientCpuPct") is not None), default=None)
    row["errors"] = sum(r["errors"] for r in runs)
    ebt = defaultdict(float)
    for r in runs:
        for k, v in r["errorsByType"].items():
            ebt[k] += v
    row["errorsByType"] = dict(ebt)
    row["vms"] = max(r["vms"] for r in runs)
    phases = {}
    for r in runs:
        for name, p in (r.get("phases") or {}).items():
            if isinstance(p, dict):
                phases.setdefault(name, []).append(p)
    row["phases"] = {n: {k: mean(num(p.get(k)) for p in ps) for k in ("p50Ms", "p99Ms", "p999Ms")}
                     for n, ps in phases.items()} or None
    ops = [r["opsPerSec"] for r in runs if r.get("opsPerSec") is not None]
    row["spreadPct"] = row["diffPct"] = None
    row["spreadFlag"] = False
    if len(ops) >= 2 and min(ops) > 0:
        m = sum(ops) / len(ops)
        row["spreadPct"] = (max(ops) - min(ops)) / 2 / m * 100
        row["diffPct"] = (max(ops) - min(ops)) / min(ops) * 100
        row["spreadFlag"] = row["diffPct"] > SPREAD_FLAG_PCT
    row["errClient"], row["errServer"] = split_errors(row["errors"], row["errorsByType"])
    reasons = []
    if row["clientCpuPct"] is not None and row["clientCpuPct"] > CLIENT_BOUND_CPU:
        reasons.append(f"client CPU > {CLIENT_BOUND_CPU:.0f} % ({row['clientCpuPct']:.0f} %)")
    if any(r.get("clientBoundFlag") for r in runs):
        reasons.append("clientBound flag")
    skipped = sum(v for k, v in row["errorsByType"].items() if str(k).startswith("skipped:"))
    attempted = sum(num(r.get("ops")) or 0 for r in runs) + row["errors"]
    if skipped and attempted > 0 and skipped / attempted * 100 > SKIPPED_BOUND_PCT:
        reasons.append(f"skipped > {SKIPPED_BOUND_PCT:.0f} % of attempts ({skipped / attempted * 100:.1f} %)")
    client_types = sorted(k for k, v in row["errorsByType"].items()
                          if v and is_client_error(k) and not str(k).startswith("skipped:"))
    if client_types:
        reasons.append("client-side errors (" + ", ".join(client_types) + ")")
    row["cbReasons"] = reasons
    row["clientBound"] = bool(reasons)
    return row


def ramp_key(x):
    return (x.get("tier"), x.get("ha") or "off", x.get("system"), x.get("id"), x.get("variant") or "")


def aggregate_steps(events, include=None):
    """include: optional predicate on the event (e.g. drop annotation-excluded events)."""
    steps = [e for e in events if e["phase"] == "bench.step" and (include is None or include(e))
             and e["extra"].get("system") in SYSTEMS and e["extra"].get("tier") and e["extra"].get("id")]
    # Several load VMs of one run share runNo but each logs its own runId; a repeated invocation with the same runNo
    # on the same VM is a separate run. Pair the k-th invocation of each VM into run (runNo, k).
    first_ts = defaultdict(dict)
    for e in steps:
        x = e["extra"]
        if x.get("runNo") is None:
            continue
        d = first_ts[(ramp_key(x), x["runNo"], e.get("vm"))]
        rid, ts = e.get("runId"), e.get("tsUtc") or ""
        d[rid] = min(d.get(rid, ts), ts)
    ordinal = {}
    for k, d in first_ts.items():
        for i, rid in enumerate(sorted(d, key=lambda r: (d[r], str(r)))):
            ordinal[k + (rid,)] = i
    groups = defaultdict(lambda: defaultdict(lambda: defaultdict(list)))
    for e in steps:
        x = e["extra"]
        key = ramp_key(x)
        if x.get("runNo") is not None:
            run = (x["runNo"], ordinal.get((key, x["runNo"], e.get("vm"), e.get("runId")), 0))
        else:
            run = (e.get("runId"), 0)
        groups[key][x.get("step")][run].append(x)
    ramps = {}
    for key, steps_ in groups.items():
        rows = [merge_runs(s, [combine_vms(items) for items in runs.values()]) for s, runs in steps_.items()]
        rows.sort(key=lambda r: (r["step"] if isinstance(r["step"], (int, float)) else 0, r.get("inflight") or 0))
        ramps[key] = rows
    return ramps


def peak(rows):
    rows = [r for r in rows or [] if r.get("opsPerSec") is not None]
    return max(rows, key=lambda r: r["opsPerSec"]) if rows else None


def eligible(rows):
    return [r for r in rows or [] if not r.get("clientBound")]


def find_key(ramps, tier, ha, system, test_id, variant=None):
    if variant is not None:
        k = (tier, ha, system, test_id, variant)
        return k if k in ramps else None
    keys = sorted(k for k in ramps if k[:4] == (tier, ha, system, test_id))
    return keys[0] if keys else None


def find_rows(ramps, tier, ha, system, test_id, variant=None):
    k = find_key(ramps, tier, ha, system, test_id, variant)
    return ramps[k] if k else None


def h2_sustained(rows):
    """Highest step that reached >= 95 % of the target rate with <= 1 % errors."""
    best = None
    for r in rows or []:
        t, a = r.get("targetRate"), r.get("opsPerSec")
        if t is None or a is None or t <= 0:
            continue
        err_rate = r["errors"] / max(r.get("ops") or 0, 1)
        if a >= 0.95 * t and err_rate <= 0.01 and (best is None or t > best["targetRate"]):
            best = r
    return best


# ------------------------------------------------------------------ comparison
def compare(values, better, why=None):
    """values: {system: number|None}. Ratio is always winner / loser (or loser / winner for lower-is-better)."""
    a, b = values.get("docdb"), values.get("mongo")
    if a is None or b is None:
        return {"text": f"비교 불가 ({why or '한쪽 값 없음'})", "winner": None, "ratio": None}
    hi, lo = max(a, b), min(a, b)
    if lo <= 0:
        if hi <= 0:
            return {"text": "차이 없음", "winner": None, "ratio": None}
        winner = ("docdb" if a > b else "mongo") if better == "higher" else ("docdb" if a < b else "mongo")
        return {"text": f"{SYS_LABEL[winner]} 우세", "winner": winner, "ratio": None}
    if (hi - lo) / lo * 100 < NO_DIFF_PCT:
        return {"text": "차이 없음 (< 5 %)", "winner": None, "ratio": round(hi / lo, 2)}
    ratio = hi / lo
    if better == "higher":
        winner = "docdb" if a > b else "mongo"
        word = "더 높음"
    else:
        winner = "docdb" if a < b else "mongo"
        word = "더 낮음"
    return {"text": f"{SYS_LABEL[winner]} {ratio:.1f}× {word}", "winner": winner, "ratio": round(ratio, 2)}


def badges(row, state="ok"):
    out = []
    if state == "excluded":
        out.append({"t": "excluded", "c": "bad", "h": "annotation excludeFromRatio: 비율 · 차트에서 제외"})
    if state == "calibration":
        out.append({"t": "calibration", "c": "soft", "h": "runNo 0 = client calibration run: 비율 · 차트에서 제외"})
    if row is None:
        return out
    if row.get("clientBound"):
        out.append({"t": "client-bound", "c": "warn", "h": "; ".join(row.get("cbReasons") or [])})
    if row.get("spreadPct") is not None:
        txt = f"±{row['spreadPct']:.0f} % ({row['runs']} runs)"
        if row["spreadFlag"]:
            txt += f" · run 차이 {row['diffPct']:.0f} % > {SPREAD_FLAG_PCT:.0f} %"
        out.append({"t": txt, "c": "flag" if row["spreadFlag"] else "soft"})
    if row.get("errors"):
        out.append({"t": "errors " + fmt_errs(row["errClient"], row["errServer"]),
                    "c": "warn" if row["errServer"] else "soft"})
    return out


def tier_ha(ramps, tier):
    has = {k[1] for k in ramps if k[0] == tier}
    return "off" if "off" in has or not has else sorted(has)[0]


def first_row(rows):
    return rows[0] if rows else None


def pick(ctx, tier, ha, system, test_id, variant, chooser):
    """Representative step for one system. Annotation-excluded and client-bound steps never decide a winner.

    state: ok | none | excluded (all steps excluded by an annotation) | client-bound (every step client-bound) |
    nostep (chooser found nothing, e.g. no sustained H2 step). 'shown' is the row to display (may be ineligible)."""
    key = find_key(ctx["all"], tier, ha, system, test_id, variant)
    if key is None:
        return {"state": "none", "row": None, "shown": None, "key": None}
    rows = ctx["incl"].get(key)
    if not rows:
        c = ctx["calib"].get(key)
        state = "calibration" if c and c[0] == c[1] else "excluded"
        return {"state": state, "row": None, "shown": chooser(ctx["all"][key]) or peak(ctx["all"][key]),
                "key": key}
    elig = eligible(rows)
    r = chooser(elig)
    if r:
        return {"state": "ok", "row": r, "shown": r, "key": key}
    if not elig:
        return {"state": "client-bound", "row": None, "shown": chooser(rows) or peak(rows), "key": key}
    return {"state": "nostep", "row": None, "shown": None, "key": key}


def cmp_why(picks):
    states = {p["state"] for p in picks.values()}
    if "excluded" in states:
        return "excluded"
    if "calibration" in states:
        return "calibration"
    if "client-bound" in states:
        return "client-bound"
    return None


def notes_for(ctx, key):
    anns = ctx["annotations"]
    return [{"t": anns[i]["note"], "x": anns[i]["excludeFromRatio"]} for i in ctx["annByKey"].get(key, [])]


def state_sub(p, shown_txt):
    if p["state"] == "none":
        return "데이터 없음"
    if p["state"] == "excluded":
        return "excluded (annotation)" + (f" · {shown_txt}" if shown_txt else "")
    if p["state"] == "calibration":
        return "calibration (runNo 0)" + (f" · {shown_txt}" if shown_txt else "")
    if p["state"] == "client-bound":
        return "client-bound: 모든 단계" + (f" · {shown_txt}" if shown_txt else "")
    if p["state"] == "nostep":
        return "유지된 단계 없음"
    return shown_txt


def h7_metrics(r):
    ph = ((r.get("phases") or {}).get("findOne") or {}) if r else {}
    calc = (r.get("calcMsPerTask") if r else None) or H7_DEFAULT_CALC_MS
    inflight = r.get("inflight") if r else None
    return {"p50": num(ph.get("p50Ms")), "p99": num(ph.get("p99Ms")), "p999": num(ph.get("p999Ms")),
            "db": r.get("dbMsPerTaskAvg") if r else None, "calc": calc,
            "cap": inflight * 1000.0 / calc if inflight and calc else None}


def h7_cap_text(m):
    cap = f" ≤ {fmt_int(m['cap'])}/s" if m.get("cap") is not None else ""
    return f"{H7_CAP_LABEL}: calc {fmt_int(m['calc'])} ms/task{cap}"


def h7_card(ctx, tier, ha):
    picks = {s: pick(ctx, tier, ha, s, "H7", "task", peak) for s in SYSTEMS}
    if all(p["state"] == "none" for p in picks.values()):
        return None
    m = {s: h7_metrics(picks[s]["row"]) for s in SYSTEMS}
    use_p99 = all(m[s]["p99"] is not None for s in SYSTEMS)
    use_db = not use_p99 and all(m[s]["db"] is not None for s in SYSTEMS)
    field = "p99" if use_p99 or not use_db else "db"
    cells = {}
    for s in SYSTEMS:
        p = picks[s]
        r = p["row"] or p["shown"]
        mm = h7_metrics(r)
        shown = "" if not r else (f"findOne p50 {fmt_ms(mm['p50'])} / p99 {fmt_ms(mm['p99'])} ms · "
                                  f"DB ms/task {fmt_ms(mm['db'])} · {fmt_int(r.get('opsPerSec'))} tasks/s "
                                  f"({h7_cap_text(mm)})")
        val = m[s][field]
        cells[s] = {"value": fmt_ms(val), "unit": "ms" if val is not None else "", "sub": state_sub(p, shown),
                    "badges": badges(r, p["state"]), "notes": notes_for(ctx, p["key"])}
    metric = ("findOne phase p99 (lower is better)" if field == "p99" else "DB ms per task, avg (lower is better)")
    why = cmp_why(picks) or ("단계별 지연 기록 없음" if all(picks[s]["row"] for s in SYSTEMS) else None)
    return {"title": "H7 customer task", "metric": metric + " · tasks/s는 승자 판정에 쓰지 않음", "cells": cells,
            "cmp": compare({s: m[s][field] for s in SYSTEMS}, "lower", why),
            "note": f"tasks/s {H7_CAP_LABEL}: DB 단계 지연을 비교"}


def build_tier_view(ctx, tier):
    ramps, ramps_all = ctx["incl"], ctx["all"]
    ha = tier_ha(ramps_all, tier)
    cards = []
    for tid, var, title in HEADLINE:
        if tid == "H7":
            c = h7_card(ctx, tier, ha)
            if c:
                cards.append(c)
            continue
        picks = {s: pick(ctx, tier, ha, s, tid, var, peak) for s in SYSTEMS}
        if all(p["state"] == "none" for p in picks.values()) and var == "hot":
            continue
        cells, vals = {}, {}
        for s in SYSTEMS:
            p = picks[s]
            r = p["row"]
            vals[s] = r["opsPerSec"] if r else None
            sh = r or p["shown"]
            shown = "" if not sh else (f"p99 {fmt_ms(sh.get('p99Ms'))} ms · in-flight {fmt_int(sh.get('inflight'))}"
                                       + ("" if r else f" · peak {fmt_int(sh.get('opsPerSec'))} ops/s"))
            cells[s] = {"value": fmt_int(vals[s]), "unit": "ops/s" if r else "", "sub": state_sub(p, shown),
                        "badges": badges(sh, p["state"]), "notes": notes_for(ctx, p["key"])}
        cards.append({"title": title, "metric": "peak throughput (client-bound 단계 제외)", "cells": cells,
                      "cmp": compare(vals, "higher", cmp_why(picks))})
    # H1: new-connection handshake p99 (lower is better)
    picks = {s: pick(ctx, tier, ha, s, "H1", None, first_row) for s in SYSTEMS}
    if any(p["state"] != "none" for p in picks.values()):
        cells, vals = {}, {}
        for s in SYSTEMS:
            p = picks[s]
            r, sh = p["row"], p["row"] or p["shown"]
            vals[s] = r.get("p99Ms") if r else None
            shown = f"p50 {fmt_ms(sh.get('p50Ms'))} ms · p99.9 {fmt_ms(sh.get('p999Ms'))} ms" if sh else ""
            cells[s] = {"value": fmt_ms(vals[s]), "unit": "ms" if vals[s] is not None else "",
                        "sub": state_sub(p, shown), "badges": badges(sh, p["state"]), "notes": notes_for(ctx, p["key"])}
        cards.append({"title": "H1 new-connection handshake", "metric": "handshake p99", "cells": cells,
                      "cmp": compare(vals, "lower", cmp_why(picks))})
    picks = {s: pick(ctx, tier, ha, s, "H2", None, h2_sustained) for s in SYSTEMS}
    if any(p["state"] != "none" for p in picks.values()):
        cells, vals = {}, {}
        for s in SYSTEMS:
            p = picks[s]
            r, sh = p["row"], p["row"] or p["shown"]
            vals[s] = r["opsPerSec"] if r else None
            shown = (f"target {fmt_int(sh.get('targetRate'))}/s · handshake p99 {fmt_ms(sh.get('p99Ms'))} ms"
                     if sh else "")
            cells[s] = {"value": fmt_int(vals[s]), "unit": "conn/s" if r else "", "sub": state_sub(p, shown),
                        "badges": badges(sh, p["state"]), "notes": notes_for(ctx, p["key"])}
        cards.append({"title": "H2 connection storm", "metric": "max sustained new-conn/s (client-bound 단계 제외)",
                      "cells": cells, "cmp": compare(vals, "higher", cmp_why(picks))})

    charts = {}
    for tid, var in RAMP_CHARTS:
        rows = {s: find_rows(ramps, tier, ha, s, tid, var) or [] for s in SYSTEMS}
        labels = sorted({r["inflight"] for s in SYSTEMS for r in rows[s] if r.get("inflight") is not None})
        if not labels:
            continue
        ds_ops, ds_p99 = [], []
        for s in SYSTEMS:
            by = {r["inflight"]: r for r in rows[s] if r.get("inflight") is not None}
            ds_ops.append({"system": s, "data": [by[x]["opsPerSec"] if x in by else None for x in labels]})
            ds_p99.append({"system": s, "data": [by[x]["p99Ms"] if x in by else None for x in labels]})
        charts[f"{tid}-{var}"] = {"labels": [int(x) for x in labels], "ops": ds_ops, "p99": ds_p99}
    h1 = {}
    for s in SYSTEMS:
        rows = find_rows(ramps, tier, ha, s, "H1")
        ph = (rows[0].get("phases") if rows else None) or {}
        h1[s] = {"p50": [(ph.get(p) or {}).get("p50Ms") for p in H1_PHASES],
                 "p99": [(ph.get(p) or {}).get("p99Ms") for p in H1_PHASES]}
    if any(v is not None for s in SYSTEMS for v in h1[s]["p50"] + h1[s]["p99"]):
        charts["H1"] = {"labels": H1_PHASES, "series": h1}
    rows = {s: find_rows(ramps, tier, ha, s, "H2") or [] for s in SYSTEMS}
    targets = sorted({r["targetRate"] for s in SYSTEMS for r in rows[s] if r.get("targetRate") is not None})
    if targets:
        charts["H2"] = {"labels": [int(t) for t in targets],
                        "target": [t for t in targets],
                        "achieved": {s: [next((r["opsPerSec"] for r in rows[s] if r.get("targetRate") == t), None)
                                         for t in targets] for s in SYSTEMS}}

    detail = []
    tests = sorted({(k[3], k[4]) for k in ramps_all if k[0] == tier and k[1] == ha}, key=lambda t: test_sort_key(*t))
    for tid, var in tests:
        cells, h7 = {}, None
        for s in SYSTEMS:
            p = pick(ctx, tier, ha, s, tid, var, first_row if tid == "H1" else peak)
            x = p["row"] or p["shown"]
            if x is None:
                cells[s] = None
                continue
            c = {"ops": x.get("opsPerSec"), "avg": x.get("avgMs"), "p99": x.get("p99Ms"), "p999": x.get("p999Ms"),
                 "inflight": x.get("inflight"), "target": x.get("targetRate"), "srvCpu": x.get("serverCpuPct"),
                 "srvMem": x.get("serverMemPct"), "srvIops": x.get("serverIops"), "errC": x.get("errClient"),
                 "errS": x.get("errServer"), "eligible": p["state"] == "ok", "badges": badges(x, p["state"]),
                 "notes": notes_for(ctx, p["key"])}
            if tid == "H7":
                m = h7_metrics(x)
                c.update({"avg": m["db"], "p99": m["p99"], "p999": m["p999"]})
                h7 = h7 or h7_cap_text(m)
            cells[s] = c
        row = {"test": tid, "variant": var, "cells": cells}
        if tid == "H7":
            row["h7"] = (f"tasks/s {h7 or H7_CAP_LABEL} – 승자 판정에 쓰지 않음. "
                         "Avg = DB ms/task (avg), P99 / P99.9 = findOne 단계")
        detail.append(row)
    runs = max((r["runs"] for k, rows in ramps_all.items() if k[0] == tier for r in rows), default=0)
    return {"ha": ha, "runs": runs, "cards": cards, "charts": charts, "detail": detail}


# ------------------------------------------------------------------ static sections
def latest_by(events, phase, keyfn):
    out = {}
    for e in sorted((e for e in events if e["phase"] == phase), key=lambda e: e.get("tsUtc") or ""):
        k = keyfn(e["extra"])
        if k is not None:
            out[k] = e["extra"]
    return out


def verdict_badge(v):
    v = v or "—"
    cls = {"same": "ok", "supported": "ok", "different": "warn", "unsupported": "bad", "n/a": "soft"}.get(v, "soft")
    return f'<span class="badge {cls}">{esc(v)}</span>'


def metrics_html(x, limit=6):
    if not x:
        return '<span class="muted">—</span>'
    items = list((x.get("metrics") or {}).items())
    parts = [f"<li><code>{esc(k)}</code> {esc(fmt_num(v))}</li>" for k, v in items[:limit]]
    more = ""
    if len(items) > limit:
        rest = "".join(f"<li><code>{esc(k)}</code> {esc(fmt_num(v))}</li>" for k, v in items[limit:])
        more = f"<details><summary>+{len(items) - limit}</summary><ul class=\"kv\">{rest}</ul></details>"
    plan = f'<div class="plan"><code>{esc(x["plan"])}</code></div>' if x.get("plan") else ""
    return f'{verdict_badge(x.get("verdict"))}<ul class="kv">{"".join(parts)}</ul>{more}{plan}'


def same_different(d, m):
    for x in (d, m):
        if x and x.get("verdict") in ("same", "different"):
            return x["verdict"]
    if d and m:
        return "same" if d.get("verdict") == m.get("verdict") else "different"
    return "—"


def results_table(results, suites):
    keys = sorted({(k[0], k[1], k[2], k[3]) for k in results if k[0] in suites},
                  key=lambda k: (suites.index(k[0]), test_sort_key(k[1]), tier_sort_key(k[2]), k[3]))
    if not keys:
        return '<p class="muted">데이터 없음</p>'
    rows = []
    for suite, tid, tier, ha in keys:
        d, m = results.get((suite, tid, tier, ha, "docdb")), results.get((suite, tid, tier, ha, "mongo"))
        name = (d or m or {}).get("name", "")
        sd = same_different(d, m)
        rows.append(f'<tr><td class="mono">{esc(tid)}</td><td>{esc(name)}<div class="muted small">{esc(tier)} · HA {esc(ha)}</div></td>'
                    f"<td>{metrics_html(d)}</td><td>{metrics_html(m)}</td><td>{verdict_badge(sd)}</td></tr>")
    return ('<table><thead><tr><th>ID</th><th>Check</th><th>Azure DocumentDB</th><th>MongoDB 8.0</th>'
            '<th>same / different</th></tr></thead><tbody>' + "".join(rows) + "</tbody></table>")


def probes_table(probes):
    if not probes:
        return '<p class="muted">데이터 없음</p>'
    order = []
    for k in probes:
        if k[0] not in order:
            order.append(k[0])
    rows = []
    for t in order:
        for s in SYSTEMS:
            for rw in (False, True):
                x = probes.get((t, s, rw))
                if not x:
                    continue
                note = ""
                if s == "mongo" and re.match(r"S[12]\b", t):
                    note = '<span class="badge soft">downtime by design</span>'
                ebt = ", ".join(f"{k} {fmt_int(num(v))}" for k, v in (x.get("errorsByType") or {}).items())
                ec, es = split_errors(x.get("errors"), x.get("errorsByType"))
                rows.append(
                    f'<tr><td>{esc(t)}</td><td>{esc(SYS_LABEL[s])} {note}</td><td class="mono">{str(rw).lower()}</td>'
                    f'<td class="num">{fmt_int(num(x.get("durationSec")))}</td><td class="num">{fmt_int(num(x.get("attempts")))}</td>'
                    f'<td class="num">{fmt_int(ec)} / {fmt_int(es)}</td><td class="num strong">{fmt_ms(num(x.get("worstGapMs")))}</td>'
                    f'<td class="num">{fmt_int(num(x.get("gapsOver1s")))}</td><td class="num">{fmt_int(num(x.get("gapsOver5s")))}</td>'
                    f'<td class="num">{fmt_ms(num(x.get("p99Ms")))}</td><td class="num">{fmt_ms(num(x.get("maxMs")))}</td>'
                    f'<td class="num">{fmt_int(num(x.get("newConnErrors")))}</td><td class="small mono">{esc(ebt) or "—"}</td></tr>')
    return ('<table><thead><tr><th>Transition</th><th>System</th><th>retryWrites</th><th>duration s</th><th>attempts</th>'
            '<th>errors client / server</th><th>worst gap ms</th><th>gaps &gt; 1 s</th><th>gaps &gt; 5 s</th><th>p99 ms</th><th>max ms</th>'
            '<th>new-conn errors</th><th>errorsByType</th></tr></thead><tbody>' + "".join(rows) + "</tbody></table>")


def delta_cell(off, on, better):
    if off is None or on is None or off == 0:
        return '<td class="num muted">—</td>'
    d = (on - off) / off * 100
    worse = d < -NO_DIFF_PCT if better == "higher" else d > NO_DIFF_PCT
    return f'<td class="num{" neg" if worse else ""}">{d:+.0f} %</td>'


def a1_peak(rows):
    return peak(eligible(rows)) or peak(rows)


def a1_table(ramps):
    tiers = [t for t in ("M40", "M50") if {k[1] for k in ramps if k[0] == t} >= {"off", "on"}]
    if not tiers:
        return '<p class="muted">HA on / off 데이터가 모두 있는 티어가 없습니다.</p>'
    rows = []
    for tier in tiers:
        for tid, var in A1_TESTS:
            for s in SYSTEMS:
                off, on = a1_peak(ramps.get((tier, "off", s, tid, var))), a1_peak(ramps.get((tier, "on", s, tid, var)))
                if not off and not on:
                    continue
                g = lambda r, k: r.get(k) if r else None
                rows.append(
                    f'<tr><td>{esc(tier)}</td><td class="mono">{esc(tid)} {esc(var)}</td><td>{esc(SYS_LABEL[s])}</td>'
                    f'<td class="num">{fmt_int(g(off, "opsPerSec"))}</td><td class="num">{fmt_int(g(on, "opsPerSec"))}</td>'
                    f'{delta_cell(g(off, "opsPerSec"), g(on, "opsPerSec"), "higher")}'
                    f'<td class="num">{fmt_ms(g(off, "p99Ms"))}</td><td class="num">{fmt_ms(g(on, "p99Ms"))}</td>'
                    f'{delta_cell(g(off, "p99Ms"), g(on, "p99Ms"), "lower")}</tr>')
    return ('<table><thead><tr><th>Tier</th><th>Test</th><th>System</th><th>peak ops/s HA off</th><th>HA on</th><th>Δ</th>'
            '<th>p99 ms HA off</th><th>HA on</th><th>Δ</th></tr></thead><tbody>' + "".join(rows) + "</tbody></table>")


def probe_chart_data(probes):
    order = []
    for k in probes:
        if k[0] not in order:
            order.append(k[0])
    sets = []
    for s in SYSTEMS:
        for rw in (False, True):
            data = [num((probes.get((t, s, rw)) or {}).get("worstGapMs")) for t in order]
            if any(v is not None for v in data):
                sets.append({"system": s, "retryWrites": rw,
                             "data": [None if v is None else round(v / 1000, 3) for v in data]})
    return {"labels": order, "datasets": sets} if sets else None


def key_label(k):
    return f"{k[0]} HA {k[1]} {SYS_LABEL.get(k[2], k[2])} {k[3]} {k[4]}".rstrip()


def footer_notes(ramps, tiers):
    notes = []
    for tier in tiers:
        multi = sorted({k[3] for k, rows in ramps.items() if k[0] == tier and any(r["runs"] >= 2 for r in rows)},
                       key=test_sort_key)
        notes.append(f"{tier}: " + (f"{', '.join(multi)} 는 2회 이상 반복 run의 평균 (±x % = run 범위 절반), 나머지는 단일 run"
                                    if multi else "단일 run (single run)"))
    cb, sp = [], []
    for k, rows in sorted(ramps.items()):
        bound = [r for r in rows if r.get("clientBound")]
        if bound:
            reasons = defaultdict(int)
            for r in bound:
                for why in r["cbReasons"]:
                    reasons[re.sub(r" \(\d[\d.,]* %\)", "", why)] += 1
            steps = ", ".join(f"{why} ×{n}" for why, n in sorted(reasons.items(), key=lambda kv: -kv[1]))
            labels = list(dict.fromkeys((f"target {fmt_int(r.get('targetRate'))}/s" if r.get("targetRate") is not None
                                         else f"in-flight {fmt_int(r.get('inflight'))}") for r in bound))
            where = " @ " + ", ".join(labels[:4]) + (", …" if len(labels) > 4 else "")
            cb.append(f"{key_label(k)}: {len(bound)}/{len(rows)} 단계{where} – {steps}")
        for r in rows:
            if r.get("spreadFlag"):
                sp.append(f"{k[0]} {SYS_LABEL[k[2]]} {k[3]} {k[4]} in-flight {fmt_int(r.get('inflight'))} "
                          f"(run 차이 {r['diffPct']:.0f} %)")
    return notes, cb, sp


def annotation_notes(annotations):
    excluded, annotated = [], []
    for a in annotations:
        scope = " ".join(str(v) for v in (a["tier"], SYS_LABEL.get(a["system"], "both systems"), a["id"], a["variant"])
                         if v)
        if a["runNo"] is not None:
            scope += f" run {a['runNo']}"
        if a["before"]:
            scope += f" (events before {a['before']})"
        txt = f"{scope} – {a['events']} step events matched: {a['note']}"
        (excluded if a["excludeFromRatio"] else annotated).append(txt)
    return excluded, annotated


# ------------------------------------------------------------------ page
CSS = """
:root{--cp-bg:#f7f4ef;--cp-bg-elevated:#fcfbf8;--cp-surface:#ffffff;--cp-surface-soft:#f5f5f5;--cp-border:#dedede;
--cp-border-strong:#919191;--cp-text:#242424;--cp-text-muted:#5c5c5c;--cp-text-soft:#6f6f6f;--cp-accent:#b11f4b;
--cp-accent-hover:#9a1a41;--sys-docdb:#b11f4b;--sys-mongo:#2f6f8f;--ok:#2e7d4f;--warn:#a05a00;--bad:#b3261e}
*{box-sizing:border-box}
body{margin:0;background:var(--cp-bg);color:var(--cp-text);font-family:"Noto Sans KR","Segoe UI",Aptos,Calibri,sans-serif;
font-size:14px;line-height:1.5}
code,.mono{font-family:Consolas,monospace}
.wrap{max-width:1280px;margin:0 auto;padding:24px}
header{background:var(--cp-bg-elevated);border:1px solid var(--cp-border);border-radius:12px;padding:24px;margin-bottom:20px}
h1{margin:0 0 6px;font-size:26px}h2{font-size:19px;margin:28px 0 12px;border-bottom:2px solid var(--cp-accent);
padding-bottom:6px;display:inline-block}h3{font-size:15px;margin:0 0 8px}
.subtitle{color:var(--cp-text-muted);margin:0 0 12px}
.chips{display:flex;flex-wrap:wrap;gap:8px}
.chip{background:var(--cp-surface);border:1px solid var(--cp-border);border-radius:999px;padding:3px 12px;font-size:13px}
.chip b{color:var(--cp-accent)}
.tierbar{display:flex;gap:8px;align-items:center;margin:8px 0 4px}
.tierbar button{font:inherit;padding:6px 16px;border-radius:8px;border:1px solid var(--cp-border-strong);
background:var(--cp-surface);color:var(--cp-text);cursor:pointer}
.tierbar button:hover:not(:disabled){border-color:var(--cp-accent-hover);color:var(--cp-accent-hover)}
.tierbar button.active{background:var(--cp-accent);border-color:var(--cp-accent);color:#fff}
.tierbar button:disabled{opacity:.4;cursor:not-allowed}
.cards{display:grid;grid-template-columns:repeat(auto-fill,minmax(360px,1fr));gap:14px}
.card{background:var(--cp-surface);border:1px solid var(--cp-border);border-radius:12px;padding:16px}
.card .metric{color:var(--cp-text-soft);font-size:12px;margin-bottom:8px}
.pair{display:grid;grid-template-columns:1fr 1fr;gap:10px}
.side{border-left:4px solid var(--cp-border);padding:4px 10px;border-radius:4px}
.side.docdb{border-color:var(--sys-docdb)}.side.mongo{border-color:var(--sys-mongo)}
.side.win{background:var(--cp-surface-soft)}
.side .sys{font-size:12px;color:var(--cp-text-muted)}
.side .val{font-size:24px;font-weight:700}.side .val small{font-size:12px;font-weight:400;color:var(--cp-text-soft)}
.side .sub{font-size:12px;color:var(--cp-text-soft)}
.verdict{margin-top:10px;font-weight:600;color:var(--cp-accent)}.verdict.none{color:var(--cp-text-muted)}
.badge{display:inline-block;font-size:11px;border-radius:6px;padding:0 6px;margin:2px 4px 0 0;border:1px solid var(--cp-border);
background:var(--cp-surface-soft);color:var(--cp-text-muted)}
.badge.warn{border-color:var(--warn);color:var(--warn)}.badge.flag,.badge.bad{border-color:var(--bad);color:var(--bad)}
.badge.ok{border-color:var(--ok);color:var(--ok)}
.charts{display:grid;grid-template-columns:repeat(auto-fill,minmax(400px,1fr));gap:14px}
.chartbox{background:var(--cp-surface);border:1px solid var(--cp-border);border-radius:12px;padding:14px}
.canvaswrap{position:relative;height:260px}
.empty{color:var(--cp-text-soft);padding:40px 0;text-align:center}
table{width:100%;border-collapse:collapse;background:var(--cp-surface);border:1px solid var(--cp-border);font-size:13px}
th,td{border-bottom:1px solid var(--cp-border);padding:6px 8px;text-align:left;vertical-align:top}
th{background:var(--cp-surface-soft);font-weight:600}
td.num{text-align:right;font-family:Consolas,monospace;white-space:nowrap}
td.win{background:#f8e8ed;font-weight:700;color:var(--cp-accent)}
td.neg{color:var(--bad)}td.strong{font-weight:700}
.muted{color:var(--cp-text-muted)}.small{font-size:12px}
.note{font-size:12px;color:var(--cp-text-muted);background:var(--cp-surface-soft);border-left:3px solid var(--cp-border-strong);
padding:2px 6px;margin:4px 0;font-family:"Noto Sans KR","Segoe UI",Aptos,Calibri,sans-serif;white-space:normal}
.note.excl{border-left-color:var(--bad)}
ul.kv{list-style:none;margin:4px 0 0;padding:0;font-size:12px}ul.kv code{color:var(--cp-text-muted)}
.plan code{font-size:11px;background:var(--cp-surface-soft);padding:1px 4px;border-radius:4px}
.tablewrap{overflow-x:auto}
footer{margin-top:32px;padding:18px;border-top:1px solid var(--cp-border-strong);color:var(--cp-text-muted);font-size:13px}
footer ul{margin:4px 0 12px;padding-left:20px}
a{color:var(--cp-accent)}a:hover{color:var(--cp-accent-hover)}
"""

JS = r"""
(function () {
  var DATA = JSON.parse(document.getElementById('bench-data').textContent);
  var NAMES = { docdb: 'Azure DocumentDB', mongo: 'MongoDB 8.0' };
  var COLORS = { docdb: '#b11f4b', mongo: '#2f6f8f' };
  var HAS_CHART = typeof window.Chart !== 'undefined';
  var charts = [];

  function esc(s) {
    return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  }
  function fmt(v, kind) {
    if (v === null || v === undefined) return '\u2014';
    if (kind === 'ms') return v < 10 ? v.toFixed(2) : (v < 100 ? v.toFixed(1) : Math.round(v).toLocaleString('en-US'));
    return Math.round(v).toLocaleString('en-US');
  }
  function badgeHtml(list) {
    var h = '';
    (list || []).forEach(function (b) {
      h += '<span class="badge ' + esc(b.c) + '"' + (b.h ? ' title="' + esc(b.h) + '"' : '') + '>' + esc(b.t) + '</span>';
    });
    return h;
  }
  function notesHtml(list) {
    var h = '';
    (list || []).forEach(function (n) {
      h += '<div class="note' + (n.x ? ' excl' : '') + '">' + (n.x ? '<b>excluded:</b> ' : '<b>note:</b> ') + esc(n.t) + '</div>';
    });
    return h;
  }

  function renderCards(view) {
    var box = document.getElementById('cards');
    if (!view.cards.length) { box.innerHTML = '<p class="muted">\uB370\uC774\uD130 \uC5C6\uC74C</p>'; return; }
    var h = '';
    view.cards.forEach(function (c) {
      h += '<div class="card"><h3>' + esc(c.title) + '</h3><div class="metric">' + esc(c.metric) + '</div>' +
        (c.note ? '<div class="note">' + esc(c.note) + '</div>' : '') + '<div class="pair">';
      ['docdb', 'mongo'].forEach(function (s) {
        var x = c.cells[s];
        h += '<div class="side ' + s + (c.cmp.winner === s ? ' win' : '') + '"><div class="sys">' + esc(NAMES[s]) +
          (c.cmp.winner === s ? ' \u2714' : '') + '</div><div class="val">' + esc(x.value) + ' <small>' + esc(x.unit) +
          '</small></div><div class="sub">' + esc(x.sub) + '</div>' + badgeHtml(x.badges) + notesHtml(x.notes) + '</div>';
      });
      h += '</div><div class="verdict' + (c.cmp.winner ? '' : ' none') + '">' + esc(c.cmp.text) + '</div></div>';
    });
    box.innerHTML = h;
  }

  function slot(id, title) {
    return '<div class="chartbox"><h3>' + esc(title) + '</h3><div class="canvaswrap"><canvas id="' + id + '"></canvas></div></div>';
  }
  function emptyBox(title, why) {
    return '<div class="chartbox"><h3>' + esc(title) + '</h3><div class="empty">' + esc(why) + '</div></div>';
  }
  function axes(xTitle, yTitle) {
    return { x: { title: { display: true, text: xTitle } }, y: { beginAtZero: true, title: { display: true, text: yTitle } } };
  }
  function draw(id, cfg) {
    var el = document.getElementById(id);
    if (!el || !HAS_CHART) return;
    cfg.options = cfg.options || {};
    cfg.options.responsive = true;
    cfg.options.maintainAspectRatio = false;
    charts.push(new window.Chart(el.getContext('2d'), cfg));
  }
  function lineSet(label, data, color, dashed) {
    return { label: label, data: data, borderColor: color, backgroundColor: color, spanGaps: true, tension: 0.2,
      borderDash: dashed ? [6, 4] : [], pointRadius: 3 };
  }

  function renderCharts(view) {
    charts.forEach(function (c) { c.destroy(); });
    charts = [];
    var box = document.getElementById('charts');
    var noChart = 'Chart.js\uB97C \uBD88\uB7EC\uC624\uC9C0 \uBABB\uD588\uC2B5\uB2C8\uB2E4 (\uC624\uD504\uB77C\uC778?)';
    var none = '\uB370\uC774\uD130 \uC5C6\uC74C';
    var h = '', todo = [];
    DATA.rampCharts.forEach(function (rc) {
      var d = view.charts[rc.key];
      ['ops', 'p99'].forEach(function (m) {
        var title = rc.title + (m === 'ops' ? ' \u2013 throughput (ops/s) vs in-flight' : ' \u2013 p99 (ms) vs in-flight');
        if (!d) { h += emptyBox(title, none); return; }
        if (!HAS_CHART) { h += emptyBox(title, noChart); return; }
        var id = 'ch-' + rc.key + '-' + m;
        h += slot(id, title);
        todo.push(function () {
          draw(id, { type: 'line', data: { labels: d.labels, datasets: d[m].map(function (s) {
            return lineSet(NAMES[s.system], s.data, COLORS[s.system], false); }) },
            options: { scales: axes('in-flight', m === 'ops' ? 'ops/s' : 'p99 ms') } });
        });
      });
    });
    var h1 = view.charts.H1, t1 = 'H1 new-connection phases \u2013 p50 / p99 (ms)';
    if (!h1) h += emptyBox(t1, none); else if (!HAS_CHART) h += emptyBox(t1, noChart); else {
      h += slot('ch-h1', t1);
      todo.push(function () {
        var sets = [];
        ['docdb', 'mongo'].forEach(function (s) {
          sets.push({ label: NAMES[s] + ' p50', data: h1.series[s].p50, backgroundColor: COLORS[s] + '99' });
          sets.push({ label: NAMES[s] + ' p99', data: h1.series[s].p99, backgroundColor: COLORS[s] });
        });
        draw('ch-h1', { type: 'bar', data: { labels: h1.labels, datasets: sets }, options: { scales: axes('phase', 'ms') } });
      });
    }
    var h2 = view.charts.H2, t2 = 'H2 new connections/s \u2013 achieved vs target';
    if (!h2) h += emptyBox(t2, none); else if (!HAS_CHART) h += emptyBox(t2, noChart); else {
      h += slot('ch-h2', t2);
      todo.push(function () {
        var sets = [lineSet('target', h2.target, '#919191', true)];
        ['docdb', 'mongo'].forEach(function (s) { sets.push(lineSet(NAMES[s], h2.achieved[s], COLORS[s], false)); });
        draw('ch-h2', { type: 'line', data: { labels: h2.labels, datasets: sets }, options: { scales: axes('target conn/s', 'achieved conn/s') } });
      });
    }
    box.innerHTML = h;
    todo.forEach(function (f) { f(); });
  }

  function renderDetail(view) {
    var box = document.getElementById('detail');
    if (!view.detail.length) { box.innerHTML = '<p class="muted">\uB370\uC774\uD130 \uC5C6\uC74C</p>'; return; }
    var cols = [['ops', 'ops/s', 'int', 'higher'], ['avg', 'Avg ms', 'ms', 'lower'], ['p99', 'P99 ms', 'ms', 'lower'], ['p999', 'P99.9 ms', 'ms', 'lower']];
    var h = '<table><thead><tr><th rowspan="2">Test</th>';
    ['docdb', 'mongo'].forEach(function (s) { h += '<th colspan="' + (cols.length + 3) + '">' + esc(NAMES[s]) + '</th>'; });
    h += '</tr><tr>';
    ['docdb', 'mongo'].forEach(function () {
      cols.forEach(function (c) { h += '<th>' + c[1] + '</th>'; });
      h += '<th>errors client / server</th><th>server CPU / mem / IOPS</th><th>step</th>';
    });
    h += '</tr></thead><tbody>';
    view.detail.forEach(function (r) {
      var d = r.cells.docdb, m = r.cells.mongo;
      h += '<tr><td class="mono">' + esc(r.test + ' ' + r.variant) + (r.h7 ? '<div class="note">' + esc(r.h7) + '</div>' : '') + '</td>';
      ['docdb', 'mongo'].forEach(function (s) {
        var x = r.cells[s], o = s === 'docdb' ? m : d;
        var both = x && o && x.eligible && o.eligible;
        cols.forEach(function (c) {
          var v = x ? x[c[0]] : null, ov = o ? o[c[0]] : null, win = false;
          // H7 tasks/s is capped by the simulated calculation: never a winner.
          var better = r.h7 && c[0] === 'ops' ? null : c[3];
          if (both && better && v !== null && v !== undefined && ov !== null && ov !== undefined && v !== ov) {
            var hi = Math.max(v, ov), lo = Math.min(v, ov);
            if (lo > 0 && (hi - lo) / lo * 100 >= DATA.noDiffPct) win = better === 'higher' ? v > ov : v < ov;
          }
          h += '<td class="num' + (win ? ' win' : '') + (x && !x.eligible ? ' muted' : '') + '">' + fmt(v, c[2]) + '</td>';
        });
        if (!x) { h += '<td class="num muted">\u2014</td><td class="num muted">\u2014</td><td class="muted">\u2014</td>'; return; }
        var srv = (x.srvCpu === null || x.srvCpu === undefined ? '\u2014' : Math.round(x.srvCpu) + ' %') + ' / ' +
          (x.srvMem === null || x.srvMem === undefined ? '\u2014' : Math.round(x.srvMem) + ' %') + ' / ' + fmt(x.srvIops, 'int');
        var step = x.target !== null && x.target !== undefined ? 'target ' + fmt(x.target, 'int') + '/s' : 'in-flight ' + fmt(x.inflight, 'int');
        h += '<td class="num">' + fmt(x.errC, 'int') + ' / ' + fmt(x.errS, 'int') + '</td><td class="num">' + esc(srv) +
          '</td><td class="small">' + esc(step) + badgeHtml(x.badges) + notesHtml(x.notes) + '</td>';
      });
      h += '</tr>';
    });
    box.innerHTML = h + '</tbody></table>';
  }

  function renderTier(tier) {
    var view = DATA.tiers[tier];
    if (!view) return;
    var btns = document.querySelectorAll('.tierbar button');
    for (var i = 0; i < btns.length; i++) btns[i].className = btns[i].getAttribute('data-tier') === tier ? 'active' : '';
    var lbl = tier + ' \u00B7 HA ' + view.ha + ' \u00B7 ' + (view.runs >= 2 ? '\uBC18\uBCF5 ' + view.runs + '\uD68C \uD3C9\uADE0' : 'single run');
    var tl = document.querySelectorAll('.tierlabel');
    for (var j = 0; j < tl.length; j++) tl[j].textContent = lbl;
    renderCards(view);
    renderCharts(view);
    renderDetail(view);
  }

  function renderProbeChart() {
    var p = DATA.probeChart, box = document.getElementById('probe-chart');
    if (!p) { box.innerHTML = '<div class="empty">\uB370\uC774\uD130 \uC5C6\uC74C</div>'; return; }
    if (!HAS_CHART) { box.innerHTML = '<div class="empty">Chart.js unavailable</div>'; return; }
    box.innerHTML = '<div class="canvaswrap" style="height:320px"><canvas id="ch-probe"></canvas></div>';
    var sets = p.datasets.map(function (d) {
      return { label: NAMES[d.system] + ' retryWrites=' + d.retryWrites, data: d.data,
        backgroundColor: COLORS[d.system] + (d.retryWrites ? '' : '77'), borderColor: COLORS[d.system], borderWidth: 1 };
    });
    new window.Chart(document.getElementById('ch-probe').getContext('2d'), { type: 'bar',
      data: { labels: p.labels, datasets: sets },
      options: { responsive: true, maintainAspectRatio: false, scales: axes('transition', 'worst gap (s)') } });
  }

  var bar = document.getElementById('tierbar');
  DATA.tierOrder.forEach(function (t) {
    var b = document.createElement('button');
    b.type = 'button';
    b.textContent = t;
    b.setAttribute('data-tier', t);
    if (!DATA.tiers[t]) b.disabled = true;
    b.addEventListener('click', function () { renderTier(t); });
    bar.appendChild(b);
  });
  renderProbeChart();
  renderTier(DATA.tiers[DATA.defaultTier] ? DATA.defaultTier : DATA.tierList[0]);
})();
"""


def build_html(events, sources, scrubbed, default_tier, annotations=None, dupes=0):
    annotations = annotations or []
    ann_by_key, calib = annotate(events, annotations)
    ramps_all = aggregate_steps(events)
    ramps = aggregate_steps(events, lambda e: not e.get("_excluded"))
    ctx = {"all": ramps_all, "incl": ramps, "annotations": annotations, "annByKey": ann_by_key, "calib": calib}
    calibration = [f"{key_label(k)}: {c[0]}/{c[1]} step events (runNo 0)" for k, c in sorted(calib.items())]
    steps = [e for e in events if e["phase"] == "bench.step"]
    tiers = sorted({k[0] for k in ramps_all} | {e["extra"].get("tier") for e in events
                                               if e["phase"] == "bench.result" and e["extra"].get("tier")},
                   key=tier_sort_key)
    tier_views = {t: build_tier_view(ctx, t) for t in tiers if any(k[0] == t for k in ramps_all)}
    results = latest_by(events, "bench.result",
                        lambda x: (x.get("suite"), x.get("id"), x.get("tier") or "—", x.get("ha") or "off", x.get("system"))
                        if x.get("system") in SYSTEMS and x.get("id") else None)
    probes = latest_by(events, "bench.probe",
                       lambda x: (x.get("transition") or "?", x.get("system"), bool(x.get("retryWrites")))
                       if x.get("system") in SYSTEMS else None)
    ha_modes = sorted({k[1] for k in ramps_all} | {k[3] for k in results})
    durs = sorted({int(d) for d in (num(e["extra"].get("durationSec")) for e in steps) if d})
    step_txt = ", ".join(f"{d // 60}분" if d % 60 == 0 else f"{d}초" for d in durs) or "—"
    run_ids = {e.get("runId") for e in events if e.get("runId")}
    max_runs = max((r["runs"] for rows in ramps_all.values() for r in rows), default=0)
    step_err = [split_errors(e["extra"].get("errors"), e["extra"].get("errorsByType")) for e in steps]
    probe_err = [split_errors(x.get("errors"), x.get("errorsByType")) for x in probes.values()]
    notes, client_bound, spread = footer_notes(ramps_all, tiers)
    excluded, annotated = annotation_notes(annotations)
    generated = datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M UTC")
    if default_tier not in tier_views and tier_views:
        default_tier = sorted(tier_views, key=tier_sort_key)[0]

    data = {
        "tierOrder": TIER_ORDER + [t for t in sorted(tier_views, key=tier_sort_key) if t not in TIER_ORDER],
        "tierList": sorted(tier_views, key=tier_sort_key),
        "defaultTier": default_tier,
        "noDiffPct": NO_DIFF_PCT,
        "rampCharts": [{"key": f"{t}-{v}", "title": next(x[2] for x in HEADLINE if x[:2] == (t, v))} for t, v in RAMP_CHARTS],
        "tiers": tier_views,
        "probeChart": probe_chart_data(probes),
    }
    blob = json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/").replace("<!--", "<\\!--")

    li = lambda items: "".join(f"<li>{esc(i)}</li>" for i in items) or "<li>없음</li>"
    title = "Azure DocumentDB vs MongoDB 8.0 (self-managed) – same vCores"
    subtitle = (f"티어 {', '.join(tiers) or '—'} · HA {' / '.join(ha_modes) or '—'} · 클라이언트 드라이버 {DRIVER} · "
                f"단계 길이 {step_txt} · 같은 vCPU / RAM, 같은 클라이언트 VM과 코드 (연결 문자열만 다름)")
    chips = [("티어", " · ".join(tiers) or "—"), ("runId", f"{len(run_ids)}개"), ("반복 run", f"최대 {max_runs}회"),
             ("오류 (ramp) client / server", f"{fmt_int(sum(c for c, _ in step_err))} / {fmt_int(sum(s for _, s in step_err))}"),
             ("오류 (probe) client / server", f"{fmt_int(sum(c for c, _ in probe_err))} / {fmt_int(sum(s for _, s in probe_err))}"),
             ("이벤트", f"{len(events)}개" + (f" (중복 {dupes}개 제거)" if dupes else ""))]
    if annotations:
        chips.append(("annotation", f"{len(annotations)}개 · excluded {sum(a['excludeFromRatio'] for a in annotations)}개"))
    return f"""<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{esc(title)}</title>
<style>{CSS}</style>
<script src="https://cdn.jsdelivr.net/npm/chart.js@4"></script>
</head>
<body>
<div class="wrap">
<header>
  <h1>{esc(title)}</h1>
  <p class="subtitle">{esc(subtitle)}</p>
  <div class="chips">{"".join(f'<span class="chip">{esc(k)} <b>{esc(v)}</b></span>' for k, v in chips)}</div>
</header>

<div class="tierbar" id="tierbar"><span class="muted">티어 선택:</span></div>

<h2>핵심 비교 <span class="muted small tierlabel"></span></h2>
<p class="muted small">비율은 항상 우세한 쪽 / 열세한 쪽. 차이가 5 % 미만이면 "차이 없음". 처리량 카드는 각 시스템의 client-bound가 아닌 단계 중 최대 ops/s 단계와 그 단계의 p99 (모든 단계가 client-bound면 "—"). annotation으로 제외된 단계는 비율 · 차트에 쓰지 않음. H7은 tasks/s가 아니라 DB 단계 지연으로 비교.</p>
<div class="cards" id="cards"></div>

<h2>차트 <span class="muted small tierlabel"></span></h2>
<div class="charts" id="charts"></div>

<h2>테스트별 상세 <span class="muted small tierlabel"></span></h2>
<p class="muted small">각 시스템의 최대 처리량 단계 기준 (H1은 첫 단계; client-bound · excluded 단계는 다른 단계가 없을 때만 표시하고 강조하지 않음). 더 나은 값을 강조 (차이 5 % 이상일 때만).</p>
<div class="tablewrap" id="detail"></div>

<h2>쿼리 엔진 · 장시간 · 마이그레이션 (Q / L / M)</h2>
<p class="small">주요 발견과 근거·해석(bulk load 직후 플랜 불안정, <code>$in</code>+sort의 SORT_MERGE 부재, 부정 연산자 COLLSCAN, 인덱스 walk 증가 곡선 등):
<a href="https://github.com/suzyvaque/azure-documentdb-connection-test/blob/capabilities/docs/query-engine-findings.md">docs/query-engine-findings.md</a>. 아래 표는 검사별 원자료.</p>
<div class="tablewrap">{results_table(results, ["Q", "L", "M"])}</div>

<h2>스케일링 · HA 전환 (S / A)</h2>
<h3>연속성 프로브 – worst gap per transition</h3>
<div class="chartbox" id="probe-chart"></div>
<p></p>
<div class="tablewrap">{probes_table(probes)}</div>
<h3 style="margin-top:16px">HA 동작 검사 (A)</h3>
<div class="tablewrap">{results_table(results, ["A"])}</div>

<h2>HA on vs off (A1)</h2>
<p class="muted small">각 시스템의 최대 처리량 단계 기준. Δ = HA on 대비 HA off 변화 (빨간색 = 5 % 이상 악화).</p>
<div class="tablewrap">{a1_table(ramps)}</div>

<footer>
  <h3>측정 참고</h3>
  <ul>{li(notes)}</ul>
  <b>오류 구분</b>
  <ul>
    <li><b>client-side</b>: load 클라이언트가 스스로 낸 오류 – errorsByType 키가 <code>skipped:</code>로 시작하거나 <code>MongoWaitQueueFullException</code>, <code>SocketException:AddressAlreadyInUse</code>, <code>SocketException:NoBufferSpaceAvailable</code>, <code>TCP:SocketException</code> (코드 없이 기록된 이전 run), <code>TimeoutException:checkout</code>을 포함하거나 <code>DNS:</code>로 시작 (클라이언트 resolver 오류; <code>Connections.ClientSide()</code>와 동일). 서버 성능을 나타내지 않음.</li>
    <li><b>server-side</b>: 그 밖의 모든 오류 (= 전체 오류 − client-side).</li>
  </ul>
  <b>client-bound</b> 단계 (load VM CPU &gt; {CLIENT_BOUND_CPU:.0f} %, <code>extra.clientBound</code>, <code>skipped:*</code> &gt; 시도의 {SKIPPED_BOUND_PCT:.0f} %, 또는 <code>skipped:*</code> 외 client-side 오류: 서버 한계가 아니라 클라이언트 한계 – 비율 · 승자 판정에 쓰지 않음)
  <ul>{li(client_bound)}</ul>
  <b>excluded</b> (annotations.json의 <code>excludeFromRatio</code>: 비율 · 차트에서 제외, 상세 표에는 표시)
  <ul>{li(excluded)}</ul>
  <b>calibration</b> (<code>extra.runNo</code> = 0: 클라이언트 보정 run – 비율 · 차트에서 제외, 상세 표에는 다른 run이 없을 때만 표시)
  <ul>{li(calibration)}</ul>
  <b>annotated</b> (설명만, 비율에 포함)
  <ul>{li(annotated)}</ul>
  <b>반복 run 차이 &gt; {SPREAD_FLAG_PCT:.0f} %</b> (계획상 세 번째 run으로 판정)
  <ul>{li(spread)}</ul>
  <ul>
    <li>H7 tasks/s는 {esc(H7_CAP_LABEL)} (calc 기본 {H7_DEFAULT_CALC_MS:.0f} ms/task, <code>extra.calcMsPerTask</code>가 있으면 그 값; 상한 ≈ in-flight × 1000 / calc). 승자 판정은 findOne 단계 p99 (없으면 DB ms/task 평균).</li>
    <li>MongoDB 단일 노드 VM 크기 변경(S1 / S2)은 HA 없이는 온라인 방법이 없으므로 <b>downtime by design</b>: gap은 참고용이며 순위에 쓰지 않음. 공정한 온라인 스케일링 비교는 S4 / S5.</li>
    <li>Server CPU / memory / IOPS: 측정 구간을 1분 단위로 넓힌 최댓값. DocumentDB는 Azure Monitor 메트릭(Maximum), MongoDB는 노드 성능 카운터이며 export 시점에 현재 primary를 알 수 없어 <b>모든 mongo 노드 중 최댓값</b> (IOPS는 데이터 디스크 합계). 값이 없으면 "—".</li>
    <li>여러 load VM이 같은 단계를 실행하면 ops/s·in-flight·오류는 합산, 백분위수는 VM 중 최댓값 (보수적).</li>
    <li>±x % = 반복 run 간 ops/s 범위의 절반 / 평균. 오류 수는 run 합계. 여러 입력 파일에 같은 이벤트(tsUtc + phase + runId + step / name)가 있으면 한 번만 사용.</li>
    <li>H2 "max sustained" = 목표 속도의 95 % 이상을 오류 1 % 이하로 달성한 가장 높은 단계.</li>
  </ul>
  <h3>데이터 출처</h3>
  <ul>
    <li>Log Analytics <code>ReproEvents_CL</code> (phase <code>bench.step</code> / <code>bench.result</code> / <code>bench.probe</code>), export: <code>scripts/bench-export.ps1</code></li>
    <li>입력 파일: {esc(", ".join(s for s in sources if not Scrubber.sensitive(s)))}</li>
    <li>스크럽된 필드: {scrubbed}개 (호스트 이름 / IP / 연결 문자열 형태의 값)</li>
  </ul>
  <p>생성 시각: {esc(generated)} · scripts/bench_report.py</p>
</footer>
</div>
<script type="application/json" id="bench-data">{blob}</script>
<script>{JS}</script>
</body>
</html>
"""


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("inputs", nargs="+", help="bench-*.json files (globs are expanded)")
    ap.add_argument("-o", "--output", default=os.path.join("results", "compare-documentdb-vs-mongodb.html"))
    ap.add_argument("--default-tier", default="M50")
    ap.add_argument("--annotations", help=f"hand-written notes (default: {ANNOTATIONS_FILE} next to the first input; "
                                          "optional)")
    args = ap.parse_args(argv)
    scrubber = Scrubber()
    events, sources, dupes = load_events(args.inputs, scrubber)
    if not events:
        print("No bench events found in the input files.", file=sys.stderr)
        return 1
    ann_path = args.annotations
    if ann_path is None:
        first = next((p for pat in args.inputs for p in (sorted(glob.glob(pat)) or [pat])), None)
        ann_path = os.path.join(os.path.dirname(os.path.abspath(first)), ANNOTATIONS_FILE) if first else None
    annotations = load_annotations(ann_path, scrubber)
    page = build_html(events, sources, scrubber.dropped, args.default_tier, annotations, dupes)
    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    with open(args.output, "w", encoding="utf-8", newline="\n") as f:
        f.write(page)
    print(f"Wrote {os.path.basename(args.output)} ({len(events)} events, {dupes} duplicate(s) dropped, "
          f"{len(sources)} file(s), {len(annotations)} annotation(s), scrubbed fields: {scrubber.dropped})")
    for a in annotations:
        if not a["events"]:
            print(f"warning: annotation matched no step events: {a['tier']} {a['system']} {a['id']} {a['variant']}",
                  file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
