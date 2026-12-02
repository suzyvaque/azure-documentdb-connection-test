using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Driver;
using Repro.Common.Logging;
using Repro.Common.Probe;
using Repro.Common.Stats;
using Repro.Common.Tasks;

namespace Repro.Load;

public static partial class Program
{
    // ======================================================================================= T4
    /// <summary>
    /// Hold pools open, stay idle N hours, then per variant and rate level: (1) reuse every held client once
    /// (stale connections -> EndOfStream?), (2) launch new tasks at the per-VM share of the target rate for
    /// burst-sec seconds; a raw-share of launches are RawProbe connections that give the phase breakdown.
    /// </summary>
    private static async Task<int> T4Async(Args a)
    {
        var idleMins = a.Ints("idle-min", "30");
        var heldClients = a.Int("held-clients", 32);
        var rates = a.Ints("rates", "50,170,300");
        var burstSec = a.Int("burst-sec", 60);
        var variants = a.List("variants", "fresh,aged").Select(Names.Check).ToArray();
        // Client-side TIME_WAIT (120 s on Windows) must clear between bursts: 150 conn/s/VM x 60 s = 9,000 ports.
        var pause = TimeSpan.FromSeconds(a.Int("pause-sec", 150));
        // 1.0 = every new connection is a raw full handshake that is closed afterwards. Driver tasks (< 1.0) use per-client
        // clusters that MongoClient.Dispose() does not release in 3.11.1, so they exhaust CLIENT ports at high rates.
        var rawShare = a.Dbl("raw-share", 1.0);
        var calc = TimeSpan.FromMilliseconds(a.Int("calc-ms", 200));
        var startAt = a.StrOrNull("start-at");
        var baselineP99 = a.Dbl("baseline-p99-ms", 0);
        var profile = ClientProfile.Parse(a.Str("profile", "customer"));
        var loadVms = Math.Max(1, a.Int("load-vm-count", Math.Max(1, EnvInt("REPRO_LOAD_VM_COUNT"))));
        var deadline = a.Str("deadline-kst", "23:30");
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync();
        await using var run = new ReproRun("T4", profile.Name);
        var burstBlock = TimeSpan.FromSeconds((burstSec + pause.TotalSeconds) * rates.Length * variants.Length);
        run.ApplyDeadline(deadline, idleMins.Aggregate(TimeSpan.Zero, (acc, m) => acc + TimeSpan.FromMinutes(m) + burstBlock));
        await run.HeaderAsync($"{Names.Database}.calc_input_{string.Join("+", variants)}", a.All.Concat(ClientProfile.Describe(profile.BuildSettings(conn))), loadVms);

        var drv = new DriverEventLogger(run.Log);
        var opens = new ConcurrentQueue<(long Tick, double Ms)>();
        drv.ConnectionOpened += (_, _, ms) => opens.Enqueue((Stopwatch.GetTimestamp(), ms));
        var seeded = new Dictionary<string, long>();
        foreach (var v in variants) seeded[v] = await SeededCountAsync(conn, v);

        var runner = new TaskRunner(conn, profile, run.Log, drv, new TaskOptions { CalcDuration = calc, Dispose = true, LogOperations = false, SharedClusterKey = false });
        var probe = new RawProbe(conn, profile.BuildSettings(conn).ConnectTimeout);
        var targetFailures = 0;
        var resultsSummary = new List<string>();
        var firstPeriod = true;

        foreach (var idleMin in idleMins)
        {
            if (run.Ct.IsCancellationRequested) break;
            var idleHours = idleMin / 60.0;
            // 1. Held pools: one client per slot with an open (idle) pooled connection (new pools for every idle period).
            var held = new List<(MongoClient Client, IMongoCollection<BsonDocument> Coll, string Variant)>();
            for (var i = 0; i < heldClients; i++)
            {
                var v = variants[i % variants.Length];
                var c = new MongoClient(profile.BuildSettings(conn, drv.Configure(TaskRunner.NextClientNo(), $"held{i}")));
                var coll = c.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(v));
                try { await coll.Find(new BsonDocument("ReqId", ReqIds.Random(seeded[v]))).Limit(1).FirstOrDefaultAsync(run.Ct); }
                catch (Exception ex) { run.Log.Event(ReproEvent.FromException("t4.heldOpen", ex, step: $"held{i}")); }
                held.Add((c, coll, v));
            }
            run.Log.Info($"Holding {held.Count} clients with open pooled connections idle for {idleHours.ToString("0.##", CultureInfo.InvariantCulture)} h.");

            // 2. Idle
            try { await Task.Delay(TimeSpan.FromHours(idleHours), run.Ct); } catch (OperationCanceledException) { }

            // Optional synchronized start across load VMs (clocks are NTP-synced; offset is in the header).
            if (firstPeriod && startAt is not null && DateTime.TryParse(startAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
            {
                var wait = at - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) { run.Log.Info($"Waiting {wait.TotalSeconds:0} s for synchronized start."); try { await Task.Delay(wait, run.Ct); } catch (OperationCanceledException) { } }
            }

            firstPeriod = false;

            foreach (var v in variants)
            {
                foreach (var rate in rates)
                {
                    if (run.Ct.IsCancellationRequested) break;
                    var perVm = Math.Max(1, (int)Math.Round((double)rate / loadVms));
                    var planned = perVm * burstSec;
                    run.Log.Info(HumanFormat.T4Start(idleHours, rate, planned * loadVms, loadVms, v == "aged" ? "aged" : "fresh"));

                    var failures = new ConcurrentBag<Exception>();
                    var rawResults = new ConcurrentBag<RawProbeResult>();
                    var burstStart = Stopwatch.GetTimestamp();

                    // (1) stale reuse of held clients (only on the first rate level of each variant they are really idle)
                    var heldTasks = held.Where(h => h.Variant == v).Select(h => Task.Run(async () =>
                    {
                        var sw = Stopwatch.StartNew();
                        Interlocked.Increment(ref run.Attempts);
                        try
                        {
                            await h.Coll.Find(new BsonDocument("ReqId", ReqIds.Random(seeded[v]))).Limit(1).FirstOrDefaultAsync(run.Ct);
                            Interlocked.Increment(ref run.Ok);
                            run.Log.Event(new ReproEvent { Phase = "t4.heldReuse", Step = $"{v}/{rate}", Ok = true, DurationMs = sw.Elapsed.TotalMilliseconds });
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref run.Fail);
                            failures.Add(ex);
                            run.Log.Event(ReproEvent.FromException("t4.heldReuse", ex, sw.Elapsed.TotalMilliseconds, step: $"{v}/{rate}"));
                        }
                    })).ToList();

                    // (2) paced new connections
                    var launched = new List<Task>();
                    var pace = Stopwatch.StartNew();
                    for (var i = 0; i < planned && !run.Ct.IsCancellationRequested; i++)
                    {
                        var due = TimeSpan.FromSeconds((double)i / perVm);
                        var ahead = due - pace.Elapsed;
                        if (ahead > TimeSpan.FromMilliseconds(1)) await Task.Delay(ahead);
                        var useRaw = Random.Shared.NextDouble() < rawShare;
                        var n = i;
                        launched.Add(Task.Run(async () =>
                        {
                            Interlocked.Increment(ref run.Attempts);
                            var reqId = ReqIds.Random(seeded[v]);
                            if (useRaw)
                            {
                                var r = await probe.RunAsync(Names.Database, Names.Input(v), reqId, run.Ct);
                                if (r.FailedPhase is not null && run.Ct.IsCancellationRequested) return;
                                rawResults.Add(r);
                                Repro.Load.ProbeLog.Log(run.Log, r, reqId, $"{v}/{rate}/raw{n}");
                                if (r.FailedPhase is null) Interlocked.Increment(ref run.Ok); else { Interlocked.Increment(ref run.Fail); failures.Add(r.Error!); }
                            }
                            else
                            {
                                var r = await runner.RunAsync($"{v}/{rate}/t{n}", v, reqId, run.Ct);
                                if (r.FailedPhase == "cancelled") return;
                                if (r.Ok) Interlocked.Increment(ref run.Ok); else { Interlocked.Increment(ref run.Fail); failures.Add(r.Error!); }
                            }
                        }));
                    }
                    var launchSeconds = pace.Elapsed.TotalSeconds;
                    await Task.WhenAll(heldTasks.Concat(launched));

                    // Stats
                    var windowOpens = opens.Where(o => o.Tick >= burstStart).Select(o => o.Ms).ToList();
                    while (opens.TryDequeue(out _)) { }
                    var rawOk = rawResults.Where(r => r.FailedPhase is null).ToList();
                    var connectMs = windowOpens.Concat(rawOk.Select(r => (r.Timings.TcpMs ?? 0) + (r.Timings.TlsMs ?? 0) + (r.Timings.HelloMs ?? 0) + (r.Timings.SaslMs ?? 0))).ToList();
                    var achieved = (windowOpens.Count + rawOk.Count) / Math.Max(1, launchSeconds);
                    var (p50, p99, max) = Percentiles.Summary(connectMs);
                    var slowest = SlowestPhaseP99(rawResults);
                    var probeP99 = Percentiles.Of(rawOk.Select(r => r.Timings.TotalMs ?? 0).ToList(), 99);
                    var breakdown = string.Join(", ", failures.GroupBy(ExName).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} x{g.Count()}"));
                    targetFailures += failures.Count(IsTarget);

                    run.Log.Event(new ReproEvent
                    {
                        Phase = "t4.burst",
                        Step = $"{v}/{rate}",
                        Ok = failures.IsEmpty,
                        Extra = new Dictionary<string, object?>
                        {
                            ["variant"] = v,
                            ["targetTotal"] = rate,
                            ["targetPerVm"] = perVm,
                            ["achievedPerVm"] = achieved,
                            ["planned"] = planned,
                            ["launchSeconds"] = launchSeconds,
                            ["connectP50"] = p50,
                            ["connectP99"] = p99,
                            ["connectMax"] = max,
                            ["slowestPhase"] = slowest,
                            ["failures"] = failures.Count,
                            ["breakdown"] = breakdown,
                            ["probeP99"] = probeP99,
                            ["baselineP99"] = baselineP99,
                            ["rawSamples"] = rawResults.Count,
                        },
                    });
                    var line = HumanFormat.T4Result(achieved, perVm, p50, p99, max, slowest, failures.Count, breakdown, probeP99, baselineP99);
                    run.Log.Human(failures.IsEmpty && achieved >= 0.9 * perVm ? Level.RESULT : Level.WARN, line);
                    if (achieved < 0.9 * perVm) run.Log.Warn($"Achieved {achieved:0.0} conn/s is below 90% of the per-VM target {perVm}: consider more load VMs (scripts/add-load-vm.ps1) if this VM's CPU is high.");
                    resultsSummary.Add($"idle {idleMin}m {v}@{rate}: {failures.Count} fail");

                    try { await Task.Delay(pause, run.Ct); } catch (OperationCanceledException) { }
                }
            }

            foreach (var h in held) { try { h.Client.Dispose(); } catch { } }
        }

        run.Footer(targetFailures > 0 ? Verdict.Reproduced : run.Attempts > 0 ? Verdict.NotReproduced : Verdict.Inconclusive,
            $"{targetFailures} connection-type failure(s); {string.Join("; ", resultsSummary)}");
        return targetFailures > 0 ? 1 : 0;
    }

    private static string SlowestPhaseP99(IEnumerable<RawProbeResult> results)
    {
        var list = results.ToList();
        if (list.Count == 0) return "n/a (no raw samples)";
        var failed = list.Where(r => r.FailedPhase is not null).GroupBy(r => r.FailedPhase!).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (failed is not null) return $"{failed.Key} (failures)";
        var phases = new (string Name, Func<PhaseTimings, double?> Get)[]
        {
            ("DNS", t => t.DnsMs), ("TCP", t => t.TcpMs), ("TLS", t => t.TlsMs), ("hello", t => t.HelloMs), ("SASL", t => t.SaslMs), ("first query", t => t.FirstQueryMs),
        };
        return phases.Select(p => (p.Name, P99: Percentiles.Of(list.Select(r => p.Get(r.Timings) ?? 0).ToList(), 99)))
            .OrderByDescending(x => x.P99).Select(x => $"{x.Name} (p99 {HumanFormat.Ms(x.P99)} ms)").First();
    }
}

internal static class ProbeLog
{
    public static void Log(ReproLog log, RawProbeResult r, string reqId, string step)
    {
        var t = r.Timings;
        log.Event(new ReproEvent
        {
            Phase = "t4.rawProbe",
            Step = step,
            Ok = r.FailedPhase is null,
            DurationMs = t.TotalMs,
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
            },
        });
    }
}
