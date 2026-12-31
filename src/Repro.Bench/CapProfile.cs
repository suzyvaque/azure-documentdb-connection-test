using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Probe;

namespace Repro.Bench;

/// <summary>
/// cprof: where the load VM's CPU goes for one capacity task. Runs cumulative variants of the task (each N tasks at a fixed concurrency)
/// and divides this process's CPU time (user + kernel, all threads incl. GC) by N; the difference between consecutive variants is the
/// CPU cost of the added step. Uses its own small collections (bench_prof_in / bench_prof_out, same document sizes as the capacity data).
/// Local profiling and a short calibration on a load VM; not a capacity result.
/// </summary>
public static class CapProfile
{
    private const string In = "bench_prof_in";
    private const string Out = "bench_prof_out";
    private const int Docs = 1000;

    private static readonly (string Id, string What)[] Variants =
    [
        ("v1-create", "new MongoClient (own settings, pool 1) + unregister/dispose; no wait"),
        ("v2-monitor", "v1 + wait until the topology monitor has connected (monitor TCP + TLS + hello, no auth)"),
        ("v3-auth", "v2 + ping on a pool connection (pool TCP + TLS + hello + SCRAM)"),
        ("v4-read", "v3 + find 1 input document (48 KiB)"),
        ("v5-updates", "v4 + 2 UpdateOne (= mode a task without the calculation)"),
        ("v6-calc", "v5 + 2 x calc delay (= full mode a task)"),
        ("v7-pooled", "shared pooled client: find + 2 UpdateOne (= mode b task without the calculation)"),
        ("v8-pooled-calc", "v7 + 2 x calc delay (= full mode b task)"),
    ];

    public static async Task<int> RunAsync(Args a)
    {
        var tasks = a.Int("tasks", 300);
        var conc = a.Int("concurrency", 8);
        var calcMs = a.Int("calc-ms", 200);
        var only = a.StrOrNull("variants")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var label = a.Str("label", "local");
        var outFile = a.StrOrNull("out");
        var seed = a.Bool("seed", true);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        var ct = cts.Token;

        var conn = await ConnectionSource.ResolveAsync(ct).ConfigureAwait(false);
        var url = new MongoUrl(conn);
        var baseSettings = ClientProfile.Parse("bp").BuildSettings(conn);
        baseSettings.MinConnectionPoolSize = 0;
        var meta = new Dictionary<string, object?>
        {
            ["label"] = label, ["utc"] = DateTime.UtcNow.ToString("o"), ["machine"] = Environment.MachineName, ["cores"] = Environment.ProcessorCount,
            ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription, ["runtime"] = Environment.Version.ToString(),
            ["serverGc"] = System.Runtime.GCSettings.IsServerGC, ["tls"] = baseSettings.UseTls, ["srv"] = url.Scheme == MongoDB.Driver.Core.Configuration.ConnectionStringScheme.MongoDBPlusSrv,
            ["auth"] = baseSettings.Credential is not null, ["hosts"] = url.Servers.Count(), ["tasks"] = tasks, ["concurrency"] = conc, ["calcMs"] = calcMs,
            ["codeCommit"] = CapCoord.CodeCommit.Value,
        };

        // SCRAM iteration count announced by the server + client PBKDF2 cost at that count.
        if (baseSettings.Credential is not null)
        {
            try
            {
                var probe = new RawProbe(conn);
                var r = await probe.RunAsync("admin", "x", "x", ct).ConfigureAwait(false);
                meta["scramIterations"] = probe.ScramIterations;
                if (r.FailedPhase is not null) meta["rawProbeNote"] = $"{r.FailedPhase}: {r.Error?.GetType().Name}";
            }
            catch (Exception ex) { meta["rawProbeNote"] = ex.GetType().Name; }
        }
        var pbkdf2 = new Dictionary<string, object?>();
        foreach (var it in new[] { 4096, 10000, 15000 })
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            for (var i = 0; i < 3; i++) Rfc2898DeriveBytes.Pbkdf2("warm"u8, salt, it, HashAlgorithmName.SHA256, 32);
            var t0 = Process.GetCurrentProcess().TotalProcessorTime;
            const int n = 50;
            for (var i = 0; i < n; i++) Rfc2898DeriveBytes.Pbkdf2("password-x"u8, salt, it, HashAlgorithmName.SHA256, 32);
            pbkdf2[$"sha256_{it}"] = Math.Round((Process.GetCurrentProcess().TotalProcessorTime - t0).TotalMilliseconds / n, 2);
        }
        meta["pbkdf2CpuMsPerCall"] = pbkdf2;

        var db = new MongoClient(baseSettings).GetDatabase(Repro.Common.Data.Names.Database);
        if (seed)
        {
            await db.DropCollectionAsync(In, ct).ConfigureAwait(false);
            await db.DropCollectionAsync(Out, ct).ConfigureAwait(false);
            await db.GetCollection<BsonDocument>(In).InsertManyAsync(Enumerable.Range(0, Docs).Select(CapData.Input), cancellationToken: ct).ConfigureAwait(false);
            await db.GetCollection<BsonDocument>(Out).InsertManyAsync(Enumerable.Range(0, Docs).Select(CapData.Output), cancellationToken: ct).ConfigureAwait(false);
            foreach (var c in new[] { In, Out })
                await db.GetCollection<BsonDocument>(c).Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("ReqId", 1)), cancellationToken: ct).ConfigureAwait(false);
        }

        // Idle CPU of this process (timers, driver of the seeding client), subtracted per wall second.
        var idle0 = Process.GetCurrentProcess().TotalProcessorTime;
        await Task.Delay(5000, ct).ConfigureAwait(false);
        var idleMsPerSec = (Process.GetCurrentProcess().TotalProcessorTime - idle0).TotalMilliseconds / 5;
        meta["idleCpuMsPerSec"] = Math.Round(idleMsPerSec, 2);

        MongoClient? shared = null;
        var results = new List<Dictionary<string, object?>>();
        var seq = 0L;
        try
        {
            foreach (var (id, what) in Variants)
            {
                if (only is not null && !only.Contains(id)) continue;
                var pooled = id.StartsWith("v7", StringComparison.Ordinal) || id.StartsWith("v8", StringComparison.Ordinal);
                var level = int.Parse(id.AsSpan(1, 1), CultureInfo.InvariantCulture);
                var calc = id is "v6-calc" or "v8-pooled-calc" ? TimeSpan.FromMilliseconds(calcMs) : TimeSpan.Zero;
                if (pooled && shared is null)
                {
                    var s = baseSettings.Clone();
                    s.MaxConnectionPoolSize = Math.Max(conc, 8);
                    s.ApplicationName = "cprof-shared";
                    shared = new MongoClient(s);
                    await shared.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: ct).ConfigureAwait(false);
                }

                async Task One(int k)
                {
                    var filter = new BsonDocument("ReqId", CapData.Key(k % Docs));
                    if (pooled)
                    {
                        await Work(shared!.GetDatabase(Repro.Common.Data.Names.Database), filter, 5, calc, ct).ConfigureAwait(false);
                        return;
                    }
                    var s = baseSettings.Clone();
                    s.MaxConnectionPoolSize = 1;
                    s.ApplicationName = $"cprof-{Interlocked.Increment(ref seq)}";
                    var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    s.ClusterConfigurator = cb => cb.Subscribe<MongoDB.Driver.Core.Events.ServerHeartbeatSucceededEvent>(_ => connected.TrySetResult());
                    var client = new MongoClient(s);
                    try
                    {
                        if (level >= 2) await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                        if (level == 3) await client.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: ct).ConfigureAwait(false);
                        if (level >= 4) await Work(client.GetDatabase(Repro.Common.Data.Names.Database), filter, level, calc, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        try { ClusterRegistry.Instance.UnregisterAndDisposeCluster(client.Cluster); } catch { }
                        client.Dispose();
                    }
                }

                // Warm-up (JIT, pools), not measured.
                for (var i = 0; i < Math.Min(20, tasks); i++) await One(i).ConfigureAwait(false);
                GC.Collect();
                var gc0 = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);
                var alloc0 = GC.GetTotalAllocatedBytes();
                var cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
                var sw = Stopwatch.StartNew();
                var next = -1;
                var errors = 0;
                var lat = new List<double>();
                await Task.WhenAll(Enumerable.Range(0, conc).Select(_ => Task.Run(async () =>
                {
                    int k;
                    while ((k = Interlocked.Increment(ref next)) < tasks)
                    {
                        var t0 = Stopwatch.GetTimestamp();
                        try { await One(k).ConfigureAwait(false); lock (lat) lat.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds); }
                        catch (Exception) when (!ct.IsCancellationRequested) { Interlocked.Increment(ref errors); }
                    }
                }, ct))).ConfigureAwait(false);
                sw.Stop();
                var cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpu0).TotalMilliseconds - idleMsPerSec * sw.Elapsed.TotalSeconds;
                var row = new Dictionary<string, object?>
                {
                    ["variant"] = id, ["what"] = what, ["tasks"] = tasks, ["errors"] = errors, ["wallSec"] = Math.Round(sw.Elapsed.TotalSeconds, 2),
                    ["cpuMsPerTask"] = Math.Round(cpuMs / tasks, 2), ["tasksPerSec"] = Math.Round(tasks / sw.Elapsed.TotalSeconds, 1),
                    ["p50Ms"] = Math.Round(CapJudge.Percentile(lat, 50), 1), ["p99Ms"] = Math.Round(CapJudge.Percentile(lat, 99), 1),
                    ["allocKbPerTask"] = Math.Round((GC.GetTotalAllocatedBytes() - alloc0) / 1024.0 / tasks, 1),
                    ["gcCount"] = GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2) - gc0,
                };
                results.Add(row);
                Console.WriteLine($"{id,-16} cpu {row["cpuMsPerTask"],7} ms/task  wall p50 {row["p50Ms"],7} ms  p99 {row["p99Ms"],7} ms  {row["tasksPerSec"],7} tasks/s  alloc {row["allocKbPerTask"],7} KiB/task  errors {errors}");
            }
        }
        finally
        {
            if (shared is not null)
            {
                try { ClusterRegistry.Instance.UnregisterAndDisposeCluster(shared.Cluster); } catch { }
                shared.Dispose();
            }
        }

        // Marginal CPU per step (difference of consecutive cumulative variants).
        var byId = results.ToDictionary(r => (string)r["variant"]!, r => (double)r["cpuMsPerTask"]!);
        double D(string x, string y) => byId.TryGetValue(x, out var vx) && byId.TryGetValue(y, out var vy) ? Math.Round(vx - vy, 2) : double.NaN;
        var marginal = new Dictionary<string, object?>
        {
            ["clientCreateDispose"] = byId.GetValueOrDefault("v1-create", double.NaN),
            ["monitorConnect(TCP+TLS+hello)"] = D("v2-monitor", "v1-create"),
            ["poolConnect+auth(TCP+TLS+hello+SCRAM)+ping"] = D("v3-auth", "v2-monitor"),
            ["read(find 48KiB)"] = D("v4-read", "v3-auth"),
            ["updates(2)"] = D("v5-updates", "v4-read"),
            ["calc(2 x delay)"] = D("v6-calc", "v5-updates"),
            ["pooledTask(read+2 updates)"] = byId.GetValueOrDefault("v7-pooled", double.NaN),
        };
        foreach (var kv in marginal) Console.WriteLine($"  {kv.Key,-44} {kv.Value} CPU-ms");
        var doc = new Dictionary<string, object?> { ["meta"] = meta, ["variants"] = results, ["marginalCpuMs"] = marginal };
        var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
        if (outFile is not null) await File.WriteAllTextAsync(outFile, json, ct).ConfigureAwait(false);
        else Console.WriteLine(json);
        return 0;
    }

    private static async Task Work(IMongoDatabase db, BsonDocument filter, int level, TimeSpan calc, CancellationToken ct)
    {
        var input = await db.GetCollection<RawBsonDocument>(In).Find(filter).Limit(1).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (input is null) throw new InvalidOperationException("notFound");
        if (level < 5) return;
        var output = db.GetCollection<BsonDocument>(Out);
        foreach (var status in new[] { CapData.Calc1Status, CapData.DoneStatus })
        {
            if (calc > TimeSpan.Zero) await Task.Delay(calc, ct).ConfigureAwait(false);
            var r = await output.UpdateOneAsync(filter, CapData.Update(status, 0), cancellationToken: ct).ConfigureAwait(false);
            if (r.MatchedCount != 1) throw new InvalidOperationException("matched" + r.MatchedCount);
        }
    }
}
