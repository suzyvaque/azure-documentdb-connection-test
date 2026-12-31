using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Data;
using Repro.Common.Logging;

namespace Repro.Bench;

/// <summary>
/// One benchmark run against one system (docdb | mongo) at one tier / HA mode. Emits the result events of the
/// report contract: bench.step (one measured ramp step), bench.result (a check), bench.probe (continuity probe).
/// </summary>
public sealed class Bench : IAsyncDisposable
{
    public ReproRun Run { get; }
    public ReproLog Log => Run.Log;
    public CancellationToken Ct => Run.Ct;
    public string System { get; }
    public string Tier { get; }
    public string Ha { get; }
    public string Id { get; }
    public int RunNo { get; }
    public string Conn { get; }
    public string Test => Run.Ctx.Test;

    private Bench(ReproRun run, string system, string tier, string ha, string id, int runNo, string conn)
    {
        Run = run; System = system; Tier = tier; Ha = ha; Id = id; RunNo = runNo; Conn = conn;
        Repro.Common.Probe.TlsGuard.Check(conn);
        _driver = new Repro.Common.Driver.DriverEventLogger(run.Log);
    }

    /// <summary>Reads the common options (--target --tier --ha --run-no --deadline-kst), checks unused options and writes the header.</summary>
    public static async Task<Bench> StartAsync(string id, Args a, IEnumerable<KeyValuePair<string, string>> parameters, TimeSpan? planned = null)
    {
        var system = ConnectionSource.CurrentTarget(a.StrOrNull("target"));
        if (system == "lab") throw new ArgumentException("--target docdb|mongo is required (or REPRO_TARGET).");
        var tier = a.StrOrNull("tier") ?? throw new ArgumentException("--tier is required (the DocumentDB tier or its MongoDB equivalent, e.g. M50).");
        var ha = a.Str("ha", "off");
        if (ha is not ("off" or "on")) throw new ArgumentException("--ha must be off|on.");
        var runNo = a.Int("run-no", 1);
        var deadline = a.Str("deadline-kst", "23:30");
        a.EnsureAllUsed();

        var conn = await ConnectionSource.ResolveAsync(system).ConfigureAwait(false);
        var run = new ReproRun($"BENCH-{id}", system);
        var b = new Bench(run, system, tier, ha, id, runNo, conn);
        run.ApplyDeadline(deadline, planned);
        var p = new List<KeyValuePair<string, string>>(parameters)
        {
            new("system", system), new("tier", tier), new("ha", ha), new("runNo", runNo.ToString(CultureInfo.InvariantCulture)),
        };
        p.AddRange(ClientProfile.Describe(b.Settings(1)));
        await run.HeaderAsync($"{system} {tier} HA {ha}", p.DistinctBy(kv => kv.Key), EnvInt("REPRO_LOAD_VM_COUNT")).ConfigureAwait(false);
        return b;
    }

    public static int EnvInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : 0;

    /// <summary>
    /// Identical client settings for both systems: connection-string options + the "bp" profile, with a sized pool.
    /// The server-selection wait queue holds at least <paramref name="maxInFlight"/> (driver default 500 made L1/L2
    /// fail with MongoWaitQueueFullException), and topology events (server state changes, pool clears, heartbeat
    /// failures) are logged.
    /// </summary>
    public MongoClientSettings Settings(int pool, bool? retryWrites = null, TimeSpan? socketTimeout = null, int maxInFlight = 0)
    {
        var s = ClientProfile.Parse("bp").BuildSettings(Conn);
        s.MaxConnectionPoolSize = Math.Max(1, pool);
        s.MinConnectionPoolSize = 0;
        s.WaitQueueTimeout = TimeSpan.FromMinutes(2);
        s.ApplicationName = "repro-bench";
        if (retryWrites is { } rw) s.RetryWrites = rw;
        if (socketTimeout is { } st) s.SocketTimeout = st;
        s.ClusterConfigurator = _driver.ConfigureTopology($"{System}-pool{pool}", WaitQueueFor(pool, maxInFlight));
        return s;
    }

    public static int WaitQueueFor(int pool, int maxInFlight) => Math.Max(10_000, Math.Max(2 * pool, 2 * maxInFlight));

    private readonly Repro.Common.Driver.DriverEventLogger _driver;

    public MongoClient Client(int pool, bool? retryWrites = null, TimeSpan? socketTimeout = null, int maxInFlight = 0) =>
        new(Settings(pool, retryWrites, socketTimeout, maxInFlight));

    /// <summary>ping until it succeeds (max 60 s): the driver has selected the server before a timed step starts.</summary>
    public async Task WarmAsync(IMongoClient c)
    {
        var sw = Stopwatch.StartNew();
        Exception? last = null;
        while (sw.Elapsed < TimeSpan.FromSeconds(60) && !Ct.IsCancellationRequested)
        {
            try
            {
                await c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: Ct).ConfigureAwait(false);
                Log.Info($"Driver ready: ping OK after {sw.Elapsed.TotalMilliseconds:0} ms.");
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { last = ex; await Task.Delay(1000, Ct).ConfigureAwait(false); }
        }
        throw new InvalidOperationException("Server not selectable within 60 s.", last);
    }

    public static IMongoCollection<BsonDocument> Coll(IMongoClient c, string name) => c.GetDatabase(Names.Database).GetCollection<BsonDocument>(name);

    public async Task<long> SeededAsync(IMongoClient c) => await Meta.GetAsync(c, Meta.SeedKey("aged"), Ct).ConfigureAwait(false);

    private Dictionary<string, object?> Common(string suite) => new()
    {
        ["system"] = System, ["tier"] = Tier, ["ha"] = Ha, ["suite"] = suite, ["id"] = Id, ["runNo"] = RunNo, ["test"] = Test,
        ["codeCommit"] = CapCoord.CodeCommit.Value,
    };

    public void Step(StepSummary s, string variant, int step, int inflight, double? targetRate = null, IDictionary<string, object?>? phases = null, IDictionary<string, object?>? more = null)
    {
        var x = Common(Id[..1]);
        x["variant"] = variant;
        x["step"] = step;
        x["inflight"] = inflight;
        x["targetRate"] = targetRate;
        x["durationSec"] = Math.Round(s.Seconds, 1);
        x["ops"] = s.Ops;
        x["opsPerSec"] = Math.Round(s.OpsPerSec, 1);
        x["errors"] = s.Errors;
        x["errorsByType"] = s.ErrorsByType;
        x["avgMs"] = R(s.Avg); x["p50Ms"] = R(s.P50); x["p95Ms"] = R(s.P95); x["p99Ms"] = R(s.P99); x["p999Ms"] = R(s.P999); x["maxMs"] = R(s.Max);
        x["clientCpuPct"] = Math.Round(s.ClientCpuPct, 1);
        x["serverCpuPct"] = null;
        x["phases"] = phases;
        x["startUtc"] = s.StartUtc.ToString("o"); x["endUtc"] = s.EndUtc.ToString("o");
        if (more is not null) foreach (var kv in more) x[kv.Key] = kv.Value;
        Log.Event(new ReproEvent { Phase = "bench.step", Step = $"{variant}-{step}", Ok = s.Errors == 0, DurationMs = s.Seconds * 1000, Extra = x });
        var rate = targetRate is { } t ? $" (target {t:0}/s)" : "";
        var cpu = s.ClientCpuPct > 70 ? $", client CPU {s.ClientCpuPct:0} % (client-bound)" : $", client CPU {s.ClientCpuPct:0} %";
        Log.Info($"{Id} {variant} step {step}, {inflight} in flight{rate}: {s.OpsPerSec:0.0} ops/s, p50 {HumanFormat.Ms(s.P50)} ms p99 {HumanFormat.Ms(s.P99)} ms p99.9 {HumanFormat.Ms(s.P999)} ms max {HumanFormat.Ms(s.Max)} ms, errors {s.Errors}{ErrText(s.ErrorsByType)}{cpu}.");
    }

    public void Result(string name, string verdict, IDictionary<string, object?> metrics, string? plan = null)
    {
        var x = Common(Id[..1]);
        x["name"] = name;
        x["verdict"] = verdict;
        x["metrics"] = metrics;
        x["plan"] = plan;
        Log.Event(new ReproEvent { Phase = "bench.result", Step = name, Ok = true, Extra = x });
        Log.Result($"{Id} {name}: {verdict}; " + string.Join(", ", metrics.Select(kv => $"{kv.Key} {Fmt(kv.Value)}")) + (plan is null ? "" : $"; plan {plan}") + ".");
    }

    public void Probe(IDictionary<string, object?> fields)
    {
        var x = Common("S");
        foreach (var kv in fields) x[kv.Key] = kv.Value;
        Log.Event(new ReproEvent { Phase = "bench.probe", Ok = Convert.ToInt64(fields["errors"], CultureInfo.InvariantCulture) == 0, Extra = x });
        Log.Result("Continuity probe: " + string.Join(", ", fields.Where(kv => kv.Key is not ("startUtc" or "endUtc")).Select(kv => $"{kv.Key} {Fmt(kv.Value)}")) + ".");
    }

    public static double? R(double v) => double.IsFinite(v) ? Math.Round(v, 3) : null;

    private static string ErrText(IReadOnlyDictionary<string, long> e) => e.Count == 0 ? "" : " (" + string.Join(", ", e.Select(kv => $"{kv.Key} {kv.Value}")) + ")";

    private static string Fmt(object? v) => v switch
    {
        null => "n/a",
        double d => d.ToString("0.###", CultureInfo.InvariantCulture),
        IDictionary<string, long> m => "{" + string.Join(", ", m.Select(kv => $"{kv.Key} {kv.Value}")) + "}",
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    public async ValueTask DisposeAsync() => await Run.DisposeAsync().ConfigureAwait(false);
}

/// <summary>Summary of one measured window.</summary>
public sealed record StepSummary(DateTime StartUtc, DateTime EndUtc, double Seconds, long Ops, long Errors, IReadOnlyDictionary<string, long> ErrorsByType,
    double Avg, double P50, double P95, double P99, double P999, double Max, double ClientCpuPct)
{
    public double OpsPerSec => Seconds > 0 ? Ops / Seconds : 0;
}

/// <summary>
/// Lock-free latency histogram: log-spaced buckets with 1 % relative width from 10 µs to ~10 min, so percentiles
/// (incl. p99.9) are within ~1 % without keeping every sample.
/// </summary>
public sealed class LatencyHistogram
{
    private const double MinMs = 0.01;
    private const double Growth = 1.01;
    private static readonly double LogGrowth = Math.Log(Growth);
    private static readonly int Buckets = (int)Math.Ceiling(Math.Log(600_000 / MinMs) / LogGrowth) + 2;

    private readonly long[] _counts = new long[Buckets];
    private readonly ConcurrentDictionary<string, long> _errors = new();
    private long _count;
    private long _errorCount;
    private double _sum;
    private double _max;
    private readonly object _sumLock = new();

    public long Count => Interlocked.Read(ref _count);
    public long ErrorCount => Interlocked.Read(ref _errorCount);

    public void Record(double ms)
    {
        if (ms < 0 || double.IsNaN(ms)) ms = 0;
        Interlocked.Increment(ref _counts[Index(ms)]);
        Interlocked.Increment(ref _count);
        lock (_sumLock) { _sum += ms; if (ms > _max) _max = ms; }
    }

    public void Error(Exception ex) => Error(ErrorKey(ex));

    public void Error(string key)
    {
        Interlocked.Increment(ref _errorCount);
        _errors.AddOrUpdate(key, 1, (_, v) => v + 1);
    }

    public static string ErrorKey(Exception ex)
    {
        if (ex is ProbeFailedException pf) return $"{pf.FailedPhase}:{(pf.InnerException is null ? "failed" : ErrorKey(pf.InnerException))}";
        if (ex is TaskFailedException tf) return $"task.{tf.FailedPhase}:{(tf.InnerException is null ? "failed" : ErrorKey(tf.InnerException))}";
        if (ex is System.Net.Sockets.SocketException se) return $"SocketException:{se.SocketErrorCode}";
        if (ex is MongoCommandException mce) return $"{ex.GetType().Name}:{mce.CodeName ?? mce.Code.ToString(CultureInfo.InvariantCulture)}";
        if (ex is TimeoutException && ex.Message.Contains("waiting for a connection", StringComparison.OrdinalIgnoreCase)) return "TimeoutException:checkout";
        if (ex is TimeoutException && ex.Message.Contains("selecting a server", StringComparison.OrdinalIgnoreCase)) return "TimeoutException:serverSelection";
        return ex.GetType().Name;
    }

    private static int Index(double ms) => ms <= MinMs ? 0 : Math.Min(Buckets - 1, 1 + (int)(Math.Log(ms / MinMs) / LogGrowth));

    private static double Upper(int i) => i == 0 ? MinMs : MinMs * Math.Pow(Growth, i);

    public double Percentile(double p)
    {
        var n = Count;
        if (n == 0) return double.NaN;
        var rank = (long)Math.Ceiling(p / 100.0 * n);
        long seen = 0;
        for (var i = 0; i < _counts.Length; i++)
        {
            seen += Interlocked.Read(ref _counts[i]);
            if (seen >= rank) return Math.Min(Upper(i), _max);
        }
        return _max;
    }

    public StepSummary Summarize(DateTime startUtc, DateTime endUtc, double cpuPct)
    {
        var n = Count;
        double sum, max;
        lock (_sumLock) { sum = _sum; max = _max; }
        return new StepSummary(startUtc, endUtc, (endUtc - startUtc).TotalSeconds, n, ErrorCount,
            new Dictionary<string, long>(_errors), n == 0 ? double.NaN : sum / n,
            Percentile(50), Percentile(95), Percentile(99), Percentile(99.9), n == 0 ? double.NaN : max, cpuPct);
    }
}

/// <summary>Whole-machine CPU % since the last Reset (Windows GetSystemTimes; NaN elsewhere). Judges "load VM CPU &lt; 70 %".</summary>
public sealed class SystemCpuMeter
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private long _idle, _kernel, _user;

    public SystemCpuMeter() => Reset();

    public void Reset()
    {
        if (OperatingSystem.IsWindows()) GetSystemTimes(out _idle, out _kernel, out _user);
    }

    public double Percent()
    {
        if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var i, out var k, out var u)) return double.NaN;
        // Kernel time includes idle time.
        var total = (k - _kernel) + (u - _user);
        return total <= 0 ? 0 : 100.0 * (total - (i - _idle)) / total;
    }
}

/// <summary>Process CPU as % of all cores over a window (the bench is the only load on the client VM).</summary>
public sealed class CpuMeter
{
    private readonly Process _p = Process.GetCurrentProcess();
    private TimeSpan _cpu;
    private long _ts;

    public CpuMeter() => Reset();

    public void Reset()
    {
        _p.Refresh();
        _cpu = _p.TotalProcessorTime;
        _ts = Stopwatch.GetTimestamp();
    }

    public double Percent()
    {
        _p.Refresh();
        var wall = Stopwatch.GetElapsedTime(_ts).TotalMilliseconds;
        return wall <= 0 ? 0 : (_p.TotalProcessorTime - _cpu).TotalMilliseconds / (wall * Environment.ProcessorCount) * 100.0;
    }
}
