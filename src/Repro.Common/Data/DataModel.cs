using System.Security.Cryptography;
using System.Text;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Repro.Common.Data;

/// <summary>Database/collection names and A/B variants (README section 5).</summary>
public static class Names
{
    public const string Database = "octagon_test";
    public const string Meta = "repro_meta";
    public static readonly string[] Variants = ["aged", "fresh"];

    public static string Input(string variant) => $"calc_input_{Check(variant)}";
    public static string Output(string variant) => $"calc_output_{Check(variant)}";

    public static string Check(string variant) =>
        Variants.Contains(variant) ? variant : throw new ArgumentException($"Unknown collection variant '{variant}' (aged|fresh).");
}

/// <summary>
/// Deterministic ReqIds: ReqId(n) is a GUID derived from n, so any process can pick an existing
/// ReqId knowing only the seeded count (stored in repro_meta).
/// </summary>
public static class ReqIds
{
    public static string For(long n)
    {
        Span<byte> hash = stackalloc byte[16];
        MD5.HashData(Encoding.ASCII.GetBytes($"repro-req-{n}"), hash);
        return new Guid(hash).ToString();
    }

    public static string Random(long seededCount) =>
        seededCount <= 0 ? Guid.NewGuid().ToString() : For(System.Random.Shared.NextInt64(seededCount));
}

/// <summary>calc_input payload generator: 44-50 KB (default) or a 5.9-58 KB distribution.</summary>
public sealed class PayloadGenerator
{
    public enum Mode { Fixed, Distribution }

    private readonly Mode _mode;
    private readonly string _pool;

    public PayloadGenerator(Mode mode)
    {
        _mode = mode;
        // Pre-generated random text, sliced per document (keeps generation CPU off the hot path).
        var bytes = new byte[96 * 1024];
        System.Random.Shared.NextBytes(bytes);
        _pool = Convert.ToBase64String(bytes);
    }

    public int NextSize()
    {
        var r = System.Random.Shared;
        if (_mode == Mode.Fixed) return r.Next(44 * 1024, 50 * 1024 + 1);
        // Mostly 44-50 KB like production, with a tail down to 5.9 KB and up to 58 KB.
        var u = r.NextDouble();
        return u switch
        {
            < 0.10 => r.Next(5_900, 44 * 1024),
            < 0.95 => r.Next(44 * 1024, 50 * 1024 + 1),
            _ => r.Next(50 * 1024, 58 * 1024 + 1),
        };
    }

    public string NextPayload()
    {
        var size = NextSize();
        var start = System.Random.Shared.Next(0, _pool.Length - size);
        return _pool.Substring(start, size);
    }

    public BsonDocument InputDoc(string reqId) => new()
    {
        { "ReqId", reqId },
        { "CreatedAt", DateTime.UtcNow },
        { "Payload", NextPayload() },
    };

    public static BsonDocument OutputDoc(string reqId, string status) => new()
    {
        { "ReqId", reqId },
        { "Status", status },
        // ~300 B result
        { "Result", new string('r', 220) },
        { "UpdatedAt", DateTime.UtcNow },
    };
}

/// <summary>repro_meta: seeded counts and cumulative churn ops per variant.</summary>
public static class Meta
{
    public static IMongoCollection<BsonDocument> Coll(IMongoClient c) => c.GetDatabase(Names.Database).GetCollection<BsonDocument>(Names.Meta);

    public static async Task<long> GetAsync(IMongoClient c, string key, CancellationToken ct = default)
    {
        var d = await Coll(c).Find(new BsonDocument("_id", key)).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return d is null ? 0 : d.GetValue("value", 0).ToInt64();
    }

    public static Task SetAsync(IMongoClient c, string key, long value, CancellationToken ct = default) =>
        Coll(c).ReplaceOneAsync(new BsonDocument("_id", key), new BsonDocument { { "_id", key }, { "value", value }, { "at", DateTime.UtcNow } },
            new ReplaceOptions { IsUpsert = true }, ct);

    public static Task IncAsync(IMongoClient c, string key, long delta, CancellationToken ct = default) =>
        Coll(c).UpdateOneAsync(new BsonDocument("_id", key), new BsonDocument { { "$inc", new BsonDocument("value", delta) }, { "$set", new BsonDocument("at", DateTime.UtcNow) } },
            new UpdateOptions { IsUpsert = true }, ct);

    public static string SeedKey(string variant) => $"seed-{variant}";
    public static string OpsKey(string variant) => $"ops-{variant}";
}
