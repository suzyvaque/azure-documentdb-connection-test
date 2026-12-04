using System.Diagnostics;
using MongoDB.Bson;
using Repro.Bench;
using Repro.Common.Config;

namespace Repro.Tests;

public class BenchChecks
{
    [Fact]
    public void Histogram_percentiles_are_within_one_percent()
    {
        var h = new LatencyHistogram();
        for (var i = 1; i <= 10_000; i++) h.Record(i / 10.0); // 0.1 .. 1000 ms
        Assert.InRange(h.Percentile(50), 500 * 0.99, 500 * 1.01);
        Assert.InRange(h.Percentile(99), 990 * 0.99, 990 * 1.01);
        Assert.InRange(h.Percentile(99.9), 999 * 0.99, 1000);
        var s = h.Summarize(DateTime.UtcNow.AddSeconds(-10), DateTime.UtcNow, 0);
        Assert.Equal(10_000, s.Ops);
        Assert.Equal(1000, s.Max, 3);
    }

    [Fact]
    public void Histogram_counts_errors_by_key()
    {
        var h = new LatencyHistogram();
        h.Error(new TimeoutException("Timed out waiting for a connection after 120000ms."));
        h.Error(new ProbeFailedException("TLS", new IOException("x")));
        var s = h.Summarize(DateTime.UtcNow, DateTime.UtcNow, 0);
        Assert.Equal(2, s.Errors);
        Assert.Equal(1, s.ErrorsByType["TimeoutException:checkout"]);
        Assert.Equal(1, s.ErrorsByType["TLS:IOException"]);
    }

    private static StepSummary Step(double opsPerSec, double p99, long errors = 0) =>
        new(DateTime.UtcNow, DateTime.UtcNow.AddSeconds(100), 100, (long)(opsPerSec * 100), errors, new Dictionary<string, long>(), 1, 1, 1, p99, p99, p99, 10);

    [Fact]
    public void Ramp_stops_on_flat_throughput_latency_or_errors()
    {
        Assert.Null(Ramp.StopReason(0, Step(1000, 5), 0, 0));
        Assert.Null(Ramp.StopReason(1, Step(1100, 6), 1000, 5));
        Assert.Contains("gain", Ramp.StopReason(1, Step(1040, 6), 1000, 5));
        Assert.Contains("10x", Ramp.StopReason(1, Step(2000, 60), 1000, 5));
        Assert.Contains("error rate", Ramp.StopReason(1, Step(2000, 6, errors: 20_000), 1000, 5));
    }

    [Fact]
    public void Gap_tracker_reports_gaps_beyond_the_interval()
    {
        var g = new Continuity.GapTracker(TimeSpan.FromMilliseconds(100));
        var t0 = Stopwatch.GetTimestamp();
        g.Success(t0);
        g.Success(t0 + Stopwatch.Frequency * 3);       // 3 s later -> ~2.9 s gap
        g.Success(t0 + Stopwatch.Frequency * 3 + Stopwatch.Frequency / 10);
        Assert.InRange(g.WorstMs, 2890, 2910);
        Assert.Equal(1, g.Over1s);
        Assert.Equal(0, g.Over5s);
    }

    [Fact]
    public void Explain_parse_skips_rejected_plans_and_keeps_max_counters()
    {
        var explain = BsonDocument.Parse("""
            { "queryPlanner": { "winningPlan": { "stage": "LIMIT", "inputStage": { "stage": "FETCH", "inputStage": { "stage": "IXSCAN" } } },
                                "rejectedPlans": [ { "stage": "COLLSCAN" } ] },
              "executionStats": { "nReturned": 20, "totalDocsExamined": 20, "totalKeysExamined": 21, "executionTimeMillis": 3,
                                  "executionStages": { "stage": "LIMIT", "nReturned": 20 } } }
            """);
        var (plan, counters) = QueryShapes.Parse(explain);
        Assert.Equal("LIMIT > FETCH > IXSCAN", plan);
        Assert.Equal(21, counters["totalKeysExamined"]);
        Assert.Equal("IXSCAN", Queries.Classify(plan));
        Assert.Equal("IXSCAN+SORT", Queries.Classify("SORT > FETCH > IXSCAN"));
        Assert.Equal("COLLSCAN", Queries.Classify("SHARD_MERGE > COLLSCAN"));
        Assert.Equal("IXSCAN+no FETCH", Queries.Classify("PROJECTION_COVERED > IXSCAN"));
    }

    [Fact]
    public void Targets_map_to_their_key_vault_secrets()
    {
        Assert.Equal("docdb-conn", ConnectionSource.SecretFor("lab"));
        Assert.Equal("bench-docdb-conn", ConnectionSource.SecretFor("docdb"));
        Assert.Equal("bench-mongo-conn", ConnectionSource.SecretFor("MONGO"));
        Assert.Throws<ArgumentException>(() => ConnectionSource.SecretFor("atlas"));
    }
}

public class BenchClientLimitChecks
{
    [Theory]
    [InlineData("skipped:maxInFlight", true)]
    [InlineData("MongoWaitQueueFullException", true)]
    [InlineData("TCP:SocketException:AddressAlreadyInUse", true)]
    [InlineData("TimeoutException:checkout", true)]
    [InlineData("MongoExecutionTimeoutException", false)]
    [InlineData("TLS:IOException", false)]
    public void Client_side_error_keys(string key, bool client) => Assert.Equal(client, Repro.Bench.Connections.ClientSide(key));

    [Fact]
    public void Selection_wait_queue_is_never_below_in_flight()
    {
        Assert.Equal(10_000, Repro.Bench.Bench.WaitQueueFor(64, 0));
        Assert.True(Repro.Bench.Bench.WaitQueueFor(2048, 16_000) >= 16_000);
    }
}
