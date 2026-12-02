using System.Diagnostics;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Logging;
using Repro.Common.Probe;
using Repro.Common.Stats;

namespace Repro.Load;

public static partial class Program
{
    // ======================================================================================= T5
    /// <summary>
    /// Capability test: full collection scan vs index (the customer's root cause was unindexed finds).
    ///  1. explain (queryPlanner) of the indexed (ReqId) and unindexed (CreatedAt) FindOne.
    ///  2. One unbounded full scan per variant (no maxTimeMS): does the server end it itself (e.g. 408)? Scan rate.
    ///  3. Baseline + K concurrent full scans on aged (server maxTimeMS = phase length): indexed FindOne latency
    ///     (persistent client) and new-connection handshake time while the scans run.
    ///  4. Online index build on aged.CreatedAt under the same probe load, then the formerly unindexed query again.
    /// </summary>
    private static async Task<int> T5Async(Args a)
    {
        var variants = a.List("variants", "fresh,aged").Select(Names.Check).ToArray();
        var levels = a.Ints("scan-concurrency", "1,4,16");
        var phase = TimeSpan.FromMinutes(a.Int("phase-min", 5));
        var scanCap = TimeSpan.FromMinutes(a.Int("scan-max-min", 20));
        var probeEvery = TimeSpan.FromMilliseconds(a.Int("probe-interval-ms", 500));
        var indexBuild = a.Bool("index-build", true);
        var dropIndex = a.Bool("drop-index", true);
        var deadline = a.Str("deadline-kst", "23:30");
        var loadVms = a.Int("load-vm-count", EnvInt("REPRO_LOAD_VM_COUNT"));
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync();
        await using var run = new ReproRun("T5", "customer");
        run.ApplyDeadline(deadline, scanCap * variants.Length + phase * (levels.Length + 1) + TimeSpan.FromMinutes(30));
        await run.HeaderAsync($"{Names.Database}.calc_input_{string.Join("+", variants)}", a.All, loadVms);

        using var admin = AdminClient(conn);
        var seeded = new Dictionary<string, long>();
        var counts = new Dictionary<string, CollStats.Result>();
        foreach (var v in variants)
        {
            seeded[v] = await SafeAsync(() => Meta.GetAsync(admin, Meta.SeedKey(v)), 0L);
            counts[v] = await SafeAsync(() => CollStats.GetAsync(admin, Names.Input(v)), new CollStats.Result(0, default));
        }
        var unindexed = new BsonDocument("CreatedAt", new BsonDateTime(DateTime.UnixEpoch)); // matches nothing -> full scan
        var targetFails = 0;

        // 1. explain
        foreach (var v in variants)
        {
            foreach (var (label, filter) in new[] { ("indexed ReqId", new BsonDocument("ReqId", ReqIds.Random(seeded[v]))), ("unindexed CreatedAt", unindexed) })
            {
                var plan = await SafeAsync(() => ExplainPlannerAsync(admin, Names.Input(v), filter), "n/a");
                run.Log.Event(new ReproEvent { Phase = "t5.explain", Step = $"{v}/{label}", Ok = true, Message = plan });
                run.Log.Info($"Explain {v} {label}: stages {Stages(plan)}.");
            }
        }

        // 2. one unbounded full scan per variant (client gives up after scanCap and tries killOp)
        foreach (var v in variants)
        {
            if (run.Ct.IsCancellationRequested) break;
            var r = await ScanAsync(conn, v, unindexed, serverMaxTime: null, clientCap: scanCap, run.Ct);
            run.Attempts++;
            var c = counts[v];
            if (r.Error is null)
            {
                run.Ok++;
                var sec = r.Ms / 1000.0;
                run.Log.Result($"Full scan {v} ({c.Count} docs, {HumanFormat.Gb(c.Size.StorageBytes)} GB): OK in {sec:0.0} s, ~{c.Count / Math.Max(0.001, sec):0} docs/s, ~{c.Size.StorageBytes / 1048576.0 / Math.Max(0.001, sec):0} MB/s.");
            }
            else
            {
                var killed = r.ClientGaveUp ? await KillScansAsync(admin) : "n/a";
                if (!r.ClientGaveUp) run.Fail++;
                run.Log.Human(r.ClientGaveUp ? Level.WARN : Level.RESULT,
                    $"Full scan {v} ({c.Count} docs, {HumanFormat.Gb(c.Size.StorageBytes)} GB): " +
                    (r.ClientGaveUp ? $"still running after {scanCap.TotalMinutes:0} min (no server-side limit hit); client gave up, killOp: {killed}."
                                    : $"ended by the server after {r.Ms / 1000.0:0.0} s with {ExName(r.Error)}{CodeOf(r.Error)}."));
            }
            run.Log.Event(new ReproEvent { Phase = "t5.fullScan", Step = v, Ok = r.Error is null, DurationMs = r.Ms, ExType = r.Error?.GetType().Name, Message = Scrub.Text(r.Error?.Message),
                Extra = new Dictionary<string, object?> { ["docs"] = counts[v].Count, ["storageBytes"] = counts[v].Size.StorageBytes, ["clientGaveUp"] = r.ClientGaveUp } });
        }

        // 3. baseline + concurrent scans on aged
        var scanVariant = variants.Contains("aged") ? "aged" : variants[0];
        using var probeClient = new MongoClient(ClientProfile.Parse("bp").BuildSettings(conn));
        var probeColl = probeClient.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(scanVariant));
        var raw = new RawProbe(conn);
        PhaseStats? baseline = null;
        foreach (var k in new[] { 0 }.Concat(levels))
        {
            if (run.Ct.IsCancellationRequested) break;
            var startUtc = DateTime.UtcNow;
            var scans = Enumerable.Range(0, k).Select(_ => ScanAsync(conn, scanVariant, unindexed, serverMaxTime: phase, clientCap: phase + TimeSpan.FromMinutes(2), run.Ct)).ToList();
            var ps = await ProbeLoopAsync(run, probeColl, raw, seeded[scanVariant], scanVariant, $"scans{k}", probeEvery, phase);
            var sr = await Task.WhenAll(scans);
            if (sr.Any(x => x.ClientGaveUp)) await KillScansAsync(admin);
            baseline ??= ps;
            targetFails += ps.TargetFailures;
            var serverStopped = sr.Count(x => x.Error is not null && !x.ClientGaveUp);
            run.Log.Event(new ReproEvent { Phase = "t5.phase", Step = $"scans{k}", Ok = ps.Failures == 0,
                Extra = new Dictionary<string, object?> { ["scans"] = k, ["startUtc"] = startUtc.ToString("o"), ["endUtc"] = DateTime.UtcNow.ToString("o"), ["p50"] = ps.P50, ["p99"] = ps.P99, ["max"] = ps.Max,
                    ["n"] = ps.N, ["failures"] = ps.Failures, ["handshakeP50"] = ps.HandshakeP50, ["handshakeP99"] = ps.HandshakeP99, ["scansStoppedByServer"] = serverStopped } });
            run.Log.Human(ps.Failures > 0 || ps.P99 > 3 * baseline.P99 ? Level.WARN : Level.INFO,
                $"Scan load {k} concurrent full scan(s) on {scanVariant} for {phase.TotalMinutes:0} min: indexed FindOne p50 {HumanFormat.Ms(ps.P50)} ms p99 {HumanFormat.Ms(ps.P99)} ms max {HumanFormat.Ms(ps.Max)} ms (n {ps.N}, " +
                $"baseline p99 {HumanFormat.Ms(baseline.P99)} ms, ratio {HumanFormat.Ratio(ps.P99, baseline.P99)}), failures {ps.Failures}; new-connection handshake p50 {HumanFormat.Ms(ps.HandshakeP50)} ms p99 {HumanFormat.Ms(ps.HandshakeP99)} ms; scans ended by maxTimeMS {serverStopped}/{k}.");
            if (k > 0) { try { await Task.Delay(TimeSpan.FromSeconds(60), run.Ct); } catch (OperationCanceledException) { } }
        }

        // 4. online index build (the customer's fix) under the same probe load
        if (indexBuild && !run.Ct.IsCancellationRequested)
        {
            var coll = admin.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(scanVariant));
            using var buildDone = CancellationTokenSource.CreateLinkedTokenSource(run.Ct);
            var sw = Stopwatch.StartNew();
            var build = Task.Run(async () =>
            {
                try { await coll.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("CreatedAt", 1), new CreateIndexOptions { Name = "t5_CreatedAt" })); return (Exception?)null; }
                catch (Exception ex) { return ex; }
                finally { buildDone.Cancel(); }
            });
            var ps = await ProbeLoopAsync(run, probeColl, raw, seeded[scanVariant], scanVariant, "indexBuild", probeEvery, TimeSpan.FromHours(3), buildDone.Token);
            var err = await build;
            var buildSec = sw.Elapsed.TotalSeconds;
            targetFails += ps.TargetFailures;
            run.Log.Human(err is null ? Level.RESULT : Level.FAIL,
                $"Index build {{CreatedAt:1}} on {scanVariant} ({counts[scanVariant].Count} docs, {HumanFormat.Gb(counts[scanVariant].Size.StorageBytes)} GB): " +
                (err is null ? $"done in {buildSec:0} s" : $"FAILED after {buildSec:0} s with {ExName(err)}") +
                $"; indexed FindOne during build p50 {HumanFormat.Ms(ps.P50)} ms p99 {HumanFormat.Ms(ps.P99)} ms (baseline p99 {HumanFormat.Ms(baseline?.P99 ?? 0)} ms), failures {ps.Failures}.");
            run.Log.Event(new ReproEvent { Phase = "t5.indexBuild", Step = scanVariant, Ok = err is null, DurationMs = buildSec * 1000, ExType = err?.GetType().Name, Message = Scrub.Text(err?.Message),
                Extra = new Dictionary<string, object?> { ["p50"] = ps.P50, ["p99"] = ps.P99, ["failures"] = ps.Failures } });

            if (err is null)
            {
                var after = new List<double>();
                for (var i = 0; i < 20; i++)
                {
                    var s2 = Stopwatch.StartNew();
                    await probeClient.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(scanVariant)).Find(unindexed).Limit(1).FirstOrDefaultAsync(run.Ct);
                    after.Add(s2.Elapsed.TotalMilliseconds);
                }
                var plan = await SafeAsync(() => ExplainPlannerAsync(admin, Names.Input(scanVariant), unindexed), "n/a");
                run.Log.Result($"Same CreatedAt query after the index: p50 {HumanFormat.Ms(Percentiles.Of(after, 50))} ms, max {HumanFormat.Ms(after.Max())} ms (20 runs); stages {Stages(plan)}.");
                if (dropIndex)
                {
                    var s3 = Stopwatch.StartNew();
                    await SafeAsync(async () => { await coll.Indexes.DropOneAsync("t5_CreatedAt"); return true; }, false);
                    run.Log.Info($"Dropped index t5_CreatedAt in {s3.Elapsed.TotalSeconds:0.0} s (restores the unindexed state for reruns).");
                }
            }
        }

        run.Footer(targetFails > 0 ? Verdict.Reproduced : run.Attempts > 0 ? Verdict.NotReproduced : Verdict.Inconclusive,
            targetFails > 0 ? $"{targetFails} connection-type failure(s) of indexed reads/handshakes while full scans ran" : "indexed reads and handshakes kept working under full-scan load");
        return targetFails > 0 ? 1 : 0;
    }

    private sealed record ScanResult(double Ms, Exception? Error, bool ClientGaveUp);
    private sealed record PhaseStats(double P50, double P99, double Max, int N, int Failures, int TargetFailures, double HandshakeP50, double HandshakeP99);

    private static MongoClient AdminClient(string conn)
    {
        var s = ClientProfile.Parse("bp").BuildSettings(conn);
        s.MaxConnectionPoolSize = 4;
        s.SocketTimeout = TimeSpan.Zero; // infinite: index builds / explains on large collections
        s.ApplicationName = "repro-admin";
        return new MongoClient(s);
    }

    /// <summary>One full scan with its own customer-profile client (pool size 1), optionally bounded by server maxTimeMS.</summary>
    private static async Task<ScanResult> ScanAsync(string conn, string variant, BsonDocument filter, TimeSpan? serverMaxTime, TimeSpan clientCap, CancellationToken ct)
    {
        var s = ClientProfile.Parse("customer").BuildSettings(conn);
        s.ApplicationName = "repro-t5-scan";
        using var client = new MongoClient(s);
        var coll = client.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(variant));
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cap.CancelAfter(clientCap);
        var sw = Stopwatch.StartNew();
        try
        {
            await coll.Find(filter, new FindOptions { MaxTime = serverMaxTime }).Project(new BsonDocument("_id", 1)).Limit(1).FirstOrDefaultAsync(cap.Token);
            return new ScanResult(sw.Elapsed.TotalMilliseconds, null, false);
        }
        catch (OperationCanceledException ex) { return new ScanResult(sw.Elapsed.TotalMilliseconds, ex, true); }
        catch (Exception ex) { return new ScanResult(sw.Elapsed.TotalMilliseconds, ex, false); }
    }

    /// <summary>Sequential indexed FindOne (persistent client) + a raw new-connection handshake every 10th probe.</summary>
    private static async Task<PhaseStats> ProbeLoopAsync(ReproRun run, IMongoCollection<BsonDocument> coll, RawProbe raw, long seeded, string variant, string step,
        TimeSpan every, TimeSpan length, CancellationToken stopEarly = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(run.Ct, stopEarly);
        cts.CancelAfter(length);
        var lat = new List<double>(); var hs = new List<double>();
        int n = 0, fails = 0, target = 0;
        while (!cts.IsCancellationRequested)
        {
            var tick = Stopwatch.StartNew();
            n++;
            var reqId = ReqIds.Random(seeded);
            try
            {
                await coll.Find(new BsonDocument("ReqId", reqId)).Project(new BsonDocument("_id", 0)).Limit(1).FirstOrDefaultAsync(run.Ct);
                lat.Add(tick.Elapsed.TotalMilliseconds);
                run.Log.Event(new ReproEvent { Phase = "t5.indexed", Step = step, Ok = true, DurationMs = tick.Elapsed.TotalMilliseconds, ReqId = reqId });
            }
            catch (OperationCanceledException) when (run.Ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                fails++;
                if (IsTarget(ex)) target++;
                run.Log.Event(ReproEvent.FromException("t5.indexed", ex, tick.Elapsed.TotalMilliseconds, step: step, reqId: reqId));
            }
            if (n % 10 == 0)
            {
                var r = await raw.RunAsync(Names.Database, Names.Input(variant), ReqIds.Random(seeded), run.Ct);
                if (r.FailedPhase is null) hs.Add((r.Timings.TcpMs ?? 0) + (r.Timings.TlsMs ?? 0) + (r.Timings.HelloMs ?? 0) + (r.Timings.SaslMs ?? 0));
                else if (!run.Ct.IsCancellationRequested) { fails++; if (IsTarget(r.Error)) target++; }
                ProbeLog.Log(run.Log, r, "-", $"{step}/handshake");
            }
            var wait = every - tick.Elapsed;
            if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, cts.Token); } catch (OperationCanceledException) { } }
        }
        var (p50, p99, max) = Percentiles.Summary(lat);
        return new PhaseStats(p50, p99, max, n, fails, target, Percentiles.Of(hs, 50), Percentiles.Of(hs, 99));
    }

    private static async Task<string> ExplainPlannerAsync(IMongoClient c, string coll, BsonDocument filter)
    {
        var r = await c.GetDatabase(Names.Database).RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "explain", new BsonDocument { { "find", coll }, { "filter", filter }, { "limit", 1 } } },
            { "verbosity", "queryPlanner" },
        });
        var json = r.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
        return Scrub.Text(json.Length > 8000 ? json[..8000] : json)!;
    }

    private static string Stages(string explainJson)
    {
        var stages = Regex.Matches(explainJson, "\"stage\"\\s*:\\s*\"([A-Z_]+)\"").Select(m => m.Groups[1].Value).Distinct().ToArray();
        return stages.Length == 0 ? "n/a" : string.Join(" > ", stages);
    }

    private static string CodeOf(Exception ex) => ex is MongoCommandException mce ? $" (code {mce.Code} {mce.CodeName})" : "";

    /// <summary>Best effort: kill server operations started by the T5 scan clients.</summary>
    private static async Task<string> KillScansAsync(IMongoClient admin)
    {
        try
        {
            var db = admin.GetDatabase("admin");
            var cur = await db.RunCommandAsync<BsonDocument>(new BsonDocument { { "currentOp", 1 }, { "appName", "repro-t5-scan" } });
            var ops = cur.GetValue("inprog", new BsonArray()).AsBsonArray.Select(o => o.AsBsonDocument.GetValue("opid", BsonNull.Value)).Where(o => !o.IsBsonNull).ToList();
            var killed = 0;
            foreach (var op in ops)
            {
                try { await db.RunCommandAsync<BsonDocument>(new BsonDocument("killOp", 1).Add("op", op)); killed++; } catch { }
            }
            return $"{ops.Count} op(s) found, {killed} killed";
        }
        catch (Exception ex) { return $"not available ({ex.GetType().Name})"; }
    }
}
