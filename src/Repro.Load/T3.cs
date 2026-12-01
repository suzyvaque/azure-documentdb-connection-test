using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Driver;
using Repro.Common.Logging;
using Repro.Common.Stats;
using Repro.Common.Tasks;

namespace Repro.Load;

public static partial class Program
{
    // ======================================================================================= T3
    private static async Task<int> T3Async(Args a)
    {
        var every = TimeSpan.FromMinutes(a.Int("checkpoint-min", 30));
        var burst = a.Int("burst", 50);
        var maxCheckpoints = a.Int("checkpoints", 0);
        var targetOps = a.Dbl("target-ops", 0);
        var maxHours = a.Dbl("max-hours", 6);
        var deadline = a.Str("deadline-kst", "23:30");
        var profile = ClientProfile.Parse(a.Str("profile", "customer"));
        var loadVms = a.Int("load-vm-count", EnvInt("REPRO_LOAD_VM_COUNT"));
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync();
        await using var run = new ReproRun("T3", profile.Name);
        run.ApplyDeadline(deadline, TimeSpan.FromHours(maxHours));
        if (maxHours > 0) run.Cts.CancelAfter(TimeSpan.FromHours(maxHours));
        await run.HeaderAsync($"{Names.Database}.calc_input_aged vs calc_input_fresh", a.All.Concat(ClientProfile.Describe(profile.BuildSettings(conn))), loadVms);

        var drv = new DriverEventLogger(run.Log);
        using var admin = MonitorClient(conn);
        double maxRatio = 0;
        int totalExceptions = 0, total408 = 0, k = 0;
        var targetEx = 0;

        while (!run.Ct.IsCancellationRequested)
        {
            k++;
            var tick = Stopwatch.StartNew();
            var cumulativeOps = await SafeAsync(() => Meta.GetAsync(admin, Meta.OpsKey("aged")), 0L);
            var agedSize = await SafeAsync(async () => (await CollStats.GetAsync(admin, Names.Input("aged"))).Size, default(CollSize));
            var agedOutSize = await SafeAsync(async () => (await CollStats.GetAsync(admin, Names.Output("aged"))).Size, default(CollSize));
            var freshSize = await SafeAsync(async () => (await CollStats.GetAsync(admin, Names.Input("fresh"))).Size, default(CollSize));

            var stats = new Dictionary<string, BurstStats>();
            foreach (var v in Names.Variants)
            {
                var seeded = await SafeAsync(() => Meta.GetAsync(admin, Meta.SeedKey(v)), 0L);
                var (bs, exs) = await ProbeBurstAsync(run, drv, conn, profile, v, seeded, burst, $"checkpoint{k}");
                stats[v] = bs;
                targetEx += exs.Count(IsTarget);
                var explainId = ReqIds.Random(seeded);
                var explain = await SafeAsync(() => CollStats.ExplainFindOneAsync(admin, Names.Input(v), explainId), "n/a");
                run.Log.Event(new ReproEvent { Phase = "t3.explain", Step = $"checkpoint{k}/{v}", Ok = true, ReqId = explainId, Message = explain });
            }

            var ratio = stats["fresh"].P99 > 0 ? stats["aged"].P99 / stats["fresh"].P99 : 0;
            maxRatio = Math.Max(maxRatio, ratio);
            var ex = stats["aged"].Exceptions + stats["fresh"].Exceptions;
            var c408 = stats["aged"].Count408 + stats["fresh"].Count408;
            totalExceptions += ex; total408 += c408;

            run.Log.Event(new ReproEvent
            {
                Phase = "t3.checkpoint",
                Step = $"checkpoint{k}",
                Ok = ex == 0,
                Extra = new Dictionary<string, object?>
                {
                    ["checkpoint"] = k,
                    ["cumulativeOps"] = cumulativeOps,
                    ["agedSizeBytes"] = agedSize.SizeBytes,
                    ["agedStorageBytes"] = agedSize.StorageBytes,
                    ["agedIndexBytes"] = agedSize.IndexBytes,
                    ["agedOutputSizeBytes"] = agedOutSize.SizeBytes,
                    ["agedOutputStorageBytes"] = agedOutSize.StorageBytes,
                    ["freshSizeBytes"] = freshSize.SizeBytes,
                    ["freshStorageBytes"] = freshSize.StorageBytes,
                    ["agedP50"] = stats["aged"].P50,
                    ["agedP99"] = stats["aged"].P99,
                    ["agedMax"] = stats["aged"].Max,
                    ["aged408"] = stats["aged"].Count408,
                    ["agedExceptions"] = stats["aged"].Exceptions,
                    ["freshP50"] = stats["fresh"].P50,
                    ["freshP99"] = stats["fresh"].P99,
                    ["freshMax"] = stats["fresh"].Max,
                    ["fresh408"] = stats["fresh"].Count408,
                    ["freshExceptions"] = stats["fresh"].Exceptions,
                    ["p99Ratio"] = ratio,
                },
            });
            run.Log.Human(ratio > 2 || ex > 0 || c408 > 0 ? Level.WARN : Level.INFO,
                HumanFormat.T3Checkpoint(k, cumulativeOps, agedSize, stats["aged"], stats["fresh"]));

            if (maxCheckpoints > 0 && k >= maxCheckpoints) break;
            if (targetOps > 0 && cumulativeOps >= targetOps)
            {
                run.Log.Result($"Target cumulative ops {targetOps:0} reached ({cumulativeOps}); stopping T3.");
                break;
            }
            var wait = every - tick.Elapsed;
            if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, run.Ct); } catch (OperationCanceledException) { } }
        }

        var verdict = targetEx > 0 ? Verdict.Reproduced : run.Attempts > 0 ? Verdict.NotReproduced : Verdict.Inconclusive;
        run.Footer(verdict, $"{k} checkpoint(s), max aged/fresh p99 ratio {maxRatio:0.00}, exceptions {totalExceptions} (connection-type {targetEx}), 408 {total408}");
        return targetEx > 0 ? 1 : 0;
    }

    /// <summary>Simultaneous start of N tasks (new MongoClient each) doing FindOne by ReqId.</summary>
    private static async Task<(BurstStats Stats, List<Exception> Errors)> ProbeBurstAsync(ReproRun run, DriverEventLogger drv, string conn, ClientProfile profile,
        string variant, long seeded, int n, string step)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var durations = new System.Collections.Concurrent.ConcurrentBag<double>();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var c408 = 0;

        var tasks = Enumerable.Range(0, n).Select(i => Task.Run(async () =>
        {
            var clientNo = TaskRunner.NextClientNo();
            var reqId = ReqIds.Random(seeded);
            using var client = new MongoClient(profile.BuildSettings(conn, drv.Configure(clientNo, $"{step}/{variant}")));
            var coll = client.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(variant));
            var pipeline = profile.BuildRetryPipeline();
            await gate.Task;
            var sw = Stopwatch.StartNew();
            Interlocked.Increment(ref run.Attempts);
            try
            {
                await pipeline.ExecuteAsync(async t => await coll.Find(new BsonDocument("ReqId", reqId)).Project(new BsonDocument("_id", 0)).Limit(1).FirstOrDefaultAsync(t), run.Ct);
                durations.Add(sw.Elapsed.TotalMilliseconds);
                Interlocked.Increment(ref run.Ok);
                run.Log.Event(new ReproEvent { Phase = "t3.findOne", Step = $"{step}/{variant}", Ok = true, DurationMs = sw.Elapsed.TotalMilliseconds, ReqId = reqId });
            }
            catch (OperationCanceledException) when (run.Ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Interlocked.Increment(ref run.Fail);
                errors.Add(ex);
                if (TaskRunner.Is408(ex)) Interlocked.Increment(ref c408);
                run.Log.Event(ReproEvent.FromException("t3.findOne", ex, sw.Elapsed.TotalMilliseconds, step: $"{step}/{variant}", reqId: reqId));
            }
        })).ToList();

        await Task.Delay(200);
        gate.SetResult();
        await Task.WhenAll(tasks);
        var d = durations.ToList();
        var (p50, p99, max) = Percentiles.Summary(d);
        return (new BurstStats(p50, p99, max, c408, errors.Count, n), errors.ToList());
    }

    internal static async Task<T> SafeAsync<T>(Func<Task<T>> f, T fallback)
    {
        try { return await f(); } catch { return fallback; }
    }
}
