using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Data;

namespace Repro.Bench;

/// <summary>The T5 query shapes on calc_input (same definitions as Repro.Load T5), plus explain parsing shared by the Q suite.</summary>
public static class QueryShapes
{
    public sealed record Shape(string Name, string Describe, BsonDocument Filter, BsonDocument? Sort, int Skip, bool Unbounded, BsonDocument? Hint = null);

    public static readonly BsonDateTime NoMatch = new(DateTime.UnixEpoch);

    /// <summary>ReqIds are lower-case GUID strings, so a hex-prefix range walks ~count/16^len index keys.</summary>
    public static BsonDocument Walk(string id, int len)
    {
        var p = id[..len];
        var hi = Convert.ToInt32(p, 16) + 1;
        var upper = hi >= (1 << (4 * len)) ? "g" : hi.ToString("x" + len);
        return new BsonDocument { { "ReqId", new BsonDocument { { "$gte", p }, { "$lt", upper } } }, { "CreatedAt", NoMatch } };
    }

    public static List<Shape> For(long seeded)
    {
        var id = ReqIds.Random(seeded);
        return
        [
            new("exact", "ReqId == value (fix shape)", new BsonDocument("ReqId", id), null, 0, false),
            new("typeInt", "ReqId == Int32 (type mismatch)", new BsonDocument("ReqId", 12345), null, 0, false),
            new("walk4", "ReqId 4-hex prefix range + unindexed CreatedAt (~1/65536 of keys)", Walk(id, 4), null, 0, false),
            new("walk3", "ReqId 3-hex prefix range + unindexed CreatedAt (~1/4096 of keys)", Walk(id, 3), null, 0, false),
            new("walk2", "ReqId 2-hex prefix range + unindexed CreatedAt (~1/256 of keys)", Walk(id, 2), null, 0, false),
            new("skip10k", "{} sort _id skip 10000", new BsonDocument(), new BsonDocument("_id", 1), 10_000, false),
            new("sortIdWalk", "unindexed CreatedAt + sort _id (walks the whole _id index)", new BsonDocument("CreatedAt", NoMatch), new BsonDocument("_id", 1), 0, true),
            new("fullScan", "unindexed CreatedAt (collection scan)", new BsonDocument("CreatedAt", NoMatch), null, 0, true),
        ];
    }

    public static Task<BsonDocument?> RunAsync(IMongoCollection<BsonDocument> coll, Shape s, TimeSpan? maxTime, CancellationToken ct)
    {
        var f = coll.Find(s.Filter, new FindOptions { MaxTime = maxTime, Hint = s.Hint }).Project<BsonDocument>(new BsonDocument("_id", 1));
        if (s.Sort is not null) f = f.Sort(s.Sort);
        if (s.Skip > 0) f = f.Skip(s.Skip);
        return f.Limit(1).FirstOrDefaultAsync(ct)!;
    }

    public static BsonDocument FindCommand(string coll, Shape s, int limit = 1)
    {
        var find = new BsonDocument { { "find", coll }, { "filter", s.Filter }, { "limit", limit }, { "projection", new BsonDocument("_id", 1) } };
        if (s.Sort is not null) find.Add("sort", s.Sort);
        if (s.Skip > 0) find.Add("skip", s.Skip);
        if (s.Hint is not null) find.Add("hint", s.Hint);
        return find;
    }

    public static bool IsServerCap(Exception? ex) =>
        ex is MongoExecutionTimeoutException
        || (ex is MongoCommandException m && (m.Code == 50 || m.CodeName == "MaxTimeMSExpired"))
        || (ex?.Message.Contains("exceeded time limit", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Winning-plan stage chain (rejected plans skipped) and the largest value of each examined / returned / time counter.</summary>
    public static (string Plan, Dictionary<string, double> Counters) Parse(BsonDocument explain)
    {
        var stages = new List<string>();
        var counters = new Dictionary<string, double>();
        Visit(explain, stages, counters);
        var plan = stages.Count == 0 ? "n/a" : string.Join(" > ", stages.Distinct());
        return (plan, counters);
    }

    private static readonly Regex CounterName = new("^(totalKeysExamined|totalDocsExamined|keysExamined|docsExamined|nReturned|executionTimeMillis|executionTimeMillisEstimate)$");

    private static void Visit(BsonValue v, List<string> stages, Dictionary<string, double> counters)
    {
        if (v is BsonDocument d)
        {
            foreach (var e in d)
            {
                if (e.Name is "rejectedPlans" or "allPlansExecution") continue;
                if (e.Name == "stage" && e.Value.IsString) stages.Add(e.Value.AsString);
                else if (CounterName.IsMatch(e.Name) && e.Value.IsNumeric)
                    counters[e.Name] = Math.Max(counters.GetValueOrDefault(e.Name), e.Value.ToDouble());
                else Visit(e.Value, stages, counters);
            }
        }
        else if (v is BsonArray a) foreach (var x in a) Visit(x, stages, counters);
    }
}
