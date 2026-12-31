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
    public void Capacity_stage_is_invalid_when_any_fixed_rule_fails()
    {
        VmStage Vm(int vm, double achieved = 100, long errors = 0, double p99 = 10, double cpu = 40, double ports = 50) =>
            new(vm, achieved, 1000, errors, 100, 0, p99, cpu, ports);
        Assert.True(CapJudge.Judge([Vm(0), Vm(1)], 2, 200, double.NaN).Valid);
        Assert.Contains(CapJudge.Judge([Vm(0)], 2, 100, double.NaN).Reasons, r => r.Contains("reported"));
        Assert.Contains(CapJudge.Judge([Vm(0, achieved: 80), Vm(1)], 2, 200, double.NaN).Reasons, r => r.Contains("95 %"));
        Assert.Contains(CapJudge.Judge([Vm(0, errors: 20), Vm(1)], 2, 200, double.NaN).Reasons, r => r.Contains("error rate"));
        Assert.Contains(CapJudge.Judge([Vm(0, cpu: 70), Vm(1)], 2, 200, double.NaN).Reasons, r => r.Contains("CPU"));
        Assert.Contains(CapJudge.Judge([Vm(0, ports: 91), Vm(1)], 2, 200, double.NaN).Reasons, r => r.Contains("ports"));
        Assert.Contains(CapJudge.Judge([Vm(0, p99: 31), Vm(1)], 2, 200, 10).Reasons, r => r.Contains("3x"));
        Assert.True(CapJudge.Judge([Vm(0, p99: 30), Vm(1)], 2, 200, 10).Valid);
    }

    [Fact]
    public void Capacity_documents_keep_their_exact_size_after_updates()
    {
        Assert.Equal(CapData.InBytes, CapData.Input(12_345).ToBson().Length);
        var output = CapData.Output(7);
        Assert.Equal(CapData.OutBytes, output.ToBson().Length);
        foreach (var e in CapData.Update(CapData.DoneStatus, long.MaxValue)["$set"].AsBsonDocument) output[e.Name] = e.Value;
        Assert.Equal(CapData.OutBytes, output.ToBson().Length);
        Assert.Equal(CapData.Docs, Enumerable.Range(0, 3).Sum(vm => CapData.Partition(3, vm).Length));
    }

    [Fact]
    public void Plaintext_is_refused_unless_the_host_is_loopback()
    {
        Repro.Common.Probe.TlsGuard.Check("mongodb://127.0.0.1:27017/?tls=false");
        Repro.Common.Probe.TlsGuard.Check("mongodb://mongo-01:27017/?tls=true");
        Assert.Throws<ArgumentException>(() => Repro.Common.Probe.TlsGuard.Check("mongodb://mongo-01:27017/?tls=false"));
        Assert.Throws<ArgumentException>(() => Repro.Common.Probe.TlsGuard.Check("mongodb://localhost:27017/?ssl=false"));
        Assert.Throws<ArgumentException>(() => Repro.Common.Probe.TlsGuard.Check("mongodb://127.0.0.1:27017,10.0.0.5:27017/?replicaSet=rs0"));
        Assert.Throws<ArgumentException>(() => new Repro.Common.Probe.RawProbe("mongodb://10.0.0.5:27017/?tls=false"));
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
    private static VmStage Vm(int vm, double achieved, double cpuAvg = 30, double cpuP95 = 50, double ports = 5, long errors = 0, double p99 = 800)
        => new(vm, achieved, 100_000, errors, 0, 0, p99, cpuAvg, ports, cpuP95);

    [Fact]
    public void CapJudge_separates_load_generator_limits_from_stage_failures()
    {
        var ok = CapJudge.Judge([Vm(0, 270), Vm(1, 270)], 2, 540, double.NaN, 1500);
        Assert.True(ok.Valid && ok.LoadGenValid && ok.Success);

        // 1-second p95 of 90 % on one VM invalidates the load generator even with a low stage average; success is still judged.
        var burst = CapJudge.Judge([Vm(0, 270, cpuAvg: 40, cpuP95: 90), Vm(1, 270)], 2, 540, double.NaN, 1500);
        Assert.False(burst.LoadGenValid);
        Assert.True(burst.Success);
        Assert.False(burst.Valid);

        // Errors at exactly 0.1 % and p99 above the fixed limit are stage failures, not load-generator limits.
        var fail = CapJudge.Judge([Vm(0, 270, errors: 200, p99: 1501), Vm(1, 270)], 2, 540, double.NaN, 1500);
        Assert.True(fail.LoadGenValid);
        Assert.False(fail.Success);
        Assert.Equal(2, fail.FailReasons!.Count);
    }

    [Fact]
    public void CapJudge_ceiling_needs_a_valid_load_generator_at_the_failing_stage()
    {
        var pass = CapJudge.Judge([Vm(0, 540)], 1, 540, double.NaN, 1500);
        var dbFail = CapJudge.Judge([Vm(0, 500)], 1, 540, double.NaN, 1500);
        var genFail = CapJudge.Judge([Vm(0, 540, cpuAvg: 75)], 1, 540, double.NaN, 1500);

        Assert.Equal(("db", 405, 540), Pick(CapJudge.Ceiling([(270, pass), (405, pass), (540, dbFail)])));
        Assert.Equal(("unconfirmed:load-generator", 405, 540), Pick(CapJudge.Ceiling([(270, pass), (405, pass), (540, genFail)])));
        Assert.Equal(("unconfirmed:all-passed", 540, 0), Pick(CapJudge.Ceiling([(405, pass), (540, pass)])));

        static (string, int, int) Pick((string Kind, int Ceiling, int FirstInvalid, string Reason) c) => (c.Kind, c.Ceiling, c.FirstInvalid);
    }

    [Fact]
    public void CapJudge_percentile_is_nearest_rank()
    {
        var v = Enumerable.Range(1, 20).Select(i => (double)i).Append(double.NaN);
        Assert.Equal(19, CapJudge.Percentile(v, 95));
        Assert.Equal(20, CapJudge.Percentile(v, 100));
        Assert.True(double.IsNaN(CapJudge.Percentile([], 95)));
    }
}
