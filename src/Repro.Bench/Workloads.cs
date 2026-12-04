using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Driver;
using Repro.Common.Logging;
using Repro.Common.Tasks;

namespace Repro.Bench;

/// <summary>H5-H9: read / write / customer-task / noisy-neighbour / hot-document workloads.</summary>
public static class Workloads
{
    private static readonly BsonDocument FindProjection = new() { { "_id", 0 }, { "ReqId", 1 }, { "CreatedAt", 1 } };

    private static (int[] Levels, TimeSpan Step, TimeSpan Settle, TimeSpan Warmup) RampArgs(Args a, string levels) =>
        (a.Ints("levels", levels), TimeSpan.FromSeconds(a.Int("step-sec", 120)), TimeSpan.FromSeconds(a.Int("settle-sec", 15)), TimeSpan.FromSeconds(a.Int("warmup-sec", 60)));

    private static KeyValuePair<string, string>[] Describe((int[] Levels, TimeSpan Step, TimeSpan Settle, TimeSpan Warmup) r) =>
        [new("levels", string.Join(",", r.Levels)), new("stepSec", r.Step.TotalSeconds.ToString()), new("settleSec", r.Settle.TotalSeconds.ToString()), new("warmupSec", r.Warmup.TotalSeconds.ToString())];

    // ------------------------------------------------------------------ H5
    public static async Task<int> H5Async(Args a)
    {
        var variant = a.Str("variant", "cold");
        if (variant is not ("cold" or "hot")) throw new ArgumentException("--variant cold|hot");
        var hotDocs = a.Int("hot-docs", 20_000);
        var r = RampArgs(a, "64,128,256,512,1024,2048");
        await using var b = await Bench.StartAsync("H5", a, Describe(r).Append(new("variant", variant)).Append(new("hotDocs", hotDocs.ToString()))).ConfigureAwait(false);
        using var c = b.Client(r.Levels.Max());
        var coll = Bench.Coll(c, Names.Input("aged"));
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        if (seeded < hotDocs) throw new InvalidOperationException($"Only {seeded} documents seeded.");
        Func<string> next = variant == "hot" ? () => ReqIds.For(Random.Shared.NextInt64(hotDocs)) : () => ReqIds.Random(seeded);
        await Ramp.ClosedLoopAsync(b, variant, r.Levels, r.Step, r.Settle, async (_, ct) =>
            await coll.Find(new BsonDocument("ReqId", next())).Project(FindProjection).Limit(1).FirstOrDefaultAsync(ct).ConfigureAwait(false),
            warmup: r.Warmup).ConfigureAwait(false);
        b.Run.Footer(Verdict.NotReproduced, $"H5 {variant} done");
        return 0;
    }

    // ------------------------------------------------------------------ H6
    public const string Scratch = "bench_scratch";

    public static async Task<int> H6Async(Args a)
    {
        var variant = a.Str("variant", "update");
        if (variant is not ("update" or "insert")) throw new ArgumentException("--variant update|insert");
        var r = RampArgs(a, variant == "update" ? "64,128,256,512,1024,2048" : "16,32,64,128,256,512");
        await using var b = await Bench.StartAsync("H6", a, Describe(r).Append(new("variant", variant))).ConfigureAwait(false);
        using var c = b.Client(r.Levels.Max());
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        var db = c.GetDatabase(Names.Database);
        if (variant == "update")
        {
            var output = db.GetCollection<BsonDocument>(Names.Output("aged"));
            await Ramp.ClosedLoopAsync(b, variant, r.Levels, r.Step, r.Settle, async (_, ct) =>
                await output.UpdateOneAsync(new BsonDocument("ReqId", ReqIds.Random(seeded)),
                    new BsonDocument("$set", new BsonDocument { { "Status", "bench" }, { "Result", new string('u', 220) }, { "UpdatedAt", DateTime.UtcNow } }),
                    cancellationToken: ct).ConfigureAwait(false),
                warmup: r.Warmup).ConfigureAwait(false);
        }
        else
        {
            // One scratch collection per load VM, dropped and recreated before every step: the data written stays bounded by one
            // step (~rate x 135 s x 47 KB) instead of the whole ramp (on day 3 a 2-VM ramp filled DocumentDB's 512 GB -> read-only).
            var scratchName = $"{Scratch}_{Environment.MachineName.ToLowerInvariant().Replace('-', '_')}";
            var scratch = db.GetCollection<BsonDocument>(scratchName);
            async Task Reset()
            {
                await db.DropCollectionAsync(scratchName, b.Ct).ConfigureAwait(false);
                await db.CreateCollectionAsync(scratchName, cancellationToken: b.Ct).ConfigureAwait(false);
            }
            var gen = new PayloadGenerator(PayloadGenerator.Mode.Fixed);
            try
            {
                await Ramp.ClosedLoopAsync(b, variant, r.Levels, r.Step, r.Settle, async (_, ct) =>
                    await scratch.InsertOneAsync(gen.InputDoc(Guid.NewGuid().ToString()), cancellationToken: ct).ConfigureAwait(false),
                    warmup: r.Warmup, beforeEachStep: Reset,
                    more: (_, s) => new Dictionary<string, object?> { ["mbPerSec"] = Math.Round(s.OpsPerSec * 47.0 / 1024, 1) }).ConfigureAwait(false);
            }
            finally
            {
                // Storage is limited: never leave the scratch data behind.
                await db.DropCollectionAsync(scratchName).ConfigureAwait(false);
                b.Log.Info($"H6: dropped {scratchName}.");
            }
        }
        b.Run.Footer(Verdict.NotReproduced, $"H6 {variant} done");
        return 0;
    }

    // ------------------------------------------------------------------ H7
    public static async Task<int> H7Async(Args a)
    {
        var slots = a.Ints("levels", "176");
        var step = TimeSpan.FromSeconds(a.Int("step-sec", 180));
        var calc = TimeSpan.FromMilliseconds(a.Int("calc-ms", 200));
        await using var b = await Bench.StartAsync("H7", a, [new("slots", string.Join(",", slots)), new("stepSec", step.TotalSeconds.ToString()), new("calcMs", calc.TotalMilliseconds.ToString())]).ConfigureAwait(false);
        using (var c = b.Client(2))
        {
            var seeded = await b.SeededAsync(c).ConfigureAwait(false);
            // Customer task: new MongoClient per task (identical settings -> one shared driver cluster per process), retry pipeline,
            // FindOne + 2 calculations + 2 updates. The shared pool is sized to the slot count so tasks don't queue on the client.
            var profile = new ClientProfile { Kind = ProfileKind.Customer, MaxPoolSize = slots.Max() };
            var runner = new TaskRunner(b.Conn, profile, b.Log, new DriverEventLogger(b.Log),
                new TaskOptions { CalcDuration = calc, Dispose = true, LogOperations = false, SharedClusterKey = true });
            var find = new LatencyHistogram();
            long taskNo = 0;
            await Ramp.ClosedLoopAsync(b, "task", slots, step, TimeSpan.FromSeconds(15), async (_, ct) =>
            {
                var id = Interlocked.Increment(ref taskNo);
                var r = await runner.RunAsync($"h7-{id}", "aged", ReqIds.Random(seeded), ct).ConfigureAwait(false);
                if (r.FailedPhase == "cancelled") throw new OperationCanceledException(ct);
                if (!r.Ok) throw new TaskFailedException(r.FailedPhase ?? "unknown", r.Error);
                if (r.FindOneMs is { } f) find.Record(f);
            },
            stopRule: false, warmup: TimeSpan.FromSeconds(30),
            more: (_, s) =>
            {
                // findOne percentiles cover the settle + measured window of this step (approximate by ~10 %).
                var snap = new Dictionary<string, object?>
                {
                    ["phases"] = new Dictionary<string, object?> { ["findOne"] = new Dictionary<string, object?> { ["p50Ms"] = Bench.R(find.Percentile(50)), ["p99Ms"] = Bench.R(find.Percentile(99)), ["p999Ms"] = Bench.R(find.Percentile(99.9)) } },
                    ["calcMsPerTask"] = calc.TotalMilliseconds * 2,
                    ["dbMsPerTaskAvg"] = Bench.R(s.Avg - calc.TotalMilliseconds * 2),
                };
                find = new LatencyHistogram();
                return snap;
            }).ConfigureAwait(false);
        }
        b.Run.Footer(Verdict.NotReproduced, "H7 done");
        return 0;
    }

    // ------------------------------------------------------------------ H8
    public static async Task<int> H8Async(Args a)
    {
        var inflight = a.Int("inflight", 256);
        var walkers = a.Int("walkers", 4);
        var step = TimeSpan.FromSeconds(a.Int("step-sec", 180));
        await using var b = await Bench.StartAsync("H8", a, [new("inflight", inflight.ToString()), new("walkers", walkers.ToString()), new("stepSec", step.TotalSeconds.ToString())]).ConfigureAwait(false);
        using var c = b.Client(inflight);
        using var w = b.Client(walkers, socketTimeout: TimeSpan.Zero);
        var coll = Bench.Coll(c, Names.Input("aged"));
        var wcoll = Bench.Coll(w, Names.Input("aged"));
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        Task Read(int _, CancellationToken ct) => coll.Find(new BsonDocument("ReqId", ReqIds.Random(seeded))).Project(FindProjection).Limit(1).FirstOrDefaultAsync(ct);

        var baseline = await Ramp.ClosedLoopAsync(b, "neighbour-baseline", [inflight], step, TimeSpan.FromSeconds(15), Read, stopRule: false, warmup: TimeSpan.FromSeconds(60)).ConfigureAwait(false);

        var walks = new LatencyHistogram();
        using var stopWalks = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
        var walkTasks = Enumerable.Range(0, walkers).Select(_ => Task.Run(async () =>
        {
            while (!stopWalks.IsCancellationRequested)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    await QueryShapes.RunAsync(wcoll, QueryShapes.For(seeded).Single(s => s.Name == "walk3"), null, stopWalks.Token).ConfigureAwait(false);
                    walks.Record(sw.Elapsed.TotalMilliseconds);
                }
                catch (OperationCanceledException) when (stopWalks.IsCancellationRequested) { return; }
                catch (Exception ex) { walks.Error(ex); }
            }
        })).ToArray();
        var loaded = await Ramp.ClosedLoopAsync(b, "neighbour-with-walks", [inflight], step, TimeSpan.FromSeconds(15), Read, stopRule: false,
            more: (_, _) => new Dictionary<string, object?> { ["walkers"] = walkers, ["walksDone"] = walks.Count, ["walkP50Ms"] = Bench.R(walks.Percentile(50)), ["walkP99Ms"] = Bench.R(walks.Percentile(99)), ["walkErrors"] = walks.ErrorCount }).ConfigureAwait(false);
        stopWalks.Cancel();
        try { await Task.WhenAll(walkTasks).WaitAsync(TimeSpan.FromMinutes(3)).ConfigureAwait(false); } catch { }
        if (baseline.Count > 0 && loaded.Count > 0)
            b.Result("neighbour p99 with walks", "n/a", new Dictionary<string, object?>
            {
                ["baselineP99Ms"] = Bench.R(baseline[0].S.P99), ["withWalksP99Ms"] = Bench.R(loaded[0].S.P99),
                ["p99Ratio"] = Bench.R(loaded[0].S.P99 / baseline[0].S.P99),
                ["baselineOpsPerSec"] = Math.Round(baseline[0].S.OpsPerSec, 1), ["withWalksOpsPerSec"] = Math.Round(loaded[0].S.OpsPerSec, 1),
                ["walksDone"] = walks.Count, ["walkP50Ms"] = Bench.R(walks.Percentile(50)),
            });
        b.Run.Footer(Verdict.NotReproduced, "H8 done");
        return 0;
    }

    // ------------------------------------------------------------------ H9
    public const string Counters = "bench_counters";

    public static async Task<int> H9Async(Args a)
    {
        var levels = a.Ints("levels", "1,16,64,256");
        var docs = a.Int("docs", 10_000);
        var step = TimeSpan.FromSeconds(a.Int("step-sec", 60));
        await using var b = await Bench.StartAsync("H9", a, [new("levels", string.Join(",", levels)), new("docs", docs.ToString()), new("stepSec", step.TotalSeconds.ToString())]).ConfigureAwait(false);
        using var c = b.Client(levels.Max());
        var db = c.GetDatabase(Names.Database);
        await db.DropCollectionAsync(Counters, b.Ct).ConfigureAwait(false);
        var coll = db.GetCollection<BsonDocument>(Counters);
        await coll.InsertManyAsync(Enumerable.Range(0, docs).Select(i => new BsonDocument { { "_id", i }, { "n", 0L } }), cancellationToken: b.Ct).ConfigureAwait(false);
        try
        {
            foreach (var mode in new[] { "hot", "spread" })
            {
                var update = new BsonDocument("$inc", new BsonDocument("n", 1L));
                await Ramp.ClosedLoopAsync(b, mode, levels, step, TimeSpan.FromSeconds(10), async (_, ct) =>
                    await coll.UpdateOneAsync(new BsonDocument("_id", mode == "hot" ? 0 : Random.Shared.Next(docs)), update, cancellationToken: ct).ConfigureAwait(false),
                    stopRule: false, warmup: TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            var hot = await coll.Find(new BsonDocument("_id", 0)).FirstOrDefaultAsync(b.Ct).ConfigureAwait(false);
            b.Log.Info($"H9: hot document counter = {hot?["n"]} (no lost increments check: compare with the sum of hot-step ops in the events).");
        }
        finally { await db.DropCollectionAsync(Counters).ConfigureAwait(false); }
        b.Run.Footer(Verdict.NotReproduced, "H9 done");
        return 0;
    }
}

/// <summary>A customer task failed; ErrorKey becomes "task.{phase}:{inner type}".</summary>
public sealed class TaskFailedException(string phase, Exception? inner) : Exception($"task failed in {phase}", inner)
{
    public string FailedPhase { get; } = phase;
}
