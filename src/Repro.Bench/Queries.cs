using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Cli;
using Repro.Common.Data;
using Repro.Common.Logging;

namespace Repro.Bench;

/// <summary>
/// Q suite: query-engine behaviour on the same data on both systems (explain plan + timing), and M2 (change streams).
/// Every check emits one bench.result: verdict = plan class (IXSCAN / COLLSCAN / ... / error), metrics, plan chain.
/// </summary>
public static class Queries
{
    public const string QColl = "bench_q";
    public const string GrowthColl = "bench_growth";
    public static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(150);
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Words = "alpha beta gamma delta epsilon zeta theta kappa lambda sigma omega design page layer text image shape color font slide chart table group frame".Split(' ');

    public sealed record Check(string Id, string Name, BsonDocument Cmd, bool Explain = true);

    // ------------------------------------------------------------------ data
    public static BsonDocument QDoc(long i)
    {
        var r = new Random((int)(i * 7919 % int.MaxValue));
        var d = new BsonDocument
        {
            { "tenant", $"t{i % 100}" },
            { "type", $"TYPE_{r.Next(10)}" },
            { "status", $"S{r.Next(5)}" },
            { "createdAt", Epoch.AddSeconds(r.Next(0, 365 * 86400)) },
            { "updatedAt", Epoch.AddSeconds(r.Next(0, 365 * 86400)) },
            { "seq", i },
            { "path", $"DRIVE:/folder-{i % 5000}/item-{i}" },
            { "body", string.Join(' ', Enumerable.Range(0, 110).Select(_ => Words[r.Next(Words.Length)])) },
        };
        if (i % 2 == 0) d.Add("f", (int)(i % 1000));
        return d;
    }

    private static readonly (string Name, BsonDocument Keys, BsonDocument? Partial)[] QIndexes =
    [
        ("ix_tenant_type_created", new BsonDocument { { "tenant", 1 }, { "type", 1 }, { "createdAt", 1 } }, null),
        ("ix_tenant_created", new BsonDocument { { "tenant", 1 }, { "createdAt", -1 } }, null),
        ("ix_updated", new BsonDocument("updatedAt", 1), null),
        ("ix_path", new BsonDocument("path", 1), null),
        ("ix_seq", new BsonDocument("seq", 1), null),
        ("ix_status", new BsonDocument("status", 1), null),
        ("ix_partial_f_type", new BsonDocument { { "f", 1 }, { "type", 1 } }, new BsonDocument("f", new BsonDocument("$exists", true))),
    ];

    public static async Task CreateQIndexesAsync(IMongoCollection<BsonDocument> coll, CancellationToken ct)
    {
        foreach (var (name, keys, partial) in QIndexes)
        {
            var o = new CreateIndexOptions<BsonDocument> { Name = name };
            if (partial is not null) o.PartialFilterExpression = partial;
            await coll.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys, o), cancellationToken: ct).ConfigureAwait(false);
        }
    }

    public static async Task LoadAsync(Bench b, IMongoCollection<BsonDocument> coll, long from, long to, Func<long, BsonDocument> make, int threads = 32, int batch = 1000)
    {
        long next = from - batch;
        var sw = Stopwatch.StartNew();
        await Parallel.ForEachAsync(Enumerable.Range(0, threads), b.Ct, async (_, ct) =>
        {
            while (true)
            {
                var first = Interlocked.Add(ref next, batch);
                if (first >= to) break;
                var n = (int)Math.Min(batch, to - first);
                try { await coll.InsertManyAsync(Enumerable.Range(0, n).Select(k => make(first + k)), new InsertManyOptions { IsOrdered = false }, ct).ConfigureAwait(false); }
                catch (MongoBulkWriteException ex) when (ex.WriteErrors.All(e => e.Category == ServerErrorCategory.DuplicateKey)) { }
            }
        }).ConfigureAwait(false);
        b.Log.Info($"Loaded {coll.CollectionNamespace.CollectionName} {from} -> {to} in {sw.Elapsed:hh\\:mm\\:ss}.");
    }

    public static async Task<int> QSetupAsync(Args a)
    {
        var count = a.Int("count", 2_000_000);
        await using var b = await Bench.StartAsync("QSETUP", a, [new("count", count.ToString())]).ConfigureAwait(false);
        using var c = b.Client(64);
        var coll = Bench.Coll(c, QColl);
        var have = await coll.EstimatedDocumentCountAsync(cancellationToken: b.Ct).ConfigureAwait(false);
        if (have < count)
        {
            await CreateQIndexesAsync(coll, b.Ct).ConfigureAwait(false);
            await LoadAsync(b, coll, have, count, QDoc).ConfigureAwait(false);
        }
        b.Run.Footer(Verdict.NotReproduced, $"{QColl}: {await coll.EstimatedDocumentCountAsync(cancellationToken: b.Ct).ConfigureAwait(false)} documents");
        return 0;
    }

    // ------------------------------------------------------------------ checks
    private static BsonDocument Find(string coll, BsonDocument filter, BsonDocument? sort = null, int? limit = 20, BsonDocument? projection = null, BsonDocument? hint = null)
    {
        var d = new BsonDocument { { "find", coll }, { "filter", filter } };
        if (sort is not null) d.Add("sort", sort);
        if (limit is { } l) d.Add("limit", l);
        if (projection is not null) d.Add("projection", projection);
        if (hint is not null) d.Add("hint", hint);
        return d;
    }

    private static BsonDocument Agg(string coll, BsonArray pipeline, bool allowDisk) =>
        new() { { "aggregate", coll }, { "pipeline", pipeline }, { "cursor", new BsonDocument() }, { "allowDiskUse", allowDisk } };

    private static BsonRegularExpression Rx(string p, string o = "") => new(p, o);

    public static List<Check> Checks()
    {
        var q = QColl;
        var mid = Epoch.AddDays(180);
        var recent = Epoch.AddDays(360);
        var input = Names.Input("aged");
        var output = Names.Output("aged");
        var t7 = new BsonDocument("tenant", "t7");
        return
        [
            new("Q1a", "equality + sort covered by compound index, limit 20", Find(q, new BsonDocument { { "tenant", "t7" }, { "type", "TYPE_3" } }, new BsonDocument("createdAt", 1))),
            new("Q1b", "equality + sort on 2-field index (desc), limit 20", Find(q, t7, new BsonDocument("createdAt", -1))),
            new("Q1c", "range + sort on an unindexed field, limit 20", Find(q, new BsonDocument("createdAt", new BsonDocument("$gte", mid)), new BsonDocument("createdAt", 1))),
            new("Q1d", "{} sort _id, limit 20", Find(q, new BsonDocument(), new BsonDocument("_id", 1))),
            new("Q2a", "compound index prefix only", Find(q, t7, limit: 100)),
            new("Q2b", "compound index non-prefix field", Find(q, new BsonDocument("type", "TYPE_3"), limit: 100)),
            new("Q2c", "ESR: equality, equality, range + sort", Find(q, new BsonDocument { { "tenant", "t7" }, { "type", "TYPE_3" }, { "createdAt", new BsonDocument("$gte", mid) } }, new BsonDocument("createdAt", 1))),
            new("Q3a", "$in on index prefix + sort (sort merge?)", Find(q, new BsonDocument { { "tenant", new BsonDocument("$in", new BsonArray { "t1", "t2", "t3" }) }, { "type", "TYPE_3" } }, new BsonDocument("createdAt", 1))),
            new("Q3b", "$or on 2nd field + sort (sort merge?)", Find(q, new BsonDocument { { "tenant", "t7" }, { "$or", new BsonArray { new BsonDocument("type", "TYPE_1"), new BsonDocument("type", "TYPE_2") } } }, new BsonDocument("createdAt", 1))),
            new("Q3c", "$ne on indexed field", Find(q, new BsonDocument("status", new BsonDocument("$ne", "S0")))),
            new("Q3d", "$nin on indexed field", Find(q, new BsonDocument("status", new BsonDocument("$nin", new BsonArray { "S0", "S1" })))),
            new("Q3e", "$exists true on partially indexed field", Find(q, new BsonDocument("f", new BsonDocument("$exists", true)))),
            new("Q3f", "field == null", Find(q, new BsonDocument("f", BsonNull.Value))),
            new("Q4a", "anchored prefix regex", Find(q, new BsonDocument("path", Rx("^DRIVE:/folder-42/")), limit: 100)),
            new("Q4b", "unanchored regex", Find(q, new BsonDocument("path", Rx("folder-42/item")), limit: 100)),
            new("Q4c", "anchored case-insensitive regex", Find(q, new BsonDocument("path", Rx("^drive:/folder-42/", "i")), limit: 100)),
            new("Q4d", "prefix as $gte/$lt range (rewrite)", Find(q, new BsonDocument("path", new BsonDocument { { "$gte", "DRIVE:/folder-42/" }, { "$lt", "DRIVE:/folder-42/\uffff" } }), limit: 100)),
            new("Q5", "covered query (projection of indexed fields only)", Find(q, new BsonDocument { { "tenant", "t7" }, { "type", "TYPE_3" } }, projection: new BsonDocument { { "_id", 0 }, { "tenant", 1 }, { "type", 1 }, { "createdAt", 1 } }, limit: 100)),
            new("Q6a", "two candidate indexes (tenant vs updatedAt range)", Find(q, new BsonDocument { { "tenant", "t7" }, { "updatedAt", new BsonDocument("$gte", recent) } })),
            new("Q6b", "same with hint ix_updated", Find(q, new BsonDocument { { "tenant", "t7" }, { "updatedAt", new BsonDocument("$gte", recent) } }, hint: new BsonDocument("updatedAt", 1))),
            new("Q7a", "countDocuments({}) on calc_input (~250 GB)", new BsonDocument { { "aggregate", input }, { "pipeline", new BsonArray { new BsonDocument("$match", new BsonDocument()), new BsonDocument("$group", new BsonDocument { { "_id", 1 }, { "n", new BsonDocument("$sum", 1) } }) } }, { "cursor", new BsonDocument() } }),
            new("Q7b", "estimatedDocumentCount (count command) on calc_input", new BsonDocument("count", input), Explain: false),
            new("Q7c", "distinct Status on calc_output (unindexed)", new BsonDocument { { "distinct", output }, { "key", "Status" } }),
            new("Q8a", "$group high cardinality (2M groups), allowDiskUse false", Agg(q, [new BsonDocument("$group", new BsonDocument { { "_id", "$seq" }, { "c", new BsonDocument("$sum", 1) } }), new BsonDocument("$count", "groups")], false), Explain: false),
            new("Q8b", "$group high cardinality, allowDiskUse true", Agg(q, [new BsonDocument("$group", new BsonDocument { { "_id", "$seq" }, { "c", new BsonDocument("$sum", 1) } }), new BsonDocument("$count", "groups")], true), Explain: false),
            new("Q8c", "unindexed $sort of ~2 GB, allowDiskUse false", Agg(q, [new BsonDocument("$sort", new BsonDocument("body", 1)), new BsonDocument("$limit", 1)], false), Explain: false),
            new("Q8d", "unindexed $sort of ~2 GB, allowDiskUse true", Agg(q, [new BsonDocument("$sort", new BsonDocument("body", 1)), new BsonDocument("$limit", 1)], true), Explain: false),
            new("Q12a", "partial index {f $exists}: query f $in + type", Find(q, new BsonDocument { { "f", new BsonDocument("$in", new BsonArray { 1, 2, 3 }) }, { "type", "TYPE_3" } })),
            new("Q12b", "partial index: query f == value + type", Find(q, new BsonDocument { { "f", 4 }, { "type", "TYPE_3" } })),
            new("Q12c", "partial index: query matches partialFilterExpression exactly + type", Find(q, new BsonDocument { { "f", new BsonDocument("$exists", true) }, { "type", "TYPE_3" } })),
            new("Q13a", "equality + sort desc, no range on the sort field", Find(q, t7, new BsonDocument("createdAt", -1))),
            new("Q13b", "same + createdAt <= now (range on the sort field)", Find(q, new BsonDocument { { "tenant", "t7" }, { "createdAt", new BsonDocument("$lte", DateTime.UtcNow) } }, new BsonDocument("createdAt", -1))),
            new("Q13c", "seq range with a sort matching the index", Find(q, new BsonDocument("seq", new BsonDocument { { "$gte", 1000 }, { "$lt", 1100 } }), new BsonDocument("seq", 1), limit: 100)),
            new("Q13d", "seq range without the sort", Find(q, new BsonDocument("seq", new BsonDocument { { "$gte", 1000 }, { "$lt", 1100 } }), limit: 100)),
            new("Q13e", "compound equality + an extra unneeded filter field", Find(q, new BsonDocument { { "tenant", "t7" }, { "type", "TYPE_3" }, { "status", "S1" } })),
            new("Q13f", "compound equality without the extra field", Find(q, new BsonDocument { { "tenant", "t7" }, { "type", "TYPE_3" } })),
        ];
    }

    public static string Classify(string plan)
    {
        var p = plan.ToUpperInvariant();
        var parts = new List<string>();
        if (p.Contains("COLLSCAN")) parts.Add("COLLSCAN");
        if (p.Contains("IXSCAN") || p.Contains("INDEX")) parts.Add("IXSCAN");
        if (p.Contains("SORT_MERGE")) parts.Add("SORT_MERGE");
        else if (System.Text.RegularExpressions.Regex.IsMatch(p, @"(^|[ >])SORT($| )")) parts.Add("SORT");
        if (System.Text.RegularExpressions.Regex.IsMatch(p, @"(^|[ >])OR($| )")) parts.Add("OR");
        if (!p.Contains("FETCH") && parts.Contains("IXSCAN") && !parts.Contains("COLLSCAN")) parts.Add("no FETCH");
        return parts.Count == 0 ? plan : string.Join("+", parts);
    }

    /// <summary>Explain (executionStats) + 3 timed executions of one command; emits bench.result.</summary>
    public static async Task<(string Plan, double P50)> RunCheckAsync(Bench b, IMongoDatabase db, Check ck, string? note = null, IDictionary<string, object?>? extra = null)
    {
        var m = new Dictionary<string, object?>();
        var plan = "n/a";
        var verdict = "ok";
        if (ck.Explain)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var ex = await db.RunCommandAsync<BsonDocument>(new BsonDocument { { "explain", ck.Cmd }, { "verbosity", "executionStats" }, { "maxTimeMS", (int)MaxTime.TotalMilliseconds } }, cancellationToken: b.Ct).ConfigureAwait(false);
                m["explainMs"] = Bench.R(sw.Elapsed.TotalMilliseconds);
                var (p, counters) = QueryShapes.Parse(ex);
                plan = p;
                foreach (var kv in counters) m[kv.Key] = kv.Value;
                verdict = Classify(plan);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { m["explainError"] = LatencyHistogram.ErrorKey(ex); verdict = "explain error"; }
        }
        var times = new List<double>();
        for (var i = 0; i < 3 && !b.Ct.IsCancellationRequested; i++)
        {
            var cmd = ck.Cmd.DeepClone().AsBsonDocument;
            cmd["maxTimeMS"] = (int)MaxTime.TotalMilliseconds;
            var sw = Stopwatch.StartNew();
            try
            {
                var r = await db.RunCommandAsync<BsonDocument>(cmd, cancellationToken: b.Ct).ConfigureAwait(false);
                times.Add(sw.Elapsed.TotalMilliseconds);
                if (i == 0) m["returned"] = Returned(r);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                m["error"] = LatencyHistogram.ErrorKey(ex);
                m["errorAfterMs"] = Bench.R(sw.Elapsed.TotalMilliseconds);
                if (ex is MongoCommandException mce) m["errorMessage"] = Scrub.Text(mce.ErrorMessage?.Length > 160 ? mce.ErrorMessage[..160] : mce.ErrorMessage);
                verdict = ck.Explain ? verdict + "; exec error" : "error";
                break;
            }
        }
        var p50 = times.Count == 0 ? double.NaN : times.OrderBy(t => t).ElementAt(times.Count / 2);
        m["p50Ms"] = Bench.R(p50);
        m["runs"] = times.Count;
        if (note is not null) m["note"] = note;
        if (extra is not null) foreach (var kv in extra) m[kv.Key] = kv.Value;
        b.Result($"{ck.Id} {ck.Name}", verdict, m, ck.Explain ? plan : null);
        return (plan, p50);
    }

    private static object? Returned(BsonDocument r)
    {
        if (r.TryGetValue("cursor", out var c) && c.IsBsonDocument && c["firstBatch"] is BsonArray fb)
            return fb.Count == 1 && fb[0].IsBsonDocument && fb[0].AsBsonDocument.TryGetValue("n", out var n1) && n1.IsNumeric ? n1.ToInt64() : fb.Count;
        if (r.TryGetValue("n", out var n)) return n.ToInt64();
        if (r.TryGetValue("values", out var v) && v.IsBsonArray) return v.AsBsonArray.Count;
        return null;
    }

    public static async Task<int> QAsync(Args a)
    {
        var ids = a.List("ids", "Q1,Q2,Q3,Q4,Q5,Q6,Q7,Q8,Q12,Q13");
        await using var b = await Bench.StartAsync("Q", a, [new("ids", string.Join(",", ids))]).ConfigureAwait(false);
        using var c = b.Client(4, socketTimeout: TimeSpan.Zero);
        var db = c.GetDatabase(Names.Database);
        if (await Bench.Coll(c, QColl).EstimatedDocumentCountAsync(cancellationToken: b.Ct).ConfigureAwait(false) == 0)
            throw new InvalidOperationException($"{QColl} is empty: run 'qsetup' first.");
        foreach (var ck in Checks().Where(k => ids.Any(id => k.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase) && (k.Id.Length == id.Length || !char.IsDigit(k.Id[id.Length])))))
        {
            if (b.Ct.IsCancellationRequested) break;
            await RunCheckAsync(b, db, ck).ConfigureAwait(false);
        }
        b.Run.Footer(Verdict.NotReproduced, "Q checks done");
        return 0;
    }

    // ------------------------------------------------------------------ Q9: T5 shapes on calc_input
    public static async Task<int> Q9Async(Args a)
    {
        await using var b = await Bench.StartAsync("Q9", a, [new("maxTimeSec", MaxTime.TotalSeconds.ToString())]).ConfigureAwait(false);
        using var c = b.Client(4, socketTimeout: TimeSpan.Zero);
        var db = c.GetDatabase(Names.Database);
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        foreach (var s in QueryShapes.For(seeded))
        {
            if (b.Ct.IsCancellationRequested) break;
            var ck = new Check($"Q9.{s.Name}", s.Describe, QueryShapes.FindCommand(Names.Input("aged"), s), Explain: !s.Unbounded);
            await RunCheckAsync(b, db, ck, note: s.Unbounded ? $"unbounded: client maxTimeMS {MaxTime.TotalSeconds:0} s; DocumentDB's default limit is 120 s" : null).ConfigureAwait(false);
        }
        b.Run.Footer(Verdict.NotReproduced, "Q9 done");
        return 0;
    }

    // ------------------------------------------------------------------ Q14 / Q16 shared: plans of the growth collection
    private static readonly BsonDocument IxReqId = new("ReqId", 1);
    private static readonly BsonDocument IxReqIdCreated = new() { { "ReqId", 1 }, { "CreatedAt", 1 } };

    public static BsonDocument GrowthDoc(long i, string pad) => new()
    {
        { "ReqId", ReqIds.For(i) }, { "CreatedAt", Epoch.AddSeconds(i % 31_536_000) }, { "Status", $"S{i % 5}" }, { "Payload", pad },
    };

    private static IEnumerable<Check> GrowthChecks(long n, string suffix)
    {
        var id = ReqIds.Random(n);
        BsonDocument WalkF(int len) => QueryShapes.Walk(id, len);
        foreach (var len in new[] { 3, 2, 1 })
        {
            yield return new($"Q16.walk{len}.{suffix}", $"walk {len}-hex prefix (~1/{1 << (4 * len)}) + unindexed filter, index {{ReqId:1}} (customer shape)", Find(GrowthColl, WalkF(len), limit: 1, projection: new BsonDocument("_id", 1), hint: IxReqId));
            yield return new($"Q16.walk{len}-rightIx.{suffix}", $"same walk with the right index {{ReqId:1, CreatedAt:1}}", Find(GrowthColl, WalkF(len), limit: 1, projection: new BsonDocument("_id", 1), hint: IxReqIdCreated));
            yield return new($"Q16.walk{len}-planner.{suffix}", $"same walk, no hint (planner's choice)", Find(GrowthColl, WalkF(len), limit: 1, projection: new BsonDocument("_id", 1)));
        }
        yield return new($"Q16.exact.{suffix}", "exact ReqId (fix shape)", Find(GrowthColl, new BsonDocument("ReqId", id), limit: 1, projection: new BsonDocument("_id", 1)));
    }

    public static async Task<int> Q16Async(Args a)
    {
        var sizes = a.List("sizes", "1000000,5000000,20000000").Select(long.Parse).ToArray();
        var docKb = a.Int("doc-kb", 2);
        var settleMin = a.Int("settle-min", 10);
        var keep = a.Bool("keep", false);
        await using var b = await Bench.StartAsync("Q16", a, [new("sizes", string.Join(",", sizes)), new("docKb", docKb.ToString()), new("settleMin", settleMin.ToString())]).ConfigureAwait(false);
        using var c = b.Client(64, socketTimeout: TimeSpan.Zero);
        var db = c.GetDatabase(Names.Database);
        var coll = db.GetCollection<BsonDocument>(GrowthColl);
        await db.DropCollectionAsync(GrowthColl, b.Ct).ConfigureAwait(false);
        await coll.Indexes.CreateManyAsync([new CreateIndexModel<BsonDocument>(IxReqId), new CreateIndexModel<BsonDocument>(IxReqIdCreated)], b.Ct).ConfigureAwait(false);
        var pad = new string('p', docKb * 1024 - 120);
        long have = 0;
        try
        {
            foreach (var n in sizes)
            {
                if (b.Ct.IsCancellationRequested) break;
                await LoadAsync(b, coll, have, n, i => GrowthDoc(i, pad)).ConfigureAwait(false);
                have = n;
                var extra = new Dictionary<string, object?> { ["docs"] = n, ["approxGb"] = Math.Round(n * docKb / 1024.0 / 1024.0, 1) };
                foreach (var ck in GrowthChecks(n, "fresh")) { if (b.Ct.IsCancellationRequested) break; await RunCheckAsync(b, db, ck, extra: extra).ConfigureAwait(false); }
                b.Log.Info($"Q16: {n} documents; waiting {settleMin} min before the settled pass (statistics warm-up, Q14).");
                await Task.Delay(TimeSpan.FromMinutes(settleMin), b.Ct).ConfigureAwait(false);
                foreach (var ck in GrowthChecks(n, "settled")) { if (b.Ct.IsCancellationRequested) break; await RunCheckAsync(b, db, ck, extra: extra).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { }
        finally
        {
            if (!keep) { await db.DropCollectionAsync(GrowthColl).ConfigureAwait(false); b.Log.Info($"Q16: dropped {GrowthColl}."); }
        }
        b.Run.Footer(Verdict.NotReproduced, "Q16 done");
        return 0;
    }

    // ------------------------------------------------------------------ Q14: statistics warm-up on a freshly bulk-loaded collection
    public static async Task<int> Q14Async(Args a)
    {
        var count = a.Int("count", 2_000_000);
        var waitMin = a.Int("wait-min", 30);
        var keep = a.Bool("keep", false);
        const string coll14 = "bench_q14";
        await using var b = await Bench.StartAsync("Q14", a, [new("count", count.ToString()), new("waitMin", waitMin.ToString())]).ConfigureAwait(false);
        using var c = b.Client(64, socketTimeout: TimeSpan.Zero);
        var db = c.GetDatabase(Names.Database);
        await db.DropCollectionAsync(coll14, b.Ct).ConfigureAwait(false);
        var coll = db.GetCollection<BsonDocument>(coll14);
        await CreateQIndexesAsync(coll, b.Ct).ConfigureAwait(false);
        await LoadAsync(b, coll, 0, count, QDoc).ConfigureAwait(false);
        var ids = new[] { "Q6a", "Q13a", "Q13e", "Q1c", "Q3b" };
        List<Check> Mine(string pass) => Checks().Where(k => ids.Contains(k.Id))
            .Select(k => k with { Id = $"Q14.{k.Id}.{pass}", Cmd = Retarget(k.Cmd, coll14) }).ToList();
        try
        {
            var before = new Dictionary<string, string>();
            foreach (var ck in Mine("fresh")) before[ck.Id.Split('.')[1]] = (await RunCheckAsync(b, db, ck).ConfigureAwait(false)).Plan;
            // "Normal load" during the wait: indexed reads on the new collection.
            using var stopLoad = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
            var load = Task.Run(async () =>
            {
                while (!stopLoad.IsCancellationRequested)
                {
                    try { await coll.Find(new BsonDocument { { "tenant", $"t{Random.Shared.Next(100)}" }, { "type", "TYPE_1" } }).Limit(20).ToListAsync(stopLoad.Token).ConfigureAwait(false); }
                    catch { }
                }
            });
            try { await Task.Delay(TimeSpan.FromMinutes(waitMin), b.Ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
            stopLoad.Cancel();
            try { await load.ConfigureAwait(false); } catch { }
            foreach (var ck in Mine("after-wait"))
            {
                var key = ck.Id.Split('.')[1];
                var (plan, _) = await RunCheckAsync(b, db, ck).ConfigureAwait(false);
                if (before.TryGetValue(key, out var p0) && p0 != "n/a")
                    b.Result($"Q14 {key} plan after {waitMin} min vs right after load", p0 == plan ? "same" : "different",
                        new Dictionary<string, object?> { ["planFresh"] = p0, ["planAfterWait"] = plan });
            }
            string refresh;
            try { await db.RunCommandAsync<BsonDocument>(new BsonDocument("planCacheClear", coll14), cancellationToken: b.Ct).ConfigureAwait(false); refresh = "planCacheClear ok"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { refresh = $"planCacheClear {LatencyHistogram.ErrorKey(ex)}"; }
            foreach (var ck in Mine("after-refresh")) await RunCheckAsync(b, db, ck, note: refresh).ConfigureAwait(false);
        }
        finally { if (!keep) await db.DropCollectionAsync(coll14).ConfigureAwait(false); }
        b.Run.Footer(Verdict.NotReproduced, "Q14 done");
        return 0;
    }

    private static BsonDocument Retarget(BsonDocument cmd, string coll)
    {
        var d = cmd.DeepClone().AsBsonDocument;
        var first = d.GetElement(0).Name;
        d[first] = coll;
        return d;
    }

    // ------------------------------------------------------------------ Q10: index build under write load
    public static async Task<int> Q10Async(Args a)
    {
        var count = a.Int("count", 10_000_000);
        var docKb = a.Int("doc-kb", 2);
        var writers = a.Int("writers", 64);
        const string collIdx = "bench_idx";
        await using var b = await Bench.StartAsync("Q10", a, [new("count", count.ToString()), new("docKb", docKb.ToString()), new("writers", writers.ToString())]).ConfigureAwait(false);
        using var c = b.Client(writers + 8, socketTimeout: TimeSpan.Zero);
        var db = c.GetDatabase(Names.Database);
        await db.DropCollectionAsync(collIdx, b.Ct).ConfigureAwait(false);
        var coll = db.GetCollection<BsonDocument>(collIdx);
        var pad = new string('p', docKb * 1024 - 120);
        try
        {
            await LoadAsync(b, coll, 0, count, i => new BsonDocument { { "_id", i }, { "k", (int)(i % 100_000) }, { "u", i }, { "v", 0 }, { "Payload", pad } }).ConfigureAwait(false);
            foreach (var (name, keys, unique) in new[] { ("k_1", new BsonDocument("k", 1), false), ("u_1", new BsonDocument("u", 1), true) })
            {
                var h = new LatencyHistogram();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
                var w = Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var sw = Stopwatch.StartNew();
                        try { await coll.UpdateOneAsync(new BsonDocument("_id", Random.Shared.NextInt64(count)), new BsonDocument("$inc", new BsonDocument("v", 1)), cancellationToken: stop.Token).ConfigureAwait(false); h.Record(sw.Elapsed.TotalMilliseconds); }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                        catch (Exception ex) { h.Error(ex); }
                    }
                })).ToArray();
                await Task.Delay(TimeSpan.FromSeconds(60), b.Ct).ConfigureAwait(false);
                var baseP99 = h.Percentile(99);
                var baseN = h.Count;
                var during = new LatencyHistogram();
                h = during;
                var sw2 = Stopwatch.StartNew();
                string? err = null;
                try { await coll.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys, new CreateIndexOptions { Name = name, Unique = unique }), cancellationToken: b.Ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { err = LatencyHistogram.ErrorKey(ex); }
                var buildMs = sw2.Elapsed.TotalMilliseconds;
                stop.Cancel();
                try { await Task.WhenAll(w).ConfigureAwait(false); } catch { }
                b.Result($"Q10 index build {name}{(unique ? " (unique)" : "")} on {count} docs under {writers} writers", err is null ? "built" : "error", new Dictionary<string, object?>
                {
                    ["buildSec"] = Math.Round(buildMs / 1000, 1), ["writeP99BeforeMs"] = Bench.R(baseP99), ["writeOpsPerSecBefore"] = Math.Round(baseN / 60.0, 1),
                    ["writeP99DuringMs"] = Bench.R(during.Percentile(99)), ["writeMaxDuringMs"] = Bench.R(during.Percentile(100)),
                    ["writeOpsPerSecDuring"] = Math.Round(during.Count / Math.Max(1, buildMs / 1000), 1), ["writeErrorsDuring"] = during.ErrorCount, ["error"] = err,
                });
            }
        }
        finally { await db.DropCollectionAsync(collIdx).ConfigureAwait(false); }
        b.Run.Footer(Verdict.NotReproduced, "Q10 done");
        return 0;
    }

    // ------------------------------------------------------------------ Q11: limits
    public static async Task<int> Q11Async(Args a)
    {
        await using var b = await Bench.StartAsync("Q11", a, []).ConfigureAwait(false);
        using var c = b.Client(8, socketTimeout: TimeSpan.Zero);
        var db = c.GetDatabase(Names.Database);
        var q = db.GetCollection<BsonDocument>(QColl);
        const string txColl = "bench_tx";
        await db.DropCollectionAsync(txColl, b.Ct).ConfigureAwait(false);
        await db.CreateCollectionAsync(txColl, cancellationToken: b.Ct).ConfigureAwait(false);
        var tx = db.GetCollection<BsonDocument>(txColl);

        async Task TxAsync(int holdSec)
        {
            var sw = Stopwatch.StartNew();
            string outcome;
            try
            {
                using var s = await c.StartSessionAsync(cancellationToken: b.Ct).ConfigureAwait(false);
                s.StartTransaction();
                await tx.InsertOneAsync(s, new BsonDocument("hold", holdSec), cancellationToken: b.Ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(holdSec), b.Ct).ConfigureAwait(false);
                await s.CommitTransactionAsync(b.Ct).ConfigureAwait(false);
                outcome = "committed";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { outcome = LatencyHistogram.ErrorKey(ex); }
            b.Result($"Q11 transaction held {holdSec} s", outcome == "committed" ? "ok" : "error", new Dictionary<string, object?> { ["outcome"] = outcome, ["elapsedSec"] = Math.Round(sw.Elapsed.TotalSeconds, 1) });
        }

        async Task CursorAsync(int idleMin)
        {
            string outcome;
            try
            {
                using var cur = await q.FindAsync(new BsonDocument(), new FindOptions<BsonDocument> { BatchSize = 2 }, b.Ct).ConfigureAwait(false);
                await cur.MoveNextAsync(b.Ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMinutes(idleMin), b.Ct).ConfigureAwait(false);
                var more = await cur.MoveNextAsync(b.Ct).ConfigureAwait(false);
                outcome = more ? "getMore ok" : "cursor exhausted";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { outcome = LatencyHistogram.ErrorKey(ex); }
            b.Result($"Q11 cursor idle {idleMin} min then getMore", outcome == "getMore ok" ? "ok" : "error", new Dictionary<string, object?> { ["outcome"] = outcome });
        }

        async Task MaxTimeAsync(int sec)
        {
            var sw = Stopwatch.StartNew();
            string outcome;
            try
            {
                await db.GetCollection<BsonDocument>(Names.Input("aged")).Find(new BsonDocument("CreatedAt", QueryShapes.NoMatch), new FindOptions { MaxTime = TimeSpan.FromSeconds(sec) })
                    .Project(new BsonDocument("_id", 1)).Limit(1).FirstOrDefaultAsync(b.Ct).ConfigureAwait(false);
                outcome = "completed";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { outcome = LatencyHistogram.ErrorKey(ex); }
            b.Result($"Q11 collection scan with maxTimeMS {sec} s", "n/a", new Dictionary<string, object?> { ["outcome"] = outcome, ["stoppedAfterSec"] = Math.Round(sw.Elapsed.TotalSeconds, 1) });
        }

        try
        {
            await Task.WhenAll(TxAsync(35), TxAsync(65), CursorAsync(11), MaxTimeAsync(200)).ConfigureAwait(false);
        }
        finally { await db.DropCollectionAsync(txColl).ConfigureAwait(false); }
        b.Run.Footer(Verdict.NotReproduced, "Q11 done");
        return 0;
    }

    // ------------------------------------------------------------------ Q15: compatibility list
    public static async Task<int> Q15Async(Args a)
    {
        await using var b = await Bench.StartAsync("Q15", a, []).ConfigureAwait(false);
        using var c = b.Client(4);
        var db = c.GetDatabase(Names.Database);
        const string cc = "bench_compat";
        await db.DropCollectionAsync(cc, b.Ct).ConfigureAwait(false);
        var coll = db.GetCollection<BsonDocument>(cc);
        await coll.InsertManyAsync(Enumerable.Range(0, 100).Select(i => new BsonDocument { { "_id", i }, { "g", i % 5 }, { "v", i }, { "name", $"n{i}" } }), cancellationToken: b.Ct).ConfigureAwait(false);
        await db.GetCollection<BsonDocument>("bench_compat_b").InsertManyAsync(Enumerable.Range(0, 5).Select(i => new BsonDocument { { "_id", i }, { "label", $"g{i}" } }), cancellationToken: b.Ct).ConfigureAwait(false);

        var tests = new (string Name, Func<Task> Run)[]
        {
            ("aggregation $set / $unset", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$set", new BsonDocument("x", 1)), new("$unset", "name") }).ToListAsync(b.Ct)),
            ("update with an aggregation pipeline", () => db.RunCommandAsync<BsonDocument>(new BsonDocument { { "update", cc }, { "updates", new BsonArray { new BsonDocument { { "q", new BsonDocument("_id", 1) }, { "u", new BsonArray { new BsonDocument("$set", new BsonDocument("w", new BsonDocument("$add", new BsonArray { "$v", 1 }))) } } } } } }, cancellationToken: b.Ct)),
            ("$lookup with a sub-pipeline", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$lookup", new BsonDocument { { "from", "bench_compat_b" }, { "let", new BsonDocument("gg", "$g") }, { "pipeline", new BsonArray { new BsonDocument("$match", new BsonDocument("$expr", new BsonDocument("$eq", new BsonArray { "$_id", "$$gg" }))) } }, { "as", "j" } }) }).ToListAsync(b.Ct)),
            ("$lookup localField/foreignField", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$lookup", new BsonDocument { { "from", "bench_compat_b" }, { "localField", "g" }, { "foreignField", "_id" }, { "as", "j" } }) }).ToListAsync(b.Ct)),
            ("$merge", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$match", new BsonDocument()), new("$merge", new BsonDocument("into", "bench_compat_merge")) }).ToListAsync(b.Ct)),
            ("$out", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$match", new BsonDocument()), new("$out", "bench_compat_out") }).ToListAsync(b.Ct)),
            ("$facet", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$facet", new BsonDocument { { "a", new BsonArray { new BsonDocument("$count", "n") } }, { "b", new BsonArray { new BsonDocument("$group", new BsonDocument { { "_id", "$g" }, { "s", new BsonDocument("$sum", "$v") } }) } } }) }).ToListAsync(b.Ct)),
            ("$setWindowFields", () => coll.Aggregate<BsonDocument>(new BsonDocument[] { new("$setWindowFields", new BsonDocument { { "partitionBy", "$g" }, { "sortBy", new BsonDocument("v", 1) }, { "output", new BsonDocument("r", new BsonDocument("$rank", new BsonDocument())) } }) }).ToListAsync(b.Ct)),
            ("change streams (watch)", async () => { using var cur = await coll.WatchAsync(cancellationToken: b.Ct).ConfigureAwait(false); }),
            ("collMod (validator)", () => db.RunCommandAsync<BsonDocument>(new BsonDocument { { "collMod", cc }, { "validator", new BsonDocument("v", new BsonDocument("$type", "int")) } }, cancellationToken: b.Ct)),
            ("profiler (profile command)", () => db.RunCommandAsync<BsonDocument>(new BsonDocument { { "profile", -1 } }, cancellationToken: b.Ct)),
            ("system.profile read", () => db.GetCollection<BsonDocument>("system.profile").Find(new BsonDocument()).Limit(1).ToListAsync(b.Ct)),
            ("currentOp", () => c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("currentOp", 1), cancellationToken: b.Ct)),
            ("killOp (non-existent op)", () => c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument { { "killOp", 1 }, { "op", 999999999 } }, cancellationToken: b.Ct)),
            ("serverStatus", () => c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("serverStatus", 1), cancellationToken: b.Ct)),
            ("dbStats / collStats", () => db.RunCommandAsync<BsonDocument>(new BsonDocument("collStats", cc), cancellationToken: b.Ct)),
            ("text index + $text", async () => { await coll.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("name", "text")), cancellationToken: b.Ct).ConfigureAwait(false); await coll.Find(new BsonDocument("$text", new BsonDocument("$search", "n1"))).ToListAsync(b.Ct).ConfigureAwait(false); }),
            ("TTL index", () => coll.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("ts", 1), new CreateIndexOptions { ExpireAfter = TimeSpan.FromDays(1) }), cancellationToken: b.Ct)),
            ("multi-document transaction", async () => { using var s = await c.StartSessionAsync(cancellationToken: b.Ct).ConfigureAwait(false); s.StartTransaction(); await coll.InsertOneAsync(s, new BsonDocument("_id", 1000), cancellationToken: b.Ct).ConfigureAwait(false); await s.CommitTransactionAsync(b.Ct).ConfigureAwait(false); }),
        };
        try
        {
            foreach (var (name, run) in tests)
            {
                if (b.Ct.IsCancellationRequested) break;
                string verdict;
                var m = new Dictionary<string, object?>();
                try { await run().ConfigureAwait(false); verdict = "supported"; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    verdict = "unsupported";
                    m["error"] = LatencyHistogram.ErrorKey(ex);
                    m["errorMessage"] = Scrub.Text(ex.Message.Length > 160 ? ex.Message[..160] : ex.Message);
                }
                b.Result($"Q15 {name}", verdict, m);
            }
        }
        finally
        {
            foreach (var n in new[] { cc, "bench_compat_b", "bench_compat_merge", "bench_compat_out" }) { try { await db.DropCollectionAsync(n).ConfigureAwait(false); } catch { } }
        }
        b.Run.Footer(Verdict.NotReproduced, "Q15 done");
        return 0;
    }

    // ------------------------------------------------------------------ M2: change streams lag
    public static async Task<int> M2Async(Args a)
    {
        var count = a.Int("count", 200);
        await using var b = await Bench.StartAsync("M2", a, [new("count", count.ToString())]).ConfigureAwait(false);
        using var c = b.Client(8);
        var output = Bench.Coll(c, Names.Output("aged"));
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        var lag = new LatencyHistogram();
        var sent = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        string verdict = "supported";
        var m = new Dictionary<string, object?>();
        try
        {
            var opts = new ChangeStreamOptions { FullDocument = ChangeStreamFullDocumentOption.Default };
            using var cur = await output.WatchAsync(opts, b.Ct).ConfigureAwait(false);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested && await cur.MoveNextAsync(stop.Token).ConfigureAwait(false))
                    foreach (var ev in cur.Current)
                    {
                        var marker = ev.UpdateDescription?.UpdatedFields?.GetValue("BenchMarker", BsonNull.Value);
                        if (marker is { IsString: true } && sent.TryRemove(marker.AsString, out var t0)) lag.Record(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
            });
            for (var i = 0; i < count && !b.Ct.IsCancellationRequested; i++)
            {
                var mk = Guid.NewGuid().ToString("N");
                sent[mk] = Stopwatch.GetTimestamp();
                await output.UpdateOneAsync(new BsonDocument("ReqId", ReqIds.Random(seeded)), new BsonDocument("$set", new BsonDocument("BenchMarker", mk)), cancellationToken: b.Ct).ConfigureAwait(false);
                await Task.Delay(50, b.Ct).ConfigureAwait(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(10), b.Ct).ConfigureAwait(false);
            stop.Cancel();
            try { await reader.ConfigureAwait(false); } catch { }
            m["received"] = lag.Count;
            m["missing"] = sent.Count;
            m["lagP50Ms"] = Bench.R(lag.Percentile(50));
            m["lagP99Ms"] = Bench.R(lag.Percentile(99));
            m["lagMaxMs"] = Bench.R(lag.Percentile(100));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            verdict = "unsupported";
            m["error"] = LatencyHistogram.ErrorKey(ex);
            m["errorMessage"] = Scrub.Text(ex.Message.Length > 160 ? ex.Message[..160] : ex.Message);
        }
        b.Result("M2 change stream on calc_output (update lag, idle cluster)", verdict, m);
        b.Run.Footer(Verdict.NotReproduced, "M2 done");
        return 0;
    }
}
