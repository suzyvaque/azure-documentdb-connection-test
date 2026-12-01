using System.Collections.Concurrent;
using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Driver;
using Repro.Common.Logging;
using Repro.Common.Net;
using Repro.Common.Probe;
using Repro.Common.Stats;
using Repro.Common.Tasks;

namespace Repro.Probe;

public static class Program
{
    private const string Usage = """
        Repro.Probe - T0 baseline / T1 idle drop (runs on vm-probe)

          t0  [--once] [--count N] [--interval-sec 60] [--window-min 15] [--duration-min 0]
              [--variant fresh|aged] [--profile bp|customer] [--baseline-p50-ms X] [--load-vm-count N] [--run-id ID]
              [--record-ama true] [--deadline-kst 23:30|none]
              One connection at a time; times DNS, TCP, TLS, hello, SASL, first query separately.

          t1  [--idle-min 2,4,5,8,10,15,30,60,120] [--profiles bp,customer] [--repeat 3] [--variant fresh]
              [--customer-max-idle-ms keep|<ms>] [--stagger-sec 20] [--load-vm-count N] [--deadline-kst 23:30|none]
              Connect, 1 query, idle N min, FindOne on the same client. One client per (profile, N, rep), all
              concurrent with staggered starts (defaults: N=2,4,5,8,10,15,30,60,120 min, 3 reps, ~2.2 h).

        Connection string: MONGO_CONN or Key Vault (REPRO_KV_NAME, secret docdb-conn). Logs: REPRO_LOG_ROOT or L:\repro-logs.
        """;

    public static async Task<int> Main(string[] argv)
    {
        Args a;
        try { a = new Args(argv); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); Console.Error.WriteLine(Usage); return 2; }

        try
        {
            return a.Command switch
            {
                "t0" => await T0Async(a),
                "t1" => await T1Async(a),
                _ => Help(),
            };
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }

    private static int Help() { Console.WriteLine(Usage); return 2; }

    // ======================================================================================= T0
    private static async Task<int> T0Async(Args a)
    {
        var once = a.Bool("once", false);
        var count = once ? 1 : a.Int("count", 0);
        var interval = TimeSpan.FromSeconds(a.Int("interval-sec", 60));
        var window = TimeSpan.FromMinutes(a.Int("window-min", 15));
        var duration = TimeSpan.FromMinutes(a.Int("duration-min", 0));
        var variant = Names.Check(a.Str("variant", "fresh"));
        var profile = ClientProfile.Parse(a.Str("profile", "bp"));
        var baselineArg = a.Dbl("baseline-p50-ms", 0);
        var loadVms = a.Int("load-vm-count", EnvInt("REPRO_LOAD_VM_COUNT"));
        var runId = a.StrOrNull("run-id");
        var recordAma = a.Bool("record-ama", false);
        var deadline = a.Str("deadline-kst", "23:30");
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync();
        var settings = profile.BuildSettings(conn);
        var seeded = await SeededCountAsync(conn, variant);

        await using var run = new ReproRun("T0", profile.Name, runId: runId);
        run.ApplyDeadline(deadline, count > 0 ? interval * count : duration > TimeSpan.Zero ? duration : null);
        await run.HeaderAsync($"{Names.Database}.{Names.Input(variant)}",
            a.All.Concat(ClientProfile.Describe(settings)).Append(new("seeded", seeded.ToString())), loadVms);

        var probe = new RawProbe(conn, settings.ConnectTimeout, settings.SocketTimeout);
        var all = new List<double>();
        var win = new List<(double Total, string MaxPhase, bool Failed)>();
        var winStart = Stopwatch.StartNew();
        string? firstFailure = null;
        string? firstOtherFailure = null;
        double maxTotal = 0;
        var maxPhase = "-";
        long n = 0;

        while (!run.Ct.IsCancellationRequested)
        {
            var tick = Stopwatch.StartNew();
            n++;
            var reqId = ReqIds.Random(seeded);
            // AMA state is checked in-process right before and after each probe (overhead control); outside the timed path.
            var amaBefore = recordAma ? HostStats.AmaState() : null;
            var r = await probe.RunAsync(Names.Database, Names.Input(variant), reqId, run.Ct);
            var amaAfter = recordAma ? HostStats.AmaState() : null;
            if (run.Ct.IsCancellationRequested && r.FailedPhase is not null) break;
            run.Attempts++;
            var t = r.Timings;
            var slowest = SlowestPhase(t);

            LogPhases(run.Log, "t0", r, reqId, n, amaBefore, amaAfter);
            string outcome;
            if (r.FailedPhase is not null)
            {
                run.Fail++;
                outcome = HumanFormat.T0OutcomeFailed(r.FailedPhase, r.Error!.GetType().Name);
                if (FailureKinds.IsTarget(r.Error)) firstFailure ??= $"first target failure at probe #{n} in {r.FailedPhase}: {r.Error.GetType().Name}";
                else firstOtherFailure ??= $"non-target failure at probe #{n} in {r.FailedPhase}: {r.Error.GetType().Name}";
            }
            else
            {
                run.Ok++;
                var baseline = baselineArg > 0 ? baselineArg : (all.Count >= 5 ? Percentiles.Of(all, 50) : 0);
                outcome = baseline > 0 && t.TotalMs > 3 * baseline ? HumanFormat.T0OutcomeSlow : HumanFormat.T0OutcomeOk;
                all.Add(t.TotalMs!.Value);
            }
            var level = r.FailedPhase is not null ? Level.FAIL : outcome == HumanFormat.T0OutcomeOk ? Level.INFO : Level.WARN;
            run.Log.Human(level, HumanFormat.T0Probe(n, t, outcome));

            if (t.TotalMs > maxTotal) { maxTotal = t.TotalMs!.Value; maxPhase = r.FailedPhase ?? slowest; }
            win.Add((t.TotalMs ?? 0, r.FailedPhase ?? slowest, r.FailedPhase is not null));

            if (winStart.Elapsed >= window)
            {
                WindowSummary(run.Log, win);
                win.Clear();
                winStart.Restart();
            }

            if (count > 0 && n >= count) break;
            if (duration > TimeSpan.Zero && run.Elapsed.Elapsed >= duration) break;
            var wait = interval - tick.Elapsed;
            if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, run.Ct); } catch (OperationCanceledException) { } }
        }
        if (win.Count > 0 && !once) WindowSummary(run.Log, win);

        var (verdict, reason) = run.Attempts == 0
            ? (Verdict.Inconclusive, "no probes ran")
            : firstFailure is not null
                ? (Verdict.Reproduced, $"{run.Fail} failed probe(s), {firstFailure}")
                : maxTotal >= 30_000 && firstOtherFailure is null
                    ? (Verdict.Reproduced, $"probe took {maxTotal:0} ms (>= 30 s connect timeout), slowest phase {maxPhase}")
                    : firstOtherFailure is not null
                        ? (Verdict.Inconclusive, $"{run.Fail} failed probe(s), {firstOtherFailure} (not the target symptom; check config/DNS/auth)")
                        : (Verdict.NotReproduced, $"all {run.Ok} probes OK, max {maxTotal:0.0} ms (phase {maxPhase})");
        run.Footer(verdict, reason);
        return run.Fail > 0 ? 1 : 0;
    }

    private static void WindowSummary(ReproLog log, List<(double Total, string MaxPhase, bool Failed)> win)
    {
        var ok = win.Where(w => !w.Failed).Select(w => w.Total).ToList();
        var (p50, p99, max) = Percentiles.Summary(ok);
        var maxItem = win.OrderByDescending(w => w.Total).First();
        var failures = win.Count(w => w.Failed);
        log.Human(failures > 0 ? Level.WARN : Level.INFO, HumanFormat.T0Window(win.Count, p50, p99, Math.Max(max, maxItem.Total), maxItem.MaxPhase, failures));
    }

    internal static void LogPhases(ReproLog log, string prefix, RawProbeResult r, string reqId, long n, string? amaBefore = null, string? amaAfter = null)
    {
        var t = r.Timings;
        var phases = new (string Name, double? Ms)[] { ("dns", t.DnsMs), ("tcp", t.TcpMs), ("tls", t.TlsMs), ("hello", t.HelloMs), ("sasl", t.SaslMs), ("firstQuery", t.FirstQueryMs) };
        foreach (var (name, ms) in phases)
        {
            if (ms is null) continue;
            var failedHere = r.FailedPhase is not null && PhaseKey(r.FailedPhase) == name;
            log.Event(failedHere
                ? ReproEvent.FromException($"{prefix}.{name}", r.Error!, ms, step: $"probe#{n}", reqId: reqId, connId: r.ConnId)
                : new ReproEvent { Phase = $"{prefix}.{name}", Ok = true, DurationMs = ms, Step = $"probe#{n}", ReqId = reqId, ConnId = r.ConnId });
        }
        log.Event(new ReproEvent
        {
            Phase = $"{prefix}.probe",
            Ok = r.FailedPhase is null,
            DurationMs = t.TotalMs,
            Step = $"probe#{n}",
            ReqId = reqId,
            ConnId = r.ConnId,
            ExType = r.Error?.GetType().Name,
            InnerExType = r.Error is null ? null : ReproEvent.Innermost(r.Error)?.GetType().Name,
            Message = Scrub.Text(r.Error?.Message),
            Extra = new Dictionary<string, object?>
            {
                ["failedPhase"] = r.FailedPhase,
                ["dnsMs"] = t.DnsMs,
                ["tcpMs"] = t.TcpMs,
                ["tlsMs"] = t.TlsMs,
                ["helloMs"] = t.HelloMs,
                ["saslMs"] = t.SaslMs,
                ["firstQueryMs"] = t.FirstQueryMs,
                ["found"] = r.FoundDocument,
                ["port"] = r.Port,
                ["amaBefore"] = amaBefore,
                ["amaAfter"] = amaAfter,
            },
        });
    }

    internal static string PhaseKey(string phase) => phase switch
    {
        "DNS" => "dns",
        "TCP" => "tcp",
        "TLS" => "tls",
        "hello" => "hello",
        "SASL" => "sasl",
        _ => "firstQuery",
    };

    internal static string SlowestPhase(PhaseTimings t)
    {
        var p = new (string, double?)[] { ("DNS", t.DnsMs), ("TCP", t.TcpMs), ("TLS", t.TlsMs), ("hello", t.HelloMs), ("SASL", t.SaslMs), ("first query", t.FirstQueryMs) };
        return p.Where(x => x.Item2 is not null).OrderByDescending(x => x.Item2).Select(x => x.Item1).FirstOrDefault() ?? "-";
    }

    // ======================================================================================= T1
    private sealed record Attempt(string Profile, int IdleMin, int Rep);
    private sealed record AttemptResult(Attempt A, string Outcome, bool Failed, string? ExType);

    private static async Task<int> T1Async(Args a)
    {
        var idleMins = a.Ints("idle-min", "2,4,5,8,10,15,30,60,120");
        var profiles = a.List("profiles", "bp,customer");
        var repeat = a.Int("repeat", 3);
        var stagger = TimeSpan.FromSeconds(a.Int("stagger-sec", 20));
        var deadline = a.Str("deadline-kst", "23:30");
        var variant = Names.Check(a.Str("variant", "fresh"));
        var maxIdleArg = a.Str("customer-max-idle-ms", "keep");
        var loadVms = a.Int("load-vm-count", EnvInt("REPRO_LOAD_VM_COUNT"));
        a.EnsureAllUsed();
        TimeSpan? customerIdle = maxIdleArg == "keep" ? null : TimeSpan.FromMilliseconds(long.Parse(maxIdleArg));

        var conn = await ConnectionSource.ResolveAsync();
        var seeded = await SeededCountAsync(conn, variant);

        // One independent client per (profile, N, repetition), all concurrent. Starts are staggered, longest idle
        // first, so the sweep takes about max(N) + count x stagger instead of the sum of all idle times.
        var attempts = (from m in idleMins.OrderByDescending(x => x) from r in Enumerable.Range(1, repeat) from p in profiles select new Attempt(p, m, r)).ToList();
        var planned = attempts.Select((at, i) => stagger * i + TimeSpan.FromMinutes(at.IdleMin)).Max() + TimeSpan.FromMinutes(2);

        await using var run = new ReproRun("T1", string.Join("+", profiles));
        run.ApplyDeadline(deadline, planned);
        var describe = profiles.SelectMany(p => ClientProfile.Describe(ClientProfile.Parse(p, customerIdle).BuildSettings(conn))
            .Select(kv => new KeyValuePair<string, string>($"{p}.{kv.Key}", kv.Value)));
        await run.HeaderAsync($"{Names.Database}.{Names.Input(variant)}", a.All.Concat(describe).Append(new("seeded", seeded.ToString())), loadVms);

        var drv = new DriverEventLogger(run.Log, logCommands: true);
        // clientNo -> connIds of successful find commands, in order
        var finds = new ConcurrentDictionary<int, ConcurrentQueue<string>>();
        drv.CommandSucceeded += (clientNo, connId, cmd, _) => { if (cmd == "find") finds.GetOrAdd(clientNo, _ => new()).Enqueue(connId); };

        run.Log.Info($"{attempts.Count} attempts ({profiles.Length} profiles x {idleMins.Length} idle times x {repeat} reps), stagger {stagger.TotalSeconds:0} s, planned about {planned:hh\\:mm}.");
        var results = await Task.WhenAll(attempts.Select((at, i) => RunT1AttemptAsync(run, drv, finds, conn, at, customerIdle, variant, seeded, stagger * i)));

        // Summary per profile: first failing idle time vs the other profile's longest clean idle time.
        var failedAny = false;
        foreach (var p in profiles)
        {
            var mine = results.Where(r => r.A.Profile == p).ToList();
            var firstFail = mine.Where(r => r.Failed).Select(r => r.A.IdleMin).DefaultIfEmpty(-1).Min();
            if (firstFail < 0) continue;
            failedAny = true;
            var others = results.Where(r => r.A.Profile != p).ToList();
            var otherMaxClean = others.Where(r => !r.Failed).Select(r => r.A.IdleMin).DefaultIfEmpty(0).Max();
            var otherNote = others.Any(r => r.Failed) ? $"{otherMaxClean} (it also failed at other idle times)" : otherMaxClean.ToString();
            run.Log.Result(HumanFormat.T1Summary(firstFail.ToString(), p, otherNote));
        }
        if (!failedAny) run.Log.Result($"Idle threshold: no failures up to {idleMins.Max()} min with profile(s) {string.Join(", ", profiles)}.");

        var fails = results.Where(r => r.Failed).ToList();
        run.Footer(fails.Count > 0 ? Verdict.Reproduced : Verdict.NotReproduced,
            fails.Count > 0
                ? $"{fails.Count} idle reuse failure(s): " + string.Join("; ", fails.GroupBy(f => f.A.Profile).Select(g => $"{g.Key} from {g.Min(x => x.A.IdleMin)} min ({g.First().ExType})"))
                : $"no failure after idle up to {idleMins.Max()} min");
        return fails.Count > 0 ? 1 : 0;
    }

    private static async Task<AttemptResult> RunT1AttemptAsync(ReproRun run, DriverEventLogger drv, ConcurrentDictionary<int, ConcurrentQueue<string>> finds,
        string conn, Attempt at, TimeSpan? customerIdle, string variant, long seeded, TimeSpan startDelay)
    {
        try { await Task.Delay(startDelay, run.Ct); }
        catch (OperationCanceledException) { return new AttemptResult(at, "cancelled", false, null); }
        var profile = ClientProfile.Parse(at.Profile, customerIdle);
        var clientNo = TaskRunner.NextClientNo();
        var step = $"{at.Profile}/idle{at.IdleMin}m/rep{at.Rep}";
        var reqId = ReqIds.Random(seeded);
        using var client = new MongoClient(profile.BuildSettings(conn, drv.Configure(clientNo, step)));
        var coll = client.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(variant));
        var filter = new BsonDocument("ReqId", reqId);
        Interlocked.Increment(ref run.Attempts);

        // 1. connect + first query
        var sw = Stopwatch.StartNew();
        try
        {
            await coll.Find(filter).Project(new BsonDocument("_id", 0)).Limit(1).FirstOrDefaultAsync(run.Ct);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref run.Fail);
            run.Log.Event(ReproEvent.FromException("t1.first", ex, sw.Elapsed.TotalMilliseconds, step: step, reqId: reqId));
            run.Log.Fail($"[{step}] First query failed after {HumanFormat.Ms(sw.Elapsed.TotalMilliseconds)} ms with {ex.GetType().Name}/{ReproEvent.Innermost(ex)?.GetType().Name ?? "-"}; attempt skipped.");
            return new AttemptResult(at, "first-failed", false, ex.GetType().Name);
        }
        var firstMs = sw.Elapsed.TotalMilliseconds;
        var conn1 = LastFind(finds, clientNo) ?? "?";
        run.Log.Event(new ReproEvent { Phase = "t1.first", Ok = true, DurationMs = firstMs, Step = step, ReqId = reqId, ConnId = conn1 });
        run.Log.Info($"[{step}] " + HumanFormat.T1Connected(conn1, DateTime.UtcNow, firstMs, at.IdleMin));

        // 2. idle
        try { await Task.Delay(TimeSpan.FromMinutes(at.IdleMin), run.Ct); }
        catch (OperationCanceledException) { return new AttemptResult(at, "cancelled", false, null); }

        // 3. FindOne on the same client
        sw.Restart();
        try
        {
            await coll.Find(filter).Project(new BsonDocument("_id", 0)).Limit(1).FirstOrDefaultAsync(run.Ct);
            var ms = sw.Elapsed.TotalMilliseconds;
            var conn2 = LastFind(finds, clientNo) ?? "?";
            Interlocked.Increment(ref run.Ok);
            var extra = new Dictionary<string, object?> { ["idleMin"] = at.IdleMin, ["prevConnId"] = conn1 };
            if (conn2 != conn1)
            {
                run.Log.Event(new ReproEvent { Phase = "t1.afterIdle", Ok = true, DurationMs = ms, Step = step, ReqId = reqId, ConnId = conn2, Message = "reconnected", Extra = extra });
                run.Log.Warn($"[{step}] " + HumanFormat.T1AfterReconnected(at.IdleMin, conn1, conn2));
                return new AttemptResult(at, "reconnected", false, null);
            }
            run.Log.Event(new ReproEvent { Phase = "t1.afterIdle", Ok = true, DurationMs = ms, Step = step, ReqId = reqId, ConnId = conn2, Extra = extra });
            run.Log.Info($"[{step}] " + HumanFormat.T1AfterOk(at.IdleMin, conn1, ms));
            return new AttemptResult(at, "ok", false, null);
        }
        catch (Exception ex)
        {
            var ms = sw.Elapsed.TotalMilliseconds;
            Interlocked.Increment(ref run.Fail);
            var inner = ReproEvent.Innermost(ex)?.GetType().Name ?? "-";
            run.Log.Event(ReproEvent.FromException("t1.afterIdle", ex, ms, step: step, reqId: reqId, connId: conn1));
            run.Log.Fail($"[{step}] " + HumanFormat.T1AfterFailed(at.IdleMin, conn1, ms, ex.GetType().Name, inner));
            return new AttemptResult(at, "failed", FailureKinds.IsTarget(ex), $"{ex.GetType().Name}/{inner}");
        }
    }

    private static string? LastFind(ConcurrentDictionary<int, ConcurrentQueue<string>> finds, int clientNo) =>
        finds.TryGetValue(clientNo, out var q) ? q.LastOrDefault() : null;

    // ======================================================================================= helpers
    internal static async Task<long> SeededCountAsync(string conn, string variant)
    {
        try
        {
            var s = ClientProfile.Parse("bp").BuildSettings(conn);
            s.ServerSelectionTimeout = TimeSpan.FromSeconds(20);
            using var c = new MongoClient(s);
            return await Meta.GetAsync(c, Meta.SeedKey(variant));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not read seeded count ({ex.GetType().Name}); using random ReqIds.");
            return 0;
        }
    }

    internal static int EnvInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : 0;
}
