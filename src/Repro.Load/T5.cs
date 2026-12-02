using System.Collections.Concurrent;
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
    /// Capability test: query shape vs cost. The customer's slow query used an index but WALKED it (179-11,273 rows per
    /// index scan) and the server cancelled it at 120 s (408 / code 50); the fix changed the shape to an exact ReqId lookup.
    ///  1. explain executionStats per shape (keys/docs examined): exact, type mismatch (int, UUID), bounded index walks,
    ///     unindexed filter + sort _id, skip, full scan (expensive shapes on aged: queryPlanner only).
    ///  2. unbounded full scan and full index walk (no maxTimeMS): does the server cancel them, and when? (client gives up after 5 min)
    ///  3. baseline + 1/4/16 concurrent full scans and ~2.4k-row index walks, phase = max(5 min, 3x server cap), while a
    ///     probe measures indexed FindOne latency and new-connection handshakes.
    ///  4. query-shape before/after on the same data, no index change: index walk vs exact ReqId (latency + throughput).
    /// </summary>
    private static async Task<int> T5Async(Args a)
    {
        var variants = a.List("variants", "fresh,aged").Select(Names.Check).ToArray();
        var levels = a.Ints("scan-concurrency", "1,4,16");
        var minPhase = TimeSpan.FromMinutes(a.Int("min-phase-min", 5));
        var giveUp = TimeSpan.FromMinutes(a.Int("give-up-min", 5));
        var probeEvery = TimeSpan.FromMilliseconds(a.Int("probe-interval-ms", 500));
        var shapeWorkers = a.Int("shape-workers", 16);
        var shapeSec = a.Int("shape-sec", 120);
        var deadline = a.Str("deadline-kst", "23:30");
        var steps = a.Ints("steps", "1,2,3,4");
        var capArg = a.Int("cap-sec", 0);
        var loadVms = a.Int("load-vm-count", EnvInt("REPRO_LOAD_VM_COUNT"));
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync();
        await using var run = new ReproRun("T5", "customer");
        run.ApplyDeadline(deadline, TimeSpan.FromMinutes(80));
        await run.HeaderAsync($"{Names.Database}.calc_input_{string.Join("+", variants)}", a.All, loadVms);

        using var admin = AdminClient(conn);
        var seeded = new Dictionary<string, long>();
        var counts = new Dictionary<string, CollStats.Result>();
        foreach (var v in variants)
        {
            seeded[v] = await SafeAsync(() => Meta.GetAsync(admin, Meta.SeedKey(v)), 0L);
            counts[v] = await SafeAsync(() => CollStats.GetAsync(admin, Names.Input(v)), new CollStats.Result(0, default));
        }
        var big = variants.Contains("aged") ? "aged" : variants[0];
        var targetFails = 0;
        var serverCancels = 0;

        // 1. explain per shape
        foreach (var v in steps.Contains(1) ? variants : [])
        {
            foreach (var s in Shapes(seeded[v]))
            {
                if (run.Ct.IsCancellationRequested) break;
                var expensive = v == big && big != "fresh" && s.Unbounded;
                var json = await SafeAsync(() => ExplainShapeAsync(admin, Names.Input(v), s, expensive ? "queryPlanner" : "executionStats", giveUp, run.Ct), "n/a");
                run.Log.Event(new ReproEvent { Phase = "t5.explain", Step = $"{v}/{s.Name}", Ok = json != "n/a", Message = json });
                run.Log.Info($"Explain {v} {s.Name} ({s.Describe}): stages {Stages(json)}; {(expensive ? "queryPlanner only (unbounded on a large collection)" : Counters(json))}.");
            }
        }

        // 2. unbounded full scan / full index walk: server cap?
        double capSec = 0;
        var unbounded = new List<(string V, Shape S)>();
        foreach (var v in variants) unbounded.Add((v, Shapes(seeded[v]).Single(s => s.Name == "fullScan")));
        unbounded.Add((big, Shapes(seeded[big]).Single(s => s.Name == "sortIdWalk")));
        foreach (var (v, s) in steps.Contains(2) ? unbounded : [])
        {
            if (run.Ct.IsCancellationRequested) break;
            var r = await RunOneAsync(conn, v, s, null, giveUp, run.Ct);
            run.Attempts++;
            var c = counts[v];
            string line;
            if (r.Error is null)
            {
                run.Ok++;
                var sec = r.Ms / 1000.0;
                line = $"Unbounded {s.Name} on {v} ({c.Count} docs, {HumanFormat.Gb(c.Size.StorageBytes)} GB): completed in {sec:0.0} s (~{c.Count / Math.Max(0.001, sec):0} docs/s, ~{c.Size.StorageBytes / 1048576.0 / Math.Max(0.001, sec):0} MB/s).";
            }
            else if (r.ClientGaveUp)
            {
                line = $"Unbounded {s.Name} on {v}: still running after {giveUp.TotalMinutes:0} min, no server cap hit; client gave up, killOp: {await KillScansAsync(admin)}.";
            }
            else
            {
                if (IsServerCap(r.Error)) { serverCancels++; capSec = Math.Max(capSec, r.Ms / 1000.0); }
                else run.Fail++;
                line = $"Unbounded {s.Name} on {v}: ended by the server after {r.Ms / 1000.0:0.0} s with {ExName(r.Error)}{CodeOf(r.Error)}{(IsServerCap(r.Error) ? " - server-side time cap" : "")}.";
            }
            run.Log.Result(line);
            run.Log.Event(new ReproEvent { Phase = "t5.unbounded", Step = $"{v}/{s.Name}", Ok = r.Error is null, DurationMs = r.Ms, ExType = r.Error?.GetType().Name, Message = Scrub.Text(r.Error?.Message),
                Extra = new Dictionary<string, object?> { ["docs"] = c.Count, ["storageBytes"] = c.Size.StorageBytes, ["clientGaveUp"] = r.ClientGaveUp, ["code"] = (r.Error as MongoCommandException)?.Code } });
        }
        if (capArg > 0 && capSec == 0) capSec = capArg;
        var cap = TimeSpan.FromSeconds(capSec > 0 ? Math.Round(capSec) : 120);
        var phase = TimeSpan.FromTicks(Math.Max(minPhase.Ticks, 3 * cap.Ticks));
        run.Log.Info($"Server cap used for phases: {cap.TotalSeconds:0} s ({(capSec > 0 ? "measured" : "not observed, assumed 120 s")}); phase length {phase.TotalMinutes:0.#} min.");

        // 3. baseline + concurrent heavy shapes
        using var probeClient = new MongoClient(ClientProfile.Parse("bp").BuildSettings(conn));
        var probeColl = probeClient.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(big));
        var raw = new RawProbe(conn);
        PhaseStats? baseline = null;
        var plan = new List<(string Shape, int K)> { ("none", 0) };
        foreach (var sh in new[] { "fullScan", "walk3" }) foreach (var k in levels) plan.Add((sh, k));
        foreach (var (shapeName, k) in steps.Contains(3) ? plan : [])
        {
            if (run.Ct.IsCancellationRequested) break;
            var step = $"{shapeName}x{k}";
            var startUtc = DateTime.UtcNow;
            var load = k == 0 ? Task.FromResult(new LoadStats(0, 0, 0, 0, 0))
                : ShapeLoadAsync(run, conn, big, () => Shapes(seeded[big]).Single(s => s.Name == shapeName), k, phase, step);
            var ps = await ProbeLoopAsync(run, probeColl, raw, seeded[big], big, step, probeEvery, phase);
            var ls = await load;
            baseline ??= ps;
            targetFails += ps.TargetFailures;
            serverCancels += ls.ServerCancelled;
            run.Log.Event(new ReproEvent { Phase = "t5.phase", Step = step, Ok = ps.Failures == 0,
                Extra = new Dictionary<string, object?> { ["shape"] = shapeName, ["workers"] = k, ["startUtc"] = startUtc.ToString("o"), ["endUtc"] = DateTime.UtcNow.ToString("o"),
                    ["p50"] = ps.P50, ["p99"] = ps.P99, ["max"] = ps.Max, ["n"] = ps.N, ["failures"] = ps.Failures, ["handshakeP50"] = ps.HandshakeP50, ["handshakeP99"] = ps.HandshakeP99,
                    ["heavyDone"] = ls.Done, ["heavyServerCancelled"] = ls.ServerCancelled, ["heavyOtherErrors"] = ls.OtherErrors, ["heavyP50"] = ls.P50, ["heavyP99"] = ls.P99 } });
            run.Log.Human(ps.Failures > 0 || ps.P99 > 3 * baseline.P99 ? Level.WARN : Level.INFO,
                (k == 0 ? $"Baseline ({phase.TotalMinutes:0.#} min, no heavy queries): " : $"Load {k} x {shapeName} on {big} for {phase.TotalMinutes:0.#} min: heavy queries done {ls.Done} (p50 {HumanFormat.Ms(ls.P50)} ms p99 {HumanFormat.Ms(ls.P99)} ms), server-cancelled {ls.ServerCancelled}, other errors {ls.OtherErrors}; ") +
                $"indexed FindOne p50 {HumanFormat.Ms(ps.P50)} ms p99 {HumanFormat.Ms(ps.P99)} ms max {HumanFormat.Ms(ps.Max)} ms (n {ps.N}, vs baseline p99 {HumanFormat.Ms(baseline.P99)} ms = {HumanFormat.Ratio(ps.P99, baseline.P99)}x), failures {ps.Failures}; " +
                $"new-connection handshake p50 {HumanFormat.Ms(ps.HandshakeP50)} ms p99 {HumanFormat.Ms(ps.HandshakeP99)} ms.");
            if (k > 0)
            {
                var killed = await KillScansAsync(admin);
                run.Log.Event(new ReproEvent { Phase = "t5.cooldown", Step = step, Ok = true, Message = killed });
                try { await Task.Delay(TimeSpan.FromSeconds(30), run.Ct); } catch (OperationCanceledException) { }
            }
        }

        // 4. query-shape before/after: same data, no index change
        foreach (var shapeName in steps.Contains(4) ? new[] { "walk3", "exact" } : [])
        {
            if (run.Ct.IsCancellationRequested) break;
            var seq = new List<double>();
            var s1 = new MongoClient(ClientProfile.Parse("customer").BuildSettings(conn));
            var c1 = s1.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(big));
            for (var i = 0; i < 30 && !run.Ct.IsCancellationRequested; i++)
            {
                var sw = Stopwatch.StartNew();
                try { await RunShapeAsync(c1, Shapes(seeded[big]).Single(x => x.Name == shapeName), null, run.Ct); seq.Add(sw.Elapsed.TotalMilliseconds); }
                catch (Exception ex) when (ex is not OperationCanceledException) { run.Log.Event(ReproEvent.FromException("t5.shape", ex, sw.Elapsed.TotalMilliseconds, step: $"{shapeName}/seq")); }
            }
            s1.Dispose();
            var conc = await ShapeLoadAsync(run, conn, big, () => Shapes(seeded[big]).Single(x => x.Name == shapeName), shapeWorkers, TimeSpan.FromSeconds(shapeSec), $"{shapeName}/conc");
            serverCancels += conc.ServerCancelled;
            run.Log.Result($"Query shape {shapeName} on {big}: sequential p50 {HumanFormat.Ms(Percentiles.Of(seq, 50))} ms p99 {HumanFormat.Ms(Percentiles.Of(seq, 99))} ms (n {seq.Count}); " +
                $"{shapeWorkers} concurrent for {shapeSec} s: {conc.Done / (double)shapeSec:0.0} queries/s, p50 {HumanFormat.Ms(conc.P50)} ms p99 {HumanFormat.Ms(conc.P99)} ms, server-cancelled {conc.ServerCancelled}, errors {conc.OtherErrors}.");
            run.Log.Event(new ReproEvent { Phase = "t5.shape", Step = shapeName, Ok = conc.OtherErrors == 0,
                Extra = new Dictionary<string, object?> { ["seqP50"] = Percentiles.Of(seq, 50), ["seqP99"] = Percentiles.Of(seq, 99), ["concQps"] = conc.Done / (double)shapeSec, ["concP50"] = conc.P50, ["concP99"] = conc.P99, ["serverCancelled"] = conc.ServerCancelled } });
            await KillScansAsync(admin);
        }

        var reproduced = serverCancels > 0 || targetFails > 0;
        run.Footer(reproduced ? Verdict.Reproduced : run.Attempts > 0 ? Verdict.NotReproduced : Verdict.Inconclusive,
            $"server time-cap cancellations {serverCancels} (cap {cap.TotalSeconds:0} s), connection-type failures of indexed reads/handshakes {targetFails}");
        return reproduced ? 1 : 0;
    }

    private sealed record Shape(string Name, string Describe, BsonDocument Filter, BsonDocument? Sort, int Skip, bool Unbounded);
    private sealed record OneResult(double Ms, Exception? Error, bool ClientGaveUp);
    private sealed record LoadStats(int Done, int ServerCancelled, int OtherErrors, double P50, double P99);
    private sealed record PhaseStats(double P50, double P99, double Max, int N, int Failures, int TargetFailures, double HandshakeP50, double HandshakeP99);

    private static readonly BsonDateTime NoMatch = new(DateTime.UnixEpoch);

    /// <summary>Query shapes. ReqIds are lower-case GUID strings, so a hex-prefix range walks ~count/16^len index keys.</summary>
    private static List<Shape> Shapes(long seeded)
    {
        var id = ReqIds.Random(seeded);
        BsonDocument Walk(int len)
        {
            var p = id[..len];
            var hi = Convert.ToInt32(p, 16) + 1;
            var upper = hi >= (1 << (4 * len)) ? "g" : hi.ToString("x" + len);
            return new BsonDocument { { "ReqId", new BsonDocument { { "$gte", p }, { "$lt", upper } } }, { "CreatedAt", NoMatch } };
        }
        return
        [
            new("exact", "ReqId == value (fix shape)", new BsonDocument("ReqId", id), null, 0, false),
            new("typeInt", "ReqId == Int32 (type mismatch)", new BsonDocument("ReqId", 12345), null, 0, false),
            new("typeUuid", "ReqId == UUID binary (type mismatch)", new BsonDocument("ReqId", new BsonBinaryData(Guid.Parse(id), GuidRepresentation.Standard)), null, 0, false),
            new("walk4", "ReqId 4-hex prefix range + unindexed CreatedAt (~1/65536 of keys)", Walk(4), null, 0, false),
            new("walk3", "ReqId 3-hex prefix range + unindexed CreatedAt (~1/4096 of keys)", Walk(3), null, 0, false),
            new("walk2", "ReqId 2-hex prefix range + unindexed CreatedAt (~1/256 of keys)", Walk(2), null, 0, false),
            new("skip10k", "{} sort _id skip 10000", new BsonDocument(), new BsonDocument("_id", 1), 10_000, false),
            new("sortIdWalk", "unindexed CreatedAt + sort _id (walks the whole _id index)", new BsonDocument("CreatedAt", NoMatch), new BsonDocument("_id", 1), 0, true),
            new("fullScan", "unindexed CreatedAt (collection scan)", new BsonDocument("CreatedAt", NoMatch), null, 0, true),
        ];
    }

    private static Task<BsonDocument?> RunShapeAsync(IMongoCollection<BsonDocument> coll, Shape s, TimeSpan? maxTime, CancellationToken ct)
    {
        var f = coll.Find(s.Filter, new FindOptions { MaxTime = maxTime }).Project<BsonDocument>(new BsonDocument("_id", 1));
        if (s.Sort is not null) f = f.Sort(s.Sort);
        if (s.Skip > 0) f = f.Skip(s.Skip);
        return f.Limit(1).FirstOrDefaultAsync(ct)!;
    }

    private static bool IsServerCap(Exception? ex) =>
        ex is MongoExecutionTimeoutException
        || (ex is MongoCommandException m && (m.Code == 50 || m.CodeName == "MaxTimeMSExpired"))
        || (ex?.Message.Contains("408", StringComparison.Ordinal) ?? false)
        || (ex?.Message.Contains("exceeded time limit", StringComparison.OrdinalIgnoreCase) ?? false);

    private static MongoClient AdminClient(string conn)
    {
        var s = ClientProfile.Parse("bp").BuildSettings(conn);
        s.MaxConnectionPoolSize = 4;
        s.SocketTimeout = TimeSpan.Zero; // infinite: explains on large collections
        s.ApplicationName = "repro-admin";
        return new MongoClient(s);
    }

    private static long _heavyNo;

    /// <summary>
    /// Customer-profile settings with a per-client capturing ClusterConfigurator: the ClusterKey differs, so every heavy
    /// worker gets its OWN cluster/connection. (Identical settings would share one registry cluster with pool size 1 and
    /// serialize all workers on a single connection - that measures client queuing, not the server.)
    /// </summary>
    private static MongoClientSettings HeavySettings(string conn)
    {
        var s = ClientProfile.Parse("customer").BuildSettings(conn);
        s.ApplicationName = "repro-t5-scan";
        var n = Interlocked.Increment(ref _heavyNo);
        s.ClusterConfigurator = _ => { GC.KeepAlive(n); };
        return s;
    }

    /// <summary>One query with its own customer-profile client; client gives up after giveUp.</summary>
    private static async Task<OneResult> RunOneAsync(string conn, string variant, Shape s, TimeSpan? maxTime, TimeSpan giveUp, CancellationToken ct)
    {
        using var client = new MongoClient(HeavySettings(conn));
        var coll = client.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(variant));
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cap.CancelAfter(giveUp);
        var sw = Stopwatch.StartNew();
        try { await RunShapeAsync(coll, s, maxTime, cap.Token); return new OneResult(sw.Elapsed.TotalMilliseconds, null, false); }
        catch (OperationCanceledException ex) { return new OneResult(sw.Elapsed.TotalMilliseconds, ex, true); }
        catch (Exception ex) { return new OneResult(sw.Elapsed.TotalMilliseconds, ex, false); }
    }

    /// <summary>K workers (own customer-profile client each, pool 1) repeat a shape without maxTimeMS until the phase ends.</summary>
    private static async Task<LoadStats> ShapeLoadAsync(ReproRun run, string conn, string variant, Func<Shape> next, int workers, TimeSpan length, string step)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(run.Ct);
        cts.CancelAfter(length);
        var lat = new ConcurrentBag<double>();
        int done = 0, cancelled = 0, other = 0;
        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            using var client = new MongoClient(HeavySettings(conn));
            var coll = client.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Input(variant));
            while (!cts.IsCancellationRequested)
            {
                var s = next();
                var sw = Stopwatch.StartNew();
                try
                {
                    await RunShapeAsync(coll, s, null, cts.Token);
                    lat.Add(sw.Elapsed.TotalMilliseconds);
                    Interlocked.Increment(ref done);
                    run.Log.Event(new ReproEvent { Phase = "t5.heavy", Step = $"{step}/{s.Name}", Ok = true, DurationMs = sw.Elapsed.TotalMilliseconds });
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (IsServerCap(ex)) Interlocked.Increment(ref cancelled); else Interlocked.Increment(ref other);
                    run.Log.Event(ReproEvent.FromException("t5.heavy", ex, sw.Elapsed.TotalMilliseconds, step: $"{step}/{s.Name}"));
                }
            }
        })).ToList();
        await Task.WhenAll(tasks);
        var (p50, p99, _) = Percentiles.Summary(lat.ToList());
        return new LoadStats(done, cancelled, other, p50, p99);
    }

    /// <summary>Sequential indexed FindOne (persistent client) + a raw new-connection handshake every 10th probe.</summary>
    private static async Task<PhaseStats> ProbeLoopAsync(ReproRun run, IMongoCollection<BsonDocument> coll, RawProbe raw, long seeded, string variant, string step,
        TimeSpan every, TimeSpan length)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(run.Ct);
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

    private static async Task<string> ExplainShapeAsync(IMongoClient c, string coll, Shape s, string verbosity, TimeSpan giveUp, CancellationToken ct)
    {
        var find = new BsonDocument { { "find", coll }, { "filter", s.Filter }, { "limit", 1 } };
        if (s.Sort is not null) find.Add("sort", s.Sort);
        if (s.Skip > 0) find.Add("skip", s.Skip);
        using var cap = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cap.CancelAfter(giveUp);
        var r = await c.GetDatabase(Names.Database).RunCommandAsync<BsonDocument>(new BsonDocument { { "explain", find }, { "verbosity", verbosity } }, cancellationToken: cap.Token);
        var json = r.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
        return Scrub.Text(json.Length > 8000 ? json[..8000] : json)!;
    }

    private static string Stages(string explainJson)
    {
        var stages = Regex.Matches(explainJson, "\"stage\"\\s*:\\s*\"([A-Za-z_]+)\"").Select(m => m.Groups[1].Value).Distinct().ToArray();
        return stages.Length == 0 ? "n/a" : string.Join(" > ", stages);
    }

    /// <summary>Largest value of each examined/returned/time counter found anywhere in the explain output.</summary>
    internal static string Counters(string explainJson)
    {
        var found = Regex.Matches(explainJson, "\"(totalKeysExamined|totalDocsExamined|keysExamined|docsExamined|nReturned|executionTimeMillis|executionTimeMillisEstimate)\"\\s*:\\s*\\{?\\s*(?:\"\\$numberLong\"\\s*:\\s*\")?([0-9.]+)")
            .GroupBy(m => m.Groups[1].Value).Select(g => $"{g.Key} {g.Max(m => double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))}").ToArray();
        return found.Length == 0 ? "no examined counters in explain output" : string.Join(", ", found);
    }

    private static string CodeOf(Exception ex) => ex is MongoCommandException mce ? $" (code {mce.Code} {mce.CodeName})" : "";

    /// <summary>Best effort: kill server operations started by the T5 heavy-query clients.</summary>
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
