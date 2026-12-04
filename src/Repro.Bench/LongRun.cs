using System.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Cli;
using Repro.Common.Data;
using Repro.Common.Logging;

namespace Repro.Bench;

/// <summary>L1-L3: long-run storage behaviour (update churn / bloat, a held cursor, compression).</summary>
public static class LongRun
{
    public const string CompressColl = "bench_compress";

    public static async Task<Dictionary<string, object?>> StorageAsync(IMongoDatabase db, string coll, CancellationToken ct)
    {
        var m = new Dictionary<string, object?>();
        try
        {
            var s = await db.RunCommandAsync<BsonDocument>(new BsonDocument("collStats", coll), cancellationToken: ct).ConfigureAwait(false);
            foreach (var k in new[] { "count", "size", "storageSize", "totalIndexSize", "avgObjSize" })
                if (s.TryGetValue(k, out var v) && v.IsNumeric) m[k] = v.ToDouble();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { m["collStatsError"] = LatencyHistogram.ErrorKey(ex); }
        return m;
    }

    // ------------------------------------------------------------------ L1 / L2
    public static async Task<int> ChurnAsync(Args a, string id)
    {
        var rate = a.Dbl("rate", 0);
        if (rate <= 0) throw new ArgumentException("--rate <updates/s on this VM> is required (70 % of the H6 update ceiling).");
        var minutes = a.Int("duration-min", 60);
        var holdMin = a.Int("hold-cursor-min", id == "L2" ? 30 : 0);
        var statsEvery = a.Int("stats-every-min", 5);
        await using var b = await Bench.StartAsync(id, a, [new("rate", rate.ToString()), new("durationMin", minutes.ToString()), new("holdCursorMin", holdMin.ToString())], TimeSpan.FromMinutes(minutes + 2)).ConfigureAwait(false);
        const int maxInFlight = 2048;
        using var c = b.Client(maxInFlight, maxInFlight: maxInFlight);
        var db = c.GetDatabase(Names.Database);
        var output = db.GetCollection<BsonDocument>(Names.Output("aged"));
        await b.WarmAsync(c).ConfigureAwait(false);
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        var update = new BsonDocument("$set", new BsonDocument { { "Status", "churn" }, { "Result", new string('c', 220) }, { "UpdatedAt", DateTime.UtcNow } });
        async Task<double> UpdateOne(CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            await output.UpdateOneAsync(new BsonDocument("ReqId", ReqIds.Random(seeded)), update, cancellationToken: ct).ConfigureAwait(false);
            return sw.Elapsed.TotalMilliseconds;
        }
        // Discarded warm-up at the target rate: the pool fills before minute 1 is measured.
        var warm = await Ramp.OpenLoopAsync(b, rate, TimeSpan.FromSeconds(60), maxInFlight, UpdateOne).ConfigureAwait(false);
        b.Log.Info($"{id}: warm-up 60 s at {rate:0}/s (not recorded): {warm.OpsPerSec:0}/s, errors {warm.Errors}.");

        IAsyncCursor<BsonDocument>? cursor = null;
        Task? keeper = null;
        using var stopKeeper = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
        if (holdMin > 0)
        {
            cursor = await output.FindAsync(new BsonDocument(), new FindOptions<BsonDocument> { BatchSize = 1 }, b.Ct).ConfigureAwait(false);
            await cursor.MoveNextAsync(b.Ct).ConfigureAwait(false);
            b.Log.Info($"{id}: opened a cursor on {Names.Output("aged")} and keep it open {holdMin} min (getMore every 5 min).");
            keeper = Task.Run(async () =>
            {
                var until = DateTime.UtcNow.AddMinutes(holdMin);
                try
                {
                    while (DateTime.UtcNow < until)
                    {
                        await Task.Delay(TimeSpan.FromMinutes(Math.Min(5, Math.Max(0.1, (until - DateTime.UtcNow).TotalMinutes))), stopKeeper.Token).ConfigureAwait(false);
                        await cursor.MoveNextAsync(stopKeeper.Token).ConfigureAwait(false);
                    }
                    b.Log.Info($"{id}: closed the held cursor.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { b.Log.Warn($"{id}: held cursor failed: {LatencyHistogram.ErrorKey(ex)}."); }
                finally { cursor.Dispose(); }
            });
        }

        var started = DateTime.UtcNow;
        for (var minute = 1; minute <= minutes && !b.Ct.IsCancellationRequested; minute++)
        {
            var s = await Ramp.OpenLoopAsync(b, rate, TimeSpan.FromMinutes(1), maxInFlight, UpdateOne).ConfigureAwait(false);
            var more = new Dictionary<string, object?> { ["cursorHeld"] = holdMin > 0 && (DateTime.UtcNow - started).TotalMinutes < holdMin, ["minute"] = minute };
            if (minute == 1 || minute % statsEvery == 0 || minute == minutes)
                foreach (var kv in await StorageAsync(db, Names.Output("aged"), b.Ct).ConfigureAwait(false)) more[kv.Key] = kv.Value;
            b.Step(s, id == "L2" ? "churn-cursor" : "churn", minute, maxInFlight, targetRate: rate, more: more);
        }
        stopKeeper.Cancel();
        if (keeper is not null) { try { await keeper.ConfigureAwait(false); } catch { } }
        b.Run.Footer(Verdict.NotReproduced, $"{id} done");
        return 0;
    }

    // ------------------------------------------------------------------ L3
    private static readonly string[] Words = "the a design team page shared layer project export review update customer order invoice product shipping account settings profile image upload template draft final approved pending".Split(' ');

    /// <summary>Realistic JSON-like document (~2 KB): repeated field names, text, numbers, nested objects and arrays.</summary>
    public static BsonDocument CompressDoc(long i)
    {
        var r = new Random((int)(i % int.MaxValue));
        string Text(int words) => string.Join(' ', Enumerable.Range(0, words).Select(_ => Words[r.Next(Words.Length)]));
        return new BsonDocument
        {
            { "orderId", $"ORD-{i:D10}" },
            { "customer", new BsonDocument { { "id", $"C{r.Next(100_000):D6}" }, { "name", $"Customer {r.Next(100_000)}" }, { "tier", new[] { "free", "pro", "team", "enterprise" }[r.Next(4)] }, { "country", new[] { "KR", "US", "JP", "DE", "FR" }[r.Next(5)] } } },
            { "status", new[] { "created", "paid", "shipped", "delivered", "cancelled" }[r.Next(5)] },
            { "createdAt", DateTime.UnixEpoch.AddSeconds(1_700_000_000 + i) },
            { "items", new BsonArray(Enumerable.Range(0, 1 + r.Next(6)).Select(k => new BsonDocument { { "sku", $"SKU-{r.Next(5000):D5}" }, { "qty", 1 + r.Next(5) }, { "price", Math.Round(r.NextDouble() * 200, 2) }, { "title", Text(4) } })) },
            { "tags", new BsonArray(Enumerable.Range(0, 3).Select(_ => Words[r.Next(Words.Length)])) },
            { "notes", Text(150) },
            { "history", new BsonArray(Enumerable.Range(0, 4).Select(k => new BsonDocument { { "at", DateTime.UnixEpoch.AddSeconds(1_700_000_000 + i + k * 3600) }, { "event", Text(3) } })) },
        };
    }

    public static async Task<int> L3Async(Args a)
    {
        var gb = a.Dbl("gb", 10);
        var keep = a.Bool("keep", false);
        await using var b = await Bench.StartAsync("L3", a, [new("gb", gb.ToString())]).ConfigureAwait(false);
        using var c = b.Client(64);
        var db = c.GetDatabase(Names.Database);
        await db.DropCollectionAsync(CompressColl, b.Ct).ConfigureAwait(false);
        var coll = db.GetCollection<BsonDocument>(CompressColl);
        var docBytes = CompressDoc(1).ToBson().Length;
        var count = (long)(gb * 1024 * 1024 * 1024 / docBytes);
        b.Log.Info($"L3: loading {count} documents of ~{docBytes} B (BSON) = ~{gb} GB uncompressed.");
        try
        {
            await Queries.LoadAsync(b, coll, 0, count, CompressDoc).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMinutes(2), b.Ct).ConfigureAwait(false);
            var m = await StorageAsync(db, CompressColl, b.Ct).ConfigureAwait(false);
            m["bsonBytesPerDoc"] = docBytes;
            if (m.TryGetValue("size", out var size) && m.TryGetValue("storageSize", out var st) && size is double s && st is double t && t > 0)
            {
                m["sizeToStorageRatio"] = Math.Round(s / t, 2);
                m["savedPct"] = Math.Round((1 - t / s) * 100, 1);
            }
            b.Result("L3 compression of realistic JSON-like documents", "n/a", m);
        }
        finally { if (!keep) await db.DropCollectionAsync(CompressColl).ConfigureAwait(false); }
        b.Run.Footer(Verdict.NotReproduced, "L3 done");
        return 0;
    }
}
