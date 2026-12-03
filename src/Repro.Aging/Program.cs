using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Logging;

namespace Repro.Aging;

public static class Program
{
    private const string Usage = """
        Repro.Aging - data model setup and collection aging (H3)

          setup     [--variants aged,fresh] [--shard true|false]   create calc_input_*/calc_output_*, shard on {ReqId: hashed} (unless --shard false), index {ReqId: 1}
          seed      --variant aged|fresh [--count 20000] [--payload fixed|dist] [--threads 16]
          churn     [--variant aged] [--target-ops 0] [--duration-min 360] [--insert-threads 8] [--update-threads 32]
                    [--payload fixed|dist] [--deadline-kst 23:30|none]
                    max-rate calc_input inserts + calc_output updates; cumulative ops go to repro_meta, so a stopped run
                    resumes the next day on the same *_aged collections until --target-ops is reached
          recreate  [--variant fresh]                   rename -> create -> shard -> index (the customer's workaround)
          collstats [--variants aged,fresh]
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
                "setup" => await SetupAsync(a),
                "seed" => await SeedAsync(a),
                "churn" => await ChurnAsync(a),
                "recreate" => await RecreateAsync(a),
                "collstats" => await CollStatsAsync(a),
                _ => Help(),
            };
        }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
    }

    private static int Help() { Console.WriteLine(Usage); return 2; }

    private static async Task<MongoClient> AdminClientAsync(int pool = 100)
    {
        var s = ClientProfile.Parse("bp").BuildSettings(await ConnectionSource.ResolveAsync());
        s.MaxConnectionPoolSize = pool;
        s.ApplicationName = "repro-aging";
        return new MongoClient(s);
    }

    // ------------------------------------------------------------------ setup
    private static async Task<int> SetupAsync(Args a)
    {
        var variants = a.List("variants", "aged,fresh").Select(Names.Check).ToArray();
        var shard = a.Bool("shard", true);
        a.EnsureAllUsed();
        await using var run = new ReproRun("AGING", "admin");
        await run.HeaderAsync(Names.Database, a.All.Append(new("cmd", "setup")), 0);
        using var c = await AdminClientAsync(4);
        foreach (var v in variants)
            foreach (var coll in new[] { Names.Input(v), Names.Output(v) })
                await CreateShardIndexAsync(run, c, coll, shard);
        run.Footer(run.Fail == 0 ? Verdict.NotReproduced : Verdict.Inconclusive, run.Fail == 0 ? "setup done" : $"{run.Fail} step(s) failed");
        return run.Fail == 0 ? 0 : 1;
    }

    internal static async Task CreateShardIndexAsync(ReproRun run, IMongoClient c, string coll, bool shard = true)
    {
        var db = c.GetDatabase(Names.Database);
        await StepAsync(run, $"create {coll}", async () =>
        {
            try { await db.CreateCollectionAsync(coll); }
            catch (MongoCommandException ex) when (ex.CodeName == "NamespaceExists" || ex.Code == 48) { }
        });
        if (shard) await StepAsync(run, $"shard {coll} on ReqId hashed", async () =>
        {
            try
            {
                await c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "shardCollection", $"{Names.Database}.{coll}" },
                    { "key", new BsonDocument("ReqId", "hashed") },
                });
            }
            catch (MongoCommandException ex) when (ex.Message.Contains("already", StringComparison.OrdinalIgnoreCase)) { }
            catch (MongoCommandException ex) when (ex.Code == 59 || ex.CodeName == "CommandNotFound" || ex.Code == 203 || ex.CodeName == "NoShardingEnabled")
            {
                // Self-managed MongoDB replica set (benchmark target): no sharding; the collection stays unsharded.
                run.Log.Info($"{coll}: not a sharded deployment ({ex.CodeName}); left unsharded.");
            }
        });
        await StepAsync(run, $"index {coll} {{ReqId:1}}", () =>
            db.GetCollection<BsonDocument>(coll).Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("ReqId", 1))));
    }

    private static async Task StepAsync(ReproRun run, string what, Func<Task> action)
    {
        var sw = Stopwatch.StartNew();
        run.Attempts++;
        try
        {
            await action();
            run.Ok++;
            run.Log.Event(new ReproEvent { Phase = "aging.step", Step = what, Ok = true, DurationMs = sw.Elapsed.TotalMilliseconds });
            run.Log.Info($"{what}: OK in {HumanFormat.Ms(sw.Elapsed.TotalMilliseconds)} ms.");
        }
        catch (Exception ex)
        {
            run.Fail++;
            run.Log.Event(ReproEvent.FromException("aging.step", ex, sw.Elapsed.TotalMilliseconds, step: what));
            run.Log.Fail($"{what}: FAILED with {ex.GetType().Name}: {Scrub.Text(ex.Message)}");
        }
    }

    // ------------------------------------------------------------------ seed
    private static async Task<int> SeedAsync(Args a)
    {
        var variant = Names.Check(a.Str("variant", "fresh"));
        var target = a.Int("count", 20_000);
        var mode = a.Str("payload", "fixed") == "dist" ? PayloadGenerator.Mode.Distribution : PayloadGenerator.Mode.Fixed;
        var threads = a.Int("threads", 16);
        a.EnsureAllUsed();

        await using var run = new ReproRun("AGING", "admin");
        await run.HeaderAsync($"{Names.Database}.{Names.Input(variant)}", a.All.Append(new("cmd", "seed")), 0);
        using var c = await AdminClientAsync(threads * 2);
        var db = c.GetDatabase(Names.Database);
        var input = db.GetCollection<BsonDocument>(Names.Input(variant));
        var output = db.GetCollection<BsonDocument>(Names.Output(variant));
        var gen = new PayloadGenerator(mode);

        var start = await Meta.GetAsync(c, Meta.SeedKey(variant));
        run.Log.Info($"Seeding {variant}: {start} -> {target} documents ({mode}).");
        long next = start - 1;
        const int batch = 50;
        var sw = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, threads), run.Ct, async (_, ct) =>
        {
            while (true)
            {
                var first = Interlocked.Add(ref next, batch) - batch + 1;
                if (first >= target) break;
                var ids = Enumerable.Range(0, (int)Math.Min(batch, target - first)).Select(i => ReqIds.For(first + i)).ToList();
                try
                {
                    await input.InsertManyAsync(ids.Select(gen.InputDoc), new InsertManyOptions { IsOrdered = false }, ct);
                    await output.InsertManyAsync(ids.Select(id => PayloadGenerator.OutputDoc(id, "new")), new InsertManyOptions { IsOrdered = false }, ct);
                    Interlocked.Add(ref run.Ok, ids.Count);
                }
                catch (MongoBulkWriteException ex) when (ex.WriteErrors.All(e => e.Category == ServerErrorCategory.DuplicateKey)) { }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref run.Fail);
                    run.Log.Event(ReproEvent.FromException("seed.batch", ex));
                }
            }
        });
        await Meta.SetAsync(c, Meta.SeedKey(variant), target);
        run.Attempts = run.Ok + run.Fail;
        run.Log.Result($"Seeded {variant} to {target} documents in {sw.Elapsed:hh\\:mm\\:ss} ({run.Fail} failed batch(es)).");
        run.Footer(run.Fail == 0 ? Verdict.NotReproduced : Verdict.Inconclusive, $"seed {variant} = {target}");
        return run.Fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ churn
    private static async Task<int> ChurnAsync(Args a)
    {
        var variant = Names.Check(a.Str("variant", "aged"));
        var duration = TimeSpan.FromMinutes(a.Int("duration-min", 360));
        var targetOps = a.Dbl("target-ops", 0);
        var deadline = a.Str("deadline-kst", "23:30");
        var insertThreads = a.Int("insert-threads", 8);
        var updateThreads = a.Int("update-threads", 32);
        var mode = a.Str("payload", "fixed") == "dist" ? PayloadGenerator.Mode.Distribution : PayloadGenerator.Mode.Fixed;
        var loadVms = a.Int("load-vm-count", int.TryParse(Environment.GetEnvironmentVariable("REPRO_LOAD_VM_COUNT"), out var lv) ? lv : 0);
        a.EnsureAllUsed();

        await using var run = new ReproRun("AGING", "admin");
        run.ApplyDeadline(deadline, duration);
        await run.HeaderAsync($"{Names.Database}.{Names.Input(variant)}+{Names.Output(variant)}", a.All.Append(new("cmd", "churn")), loadVms);
        using var c = await AdminClientAsync(insertThreads + updateThreads + 4);
        var db = c.GetDatabase(Names.Database);
        var input = db.GetCollection<BsonDocument>(Names.Input(variant));
        var output = db.GetCollection<BsonDocument>(Names.Output(variant));
        var gen = new PayloadGenerator(mode);

        // New ReqIds are appended after the seeded range so they stay findable by ReqIds.For(n).
        long seeded = await Meta.GetAsync(c, Meta.SeedKey(variant));
        var opsBefore = await Meta.GetAsync(c, Meta.OpsKey(variant));
        if (targetOps > 0 && opsBefore >= targetOps)
        {
            run.Log.Result($"Cumulative ops {opsBefore} already reached the target {targetOps:0}; nothing to do.");
            run.Footer(Verdict.NotReproduced, "target already reached");
            return 0;
        }
        run.Log.Info($"Resuming aging of {variant}: cumulative ops so far {opsBefore}{(targetOps > 0 ? $", target {targetOps:0}" : "")}.");
        long nextId = seeded;
        long inserts = 0, updates = 0, errors = 0, flushedOps = 0;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(run.Ct);
        stop.CancelAfter(duration);

        var workers = new List<Task>();
        for (var i = 0; i < insertThreads; i++)
            workers.Add(Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var n = Interlocked.Increment(ref nextId) - 1;
                    var id = ReqIds.For(n);
                    try
                    {
                        await input.InsertOneAsync(gen.InputDoc(id), cancellationToken: stop.Token);
                        await output.InsertOneAsync(PayloadGenerator.OutputDoc(id, "new"), cancellationToken: stop.Token);
                        Interlocked.Increment(ref inserts);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { Interlocked.Increment(ref errors); run.Log.Event(ReproEvent.FromException("churn.insert", ex, reqId: id)); }
                }
            }));
        for (var i = 0; i < updateThreads; i++)
            workers.Add(Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var id = ReqIds.Random(Math.Max(1, Interlocked.Read(ref nextId)));
                    try
                    {
                        await output.UpdateOneAsync(new BsonDocument("ReqId", id),
                            new BsonDocument("$set", new BsonDocument { { "Status", Random.Shared.Next(2) == 0 ? "calc1-done" : "done" }, { "Result", new string('r', 200 + Random.Shared.Next(40)) }, { "UpdatedAt", DateTime.UtcNow } }),
                            cancellationToken: stop.Token);
                        Interlocked.Increment(ref updates);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { Interlocked.Increment(ref errors); run.Log.Event(ReproEvent.FromException("churn.update", ex, reqId: id)); }
                }
            }));

        var progress = Task.Run(async () =>
        {
            long lastIns = 0, lastUpd = 0;
            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromMinutes(1), stop.Token); } catch (OperationCanceledException) { }
                var ins = Interlocked.Read(ref inserts); var upd = Interlocked.Read(ref updates);
                var ops = ins + upd;
                try
                {
                    await Meta.IncAsync(c, Meta.OpsKey(variant), ops - flushedOps);
                    await Meta.SetAsync(c, Meta.SeedKey(variant), Interlocked.Read(ref nextId) - insertThreads);
                    flushedOps = ops;
                }
                catch { }
                run.Log.Event(new ReproEvent { Phase = "churn.minute", Ok = true, Extra = new Dictionary<string, object?> { ["inserts"] = ins, ["updates"] = upd, ["insertsPerMin"] = ins - lastIns, ["updatesPerMin"] = upd - lastUpd, ["errors"] = Interlocked.Read(ref errors) } });
                run.Log.Info($"Churn {variant}: inserts {ins} (+{ins - lastIns}/min), updates {upd} (+{upd - lastUpd}/min), errors {Interlocked.Read(ref errors)}, cumulative ops {opsBefore + ops}.");
                if (targetOps > 0 && opsBefore + ops >= targetOps)
                {
                    run.Log.Result($"Target cumulative ops {targetOps:0} reached; stopping churn.");
                    stop.Cancel();
                }
                lastIns = ins; lastUpd = upd;
            }
        });

        await Task.WhenAll(workers);
        await progress;
        var total = Interlocked.Read(ref inserts) + Interlocked.Read(ref updates);
        try
        {
            await Meta.IncAsync(c, Meta.OpsKey(variant), total - flushedOps);
            await Meta.SetAsync(c, Meta.SeedKey(variant), Interlocked.Read(ref nextId) - insertThreads);
        }
        catch { }
        run.Attempts = total + errors; run.Ok = total; run.Fail = errors;
        run.Footer(Verdict.NotReproduced, $"churn {variant}: {inserts} inserts, {updates} updates, {errors} errors (aging only; verdicts come from T3)");
        return 0;
    }

    // ------------------------------------------------------------------ recreate
    private static async Task<int> RecreateAsync(Args a)
    {
        var variant = Names.Check(a.Str("variant", "fresh"));
        a.EnsureAllUsed();
        await using var run = new ReproRun("AGING", "admin");
        await run.HeaderAsync(Names.Database, a.All.Append(new("cmd", "recreate")), 0);
        using var c = await AdminClientAsync(4);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmm");
        foreach (var coll in new[] { Names.Input(variant), Names.Output(variant) })
        {
            await StepAsync(run, $"rename {coll} -> {coll}_old_{stamp}", () =>
                c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "renameCollection", $"{Names.Database}.{coll}" },
                    { "to", $"{Names.Database}.{coll}_old_{stamp}" },
                }));
            await CreateShardIndexAsync(run, c, coll);
        }
        await Meta.SetAsync(c, Meta.SeedKey(variant), 0);
        run.Log.Warn($"Collections for '{variant}' recreated; seed count reset to 0. Run 'seed --variant {variant}' before probing.");
        run.Footer(run.Fail == 0 ? Verdict.NotReproduced : Verdict.Inconclusive, run.Fail == 0 ? "recreate done" : $"{run.Fail} step(s) failed");
        return run.Fail == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ collstats
    private static async Task<int> CollStatsAsync(Args a)
    {
        var variants = a.List("variants", "aged,fresh").Select(Names.Check).ToArray();
        a.EnsureAllUsed();
        using var c = await AdminClientAsync(2);
        foreach (var v in variants)
            foreach (var coll in new[] { Names.Input(v), Names.Output(v) })
            {
                var s = await CollStats.GetAsync(c, coll);
                Console.WriteLine($"{coll}: count {s.Count}, size {HumanFormat.Gb(s.Size.SizeBytes)} GB, storage {HumanFormat.Gb(s.Size.StorageBytes)} GB, index {HumanFormat.Gb(s.Size.IndexBytes)} GB");
            }
        return 0;
    }
}
