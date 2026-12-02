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
using Repro.Common.Tasks;

namespace Repro.Load;

public static partial class Program
{
    private const string Usage = """
        Repro.Load - T2 accumulation / T3 collection degradation / T4 Monday-morning burst (runs on vm-load-*)

          t2  [--slots 176] [--dispose true|false] [--profile customer|bp] [--variant fresh] [--calc-ms 2000]
              [--duration-min 0] [--stop-after-failure-min 30] [--log-ops false] [--load-vm-count N] [--deadline-kst 23:30|none] [--run-id ID]
              [--cluster-key shared|unique]  shared = identical settings -> one registry cluster (default);
              unique = distinct settings per client -> one cluster per client, never released by Dispose() in 3.11.1
              (use scripts\run-t2.ps1: reduced port range, collect-netstats, 3 h / 2 h caps, always reverts)
          t3  [--checkpoint-min 30] [--burst 50] [--checkpoints 0] [--target-ops 0] [--max-hours 6]
              [--profile customer|bp] [--load-vm-count N] [--deadline-kst 23:30|none]
              (run 'Repro.Aging churn --variant aged' in parallel to age the collection)
          t4  [--idle-min 30] [--held-clients 32] [--rates 50,170,300] [--burst-sec 60] [--variants fresh,aged]
              [--pause-sec 150] [--raw-share 1.0] [--deadline-kst 23:30|none] [--calc-ms 200] [--start-at <UTC ISO>] [--baseline-p99-ms X]
              [--profile customer|bp] [--load-vm-count N]    rates are TOTAL targets, divided by --load-vm-count

          t5  [--variants fresh,aged] [--scan-concurrency 1,4,16] [--min-phase-min 5] [--give-up-min 5]
              [--probe-interval-ms 500] [--shape-workers 16] [--shape-sec 120] [--steps 1,2,3,4] [--cap-sec N] [--deadline-kst 23:30|none]
              capability: query shape vs cost (exact / type mismatch / index walks / sort _id / skip / full scan),
              server time cap, heavy-query impact on indexed reads and handshakes, shape before/after

        Connection string: MONGO_CONN or Key Vault (REPRO_KV_NAME). Logs: REPRO_LOG_ROOT or L:\repro-logs.
        """;

    public static async Task<int> Main(string[] argv)
    {
        ThreadPool.SetMinThreads(512, 512);
        Args a;
        try { a = new Args(argv); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); Console.Error.WriteLine(Usage); return 2; }
        try
        {
            return a.Command switch
            {
                "t2" => await T2Async(a),
                "t3" => await T3Async(a),
                "t4" => await T4Async(a),
                "t5" => await T5Async(a),
                _ => Help(),
            };
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }

    private static int Help() { Console.WriteLine(Usage); return 2; }

    internal static int EnvInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : 0;

    internal static bool IsTarget(Exception? ex) => FailureKinds.IsTarget(ex);

    internal static string ExName(Exception ex) => $"{ex.GetType().Name}/{ReproEvent.Innermost(ex)?.GetType().Name ?? "-"}";

    // ======================================================================================= T2
    private static async Task<int> T2Async(Args a)
    {
        var slots = a.Int("slots", 176);
        var dispose = a.Bool("dispose", true);
        var profile = ClientProfile.Parse(a.Str("profile", "customer"));
        var variant = Names.Check(a.Str("variant", "fresh"));
        var calc = TimeSpan.FromMilliseconds(a.Int("calc-ms", 2000));
        var duration = TimeSpan.FromMinutes(a.Int("duration-min", 0));
        var logOps = a.Bool("log-ops", false);
        var stopAfterFailure = TimeSpan.FromMinutes(a.Int("stop-after-failure-min", 30));
        var deadline = a.Str("deadline-kst", "23:30");
        var runId = a.StrOrNull("run-id");
        var clusterKey = a.Str("cluster-key", "shared");
        if (clusterKey is not ("shared" or "unique")) throw new ArgumentException("--cluster-key must be shared or unique.");
        var loadVms = a.Int("load-vm-count", EnvInt("REPRO_LOAD_VM_COUNT"));
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync();
        var seeded = await SeededCountAsync(conn, variant);
        await using var run = new ReproRun("T2", profile.Name, runId: runId);
        run.ApplyDeadline(deadline, duration > TimeSpan.Zero ? duration : null);
        await run.HeaderAsync($"{Names.Database}.{Names.Input(variant)}", a.All.Concat(ClientProfile.Describe(profile.BuildSettings(conn)))
            .Append(new("seeded", seeded.ToString())).Append(new("ephemeralRange", $"{HostStats.EphemeralRange().Start}/{HostStats.EphemeralRange().Count}")), loadVms);

        var drv = new DriverEventLogger(run.Log);
        var runner = new TaskRunner(conn, profile, run.Log, drv, new TaskOptions { CalcDuration = calc, Dispose = dispose, LogOperations = logOps, SharedClusterKey = clusterKey == "shared" });
        long done = 0, errors = 0, taskNo = 0, targetFails = 0;
        var firstFailureLogged = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(run.Ct);
        if (duration > TimeSpan.Zero) stop.CancelAfter(duration);

        var workers = Enumerable.Range(0, slots).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var n = Interlocked.Increment(ref taskNo);
                var r = await runner.RunAsync($"t{n}", variant, ReqIds.Random(seeded), stop.Token);
                if (r.FailedPhase == "cancelled") break;
                Interlocked.Increment(ref run.Attempts);
                if (r.Ok) { Interlocked.Increment(ref run.Ok); Interlocked.Increment(ref done); continue; }
                Interlocked.Increment(ref run.Fail);
                Interlocked.Increment(ref errors);
                if (IsTarget(r.Error)) Interlocked.Increment(ref targetFails);
                if (Interlocked.Exchange(ref firstFailureLogged, 1) == 0)
                {
                    if (stopAfterFailure > TimeSpan.Zero)
                    {
                        stop.CancelAfter(stopAfterFailure);
                        run.Log.Warn($"First failure: the run stops in {stopAfterFailure.TotalMinutes:0} min.");
                    }
                    var tcp = HostStats.Tcp();
                    run.Log.Fail(HumanFormat.T2FirstFailure(DateTime.UtcNow, run.Elapsed.Elapsed, r.Error!.GetType().Name,
                        ReproEvent.Innermost(r.Error)?.GetType().Name ?? "-", r.FailedPhase ?? "-", HumanFormat.Pct(tcp.EphemeralInUse, tcp.EphemeralMax), tcp.Established));
                }
            }
        })).ToList();

        // Per-minute monitor (off the test path).
        var monitor = Task.Run(async () =>
        {
            using var serverClient = MonitorClient(conn);
            long lastDone = 0, lastErr = 0;
            var closeWaitHistory = new List<int>();
            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromMinutes(1), stop.Token); } catch (OperationCanceledException) { break; }
                var tcp = HostStats.Tcp();
                var (handles, threads) = HostStats.ProcessCounters();
                var d = Interlocked.Read(ref done); var e = Interlocked.Read(ref errors);
                var errMin = e - lastErr;
                closeWaitHistory.Add(tcp.CloseWait);
                var serverConns = await ServerConnectionsAsync(serverClient);
                var pct = HumanFormat.Pct(tcp.EphemeralInUse, tcp.EphemeralMax);
                var growingCloseWait = closeWaitHistory.Count > 10 && tcp.CloseWait > closeWaitHistory[^11] && tcp.CloseWait > 0;
                var level = pct > 70 || growingCloseWait || errMin > 0 ? Level.WARN : Level.INFO;
                run.Log.Human(level, HumanFormat.T2Minute(d, d - lastDone, TaskRunner.LiveClients, tcp.Established, tcp.TimeWait, tcp.CloseWait,
                    tcp.EphemeralInUse, tcp.EphemeralMax, handles, threads, errMin));
                run.Log.Event(new ReproEvent
                {
                    Phase = "t2.minute",
                    Ok = errMin == 0,
                    Extra = new Dictionary<string, object?>
                    {
                        ["tasksDone"] = d,
                        ["tasksPerMin"] = d - lastDone,
                        ["liveClients"] = TaskRunner.LiveClients,
                        ["established"] = tcp.Established,
                        ["timeWait"] = tcp.TimeWait,
                        ["closeWait"] = tcp.CloseWait,
                        ["toDocDb"] = tcp.ToDocDb,
                        ["ephemeralInUse"] = tcp.EphemeralInUse,
                        ["ephemeralMax"] = tcp.EphemeralMax,
                        ["ephemeralPct"] = pct,
                        ["handles"] = handles,
                        ["threads"] = threads,
                        ["errorsLastMin"] = errMin,
                        ["serverConnections"] = serverConns,
                        ["connOpened"] = drv.Opened,
                        ["connOpenFailed"] = drv.OpenFailed,
                        ["workingSetMb"] = Environment.WorkingSet / (1024 * 1024),
                    },
                });
                if (pct > 70) run.Log.Warn($"Ephemeral ports at {pct}% of the dynamic range.");
                if (growingCloseWait) run.Log.Warn($"CLOSE_WAIT still growing after 10 min ({closeWaitHistory[^11]} -> {tcp.CloseWait}).");
                lastDone = d; lastErr = e;
            }
        });

        await Task.WhenAll(workers);
        stop.Cancel();
        await monitor;

        var fails = run.Fail;
        var d = dispose.ToString().ToLowerInvariant();
        var (verdict, reason) = targetFails > 0
            ? (Verdict.Reproduced, $"{targetFails} connection-type failure(s) of {fails} with dispose={d}, live MongoClients {TaskRunner.LiveClients}")
            : fails > 0
                ? (Verdict.Inconclusive, $"{fails} non-target failure(s) with dispose={d}; check task.failed events")
                : run.Ok > 0
                    ? (Verdict.NotReproduced, $"{run.Ok} tasks OK with dispose={d}, live MongoClients {TaskRunner.LiveClients}")
                    : (Verdict.Inconclusive, "no tasks completed");
        reason += $", cluster-key={clusterKey}";
        run.Footer(verdict, reason);
        return fails > 0 ? 1 : 0;
    }

    internal static MongoClient MonitorClient(string conn)
    {
        var s = ClientProfile.Parse("bp").BuildSettings(conn);
        s.MaxConnectionPoolSize = 2;
        s.ApplicationName = "repro-monitor";
        return new MongoClient(s);
    }

    /// <summary>Server-side current connections (serverStatus) or null if the server doesn't report it.</summary>
    internal static async Task<long?> ServerConnectionsAsync(IMongoClient c)
    {
        try
        {
            var r = await c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("serverStatus", 1));
            return r.TryGetValue("connections", out var cn) && cn.AsBsonDocument.TryGetValue("current", out var cur) ? cur.ToInt64() : null;
        }
        catch { return null; }
    }

    internal static async Task<long> SeededCountAsync(string conn, string variant)
    {
        try
        {
            using var c = MonitorClient(conn);
            return await Meta.GetAsync(c, Meta.SeedKey(variant));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not read seeded count ({ex.GetType().Name}); using random ReqIds.");
            return 0;
        }
    }
}
