using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Logging;

namespace Repro.Common.Data;

public static class CollStats
{
    public sealed record Result(long Count, CollSize Size);

    public static async Task<Result> GetAsync(IMongoClient c, string collection, CancellationToken ct = default)
    {
        var r = await c.GetDatabase(Names.Database).RunCommandAsync<BsonDocument>(new BsonDocument("collStats", collection), cancellationToken: ct).ConfigureAwait(false);
        double D(string k) => r.TryGetValue(k, out var v) && v.IsNumeric ? v.ToDouble() : 0;
        return new Result((long)D("count"), new CollSize(D("size"), D("storageSize"), D("totalIndexSize")));
    }

    /// <summary>explain of FindOne by ReqId (executionStats), returned as relaxed JSON for the machine log.</summary>
    public static async Task<string> ExplainFindOneAsync(IMongoClient c, string collection, string reqId, CancellationToken ct = default)
    {
        var cmd = new BsonDocument
        {
            { "explain", new BsonDocument { { "find", collection }, { "filter", new BsonDocument("ReqId", reqId) }, { "limit", 1 } } },
            { "verbosity", "executionStats" },
        };
        var r = await c.GetDatabase(Names.Database).RunCommandAsync<BsonDocument>(cmd, cancellationToken: ct).ConfigureAwait(false);
        var json = r.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
        return Scrub.Text(json.Length > 8000 ? json[..8000] : json)!;
    }
}
