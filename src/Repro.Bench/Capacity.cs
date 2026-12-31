using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Repro.Common.Cli;
using Repro.Common.Config;
using Repro.Common.Logging;
using Repro.Common.Net;
using Repro.Common.Probe;

namespace Repro.Bench;

/// <summary>
/// Fixed dataset of the capacity tests (A = held connections, B = task throughput), identical on every system:
/// 20,000 input documents of exactly 48 KiB BSON and 20,000 output documents of exactly 512 B, index {ReqId: 1} on both.
/// Updates rewrite fixed-length fields only, so document sizes never change.
/// </summary>
public static class CapData
{
    public const string In = "bench_cap_in";
    public const string Out = "bench_cap_out";
    public const string Control = "bench_control";
    public const int Docs = 20_000;
    public const int InBytes = 48 * 1024;
    public const int OutBytes = 512;
    public const string SeededStatus = "seeded--";
    public const string Calc1Status = "calc1-ok";
    public const string DoneStatus = "done-ok-";
    private static readonly DateTime Epoch = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    public static string Key(int n) => "cap-" + n.ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>Input n: pseudo-random printable payload (deterministic per n) so storage compression is not unrealistically high.</summary>
    public static BsonDocument Input(int n)
    {
        var d = new BsonDocument { { "_id", n }, { "ReqId", Key(n) }, { "CreatedAt", Epoch }, { "Payload", "" } };
        var len = InBytes - d.ToBson().Length;
        var rnd = new Random(n);
        d["Payload"] = string.Create(len, rnd, (span, r) => { for (var i = 0; i < span.Length; i++) span[i] = Alphabet[r.Next(Alphabet.Length)]; });
        return Exact(d, InBytes);
    }

    public static BsonDocument Output(int n)
    {
        var d = new BsonDocument { { "_id", n }, { "ReqId", Key(n) }, { "Status", SeededStatus }, { "Seq", 0L }, { "UpdatedAt", Epoch }, { "Result", "" } };
        d["Result"] = new string('r', OutBytes - d.ToBson().Length);
        return Exact(d, OutBytes);
    }

    public static readonly int ResultChars = Output(0)["Result"].AsString.Length;

    public static BsonDocument Update(string status, long seq) => new("$set", new BsonDocument
    {
        { "Status", status }, { "Seq", seq }, { "UpdatedAt", DateTime.UtcNow }, { "Result", new string('u', ResultChars) },
    });

    public static BsonDocument ResetUpdate() => new("$set", new BsonDocument
    {
        { "Status", SeededStatus }, { "Seq", 0L }, { "UpdatedAt", Epoch }, { "Result", new string('r', ResultChars) },
    });

    /// <summary>Keys owned by one load VM (n mod vms == vm): no two VMs ever update the same output document.</summary>
    public static int[] Partition(int vms, int vm) => Enumerable.Range(0, Docs).Where(n => n % vms == vm).ToArray();

    private static BsonDocument Exact(BsonDocument d, int bytes)
    {
        var got = d.ToBson().Length;
        if (got != bytes) throw new InvalidOperationException($"Document is {got} B, expected {bytes} B.");
        return d;
    }
}

/// <summary>Load-VM-side numbers of one stage on one VM, exchanged through bench_control.</summary>
public sealed record VmStage(int Vm, double Achieved, long Attempts, long Errors, long SampleAttempts, long SampleErrors, double P99, double CpuAvg, double PortsPctMax);

public sealed record StageVerdict(bool Valid, IReadOnlyList<string> Reasons, double Achieved, double ErrorPct, double SampleErrorPct, double MaxP99, double MaxCpu, double MaxPortsPct);

/// <summary>Stage validity, fixed before the run (docs: test design). A stage is valid only if every rule holds.</summary>
public static class CapJudge
{
    public const double MinAchievedRatio = 0.95;
    public const double MaxErrorRate = 0.01;
    public const double MaxVmCpuPct = 70;
    public const double MaxPortsPct = 90;
    public const double MaxP99Factor = 3;

    /// <param name="target">Total target over all VMs (A: connections held, B: tasks/s started).</param>
    /// <param name="refP99">p99 of the first valid stage (NaN while none is valid yet).</param>
    public static StageVerdict Judge(IReadOnlyList<VmStage> vms, int expectedVms, double target, double refP99)
    {
        var reasons = new List<string>();
        var reported = vms.Select(v => v.Vm).Distinct().Count();
        if (reported < expectedVms) reasons.Add($"only {reported} of {expectedVms} load VMs reported");
        var achieved = vms.Sum(v => v.Achieved);
        if (achieved < target * MinAchievedRatio) reasons.Add($"achieved {achieved:0.#} < 95 % of target {target:0.#}");
        var attempts = vms.Sum(v => v.Attempts);
        var errPct = attempts > 0 ? 100.0 * vms.Sum(v => v.Errors) / attempts : 0;
        if (errPct >= MaxErrorRate * 100) reasons.Add($"error rate {errPct:0.##} % >= 1 %");
        var sAttempts = vms.Sum(v => v.SampleAttempts);
        var sErrPct = sAttempts > 0 ? 100.0 * vms.Sum(v => v.SampleErrors) / sAttempts : 0;
        if (sErrPct >= MaxErrorRate * 100) reasons.Add($"sample error rate {sErrPct:0.##} % >= 1 %");
        var maxCpu = vms.Where(v => double.IsFinite(v.CpuAvg)).Select(v => v.CpuAvg).DefaultIfEmpty(0).Max();
        if (maxCpu >= MaxVmCpuPct) reasons.Add($"load VM CPU {maxCpu:0.#} % >= 70 %");
        var maxPorts = vms.Select(v => v.PortsPctMax).DefaultIfEmpty(0).Max();
        if (maxPorts > MaxPortsPct) reasons.Add($"ephemeral ports {maxPorts:0.#} % in use > 90 %");
        var p99s = vms.Where(v => double.IsFinite(v.P99)).Select(v => v.P99).ToArray();
        var maxP99 = p99s.Length > 0 ? p99s.Max() : double.NaN;
        if (p99s.Length == 0 && attempts + sAttempts > 0) reasons.Add("no successful operation to measure p99");
        if (double.IsFinite(refP99) && refP99 > 0 && maxP99 > MaxP99Factor * refP99) reasons.Add($"p99 {maxP99:0.#} ms > 3x first valid stage p99 {refP99:0.#} ms");
        return new StageVerdict(reasons.Count == 0, reasons, achieved, errPct, sErrPct, maxP99, maxCpu, maxPorts);
    }
}

/// <summary>Shared schedule and per-stage verdict exchange across load VMs (same --start-utc / --run-key on every VM).</summary>
public sealed class CapCoord
{
    public string RunKey { get; private init; } = "";
    public int Vms { get; private init; }
    public int Vm { get; private init; }
    public DateTime StartUtc { get; private init; }

    public static CapCoord Read(Args a, string test)
    {
        var vms = Math.Max(1, a.Int("load-vm-count", Math.Max(1, Bench.EnvInt("REPRO_LOAD_VM_COUNT"))));
        var vm = a.Int("vm-index", Bench.EnvInt("REPRO_VM_INDEX"));
        var start = a.StrOrNull("start-utc");
        var key = a.StrOrNull("run-key");
        if (vms > 1 && (start is null || key is null)) throw new ArgumentException("--start-utc and --run-key are required with more than one load VM (same values on every VM).");
        if (vm < 0 || vm >= vms) throw new ArgumentException($"--vm-index must be 0..{vms - 1}.");
        var startUtc = start is null ? DateTime.UtcNow.AddSeconds(15)
            : DateTime.Parse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return new CapCoord { Vms = vms, Vm = vm, StartUtc = startUtc, RunKey = key ?? $"{test}-{DateTime.UtcNow:yyyyMMddHHmmss}" };
    }

    public IEnumerable<KeyValuePair<string, string>> Describe() =>
    [
        new("runKey", RunKey), new("loadVmCount", Vms.ToString(CultureInfo.InvariantCulture)), new("vmIndex", Vm.ToString(CultureInfo.InvariantCulture)), new("startUtc", StartUtc.ToString("o")),
        new("codeCommit", CodeCommit.Value),
    ];

    /// <summary>git HEAD of the working directory (+ "-dirty" with uncommitted tracked changes); REPRO_CODE_COMMIT overrides.</summary>
    public static readonly Lazy<string> CodeCommit = new(() =>
    {
        var env = Environment.GetEnvironmentVariable("REPRO_CODE_COMMIT");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        static string Git(string args)
        {
            using var p = Process.Start(new ProcessStartInfo("git", args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return p.ExitCode == 0 ? o.Trim() : throw new InvalidOperationException("git failed");
        }
        try
        {
            var head = Git("rev-parse HEAD");
            return Git("status --porcelain --untracked-files=no").Length > 0 ? head + "-dirty" : head;
        }
        catch { return "unknown"; }
    });

    /// <summary>This VM's share of a total (remainder to the lowest indexes).</summary>
    public int Share(int total) => total / Vms + (Vm < total % Vms ? 1 : 0);

    public static async Task WaitUntilAsync(DateTime utc, CancellationToken ct)
    {
        var d = utc - DateTime.UtcNow;
        if (d > TimeSpan.Zero) await Task.Delay(d, ct).ConfigureAwait(false);
    }

    /// <summary>Writes this VM's stage document, waits until <paramref name="readAt"/>, then reads every VM's document (up to 10 s more).</summary>
    public async Task<List<VmStage>> ExchangeAsync(IMongoCollection<BsonDocument> ctl, string test, int stage, VmStage mine, BsonDocument extra, DateTime readAt, ReproLog log, CancellationToken ct)
    {
        var doc = new BsonDocument
        {
            { "_id", $"{RunKey}|{test}|{stage}|{Vm}" }, { "runKey", RunKey }, { "test", test }, { "stage", stage }, { "vm", Vm },
            { "achieved", mine.Achieved }, { "attempts", mine.Attempts }, { "errors", mine.Errors }, { "sampleAttempts", mine.SampleAttempts },
            { "sampleErrors", mine.SampleErrors }, { "p99", mine.P99 }, { "cpuAvg", mine.CpuAvg }, { "portsPctMax", mine.PortsPctMax }, { "extra", extra },
        };
        try { await ctl.ReplaceOneAsync(new BsonDocument("_id", doc["_id"]), doc, new ReplaceOptions { IsUpsert = true }, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.Warn($"bench_control write failed ({ex.GetType().Name}); other VMs will see this VM as missing."); }
        await WaitUntilAsync(readAt, ct).ConfigureAwait(false);
        var until = DateTime.UtcNow.AddSeconds(10);
        List<VmStage> all = [mine];
        while (true)
        {
            try
            {
                var docs = await ctl.Find(new BsonDocument { { "runKey", RunKey }, { "test", test }, { "stage", stage } }).ToListAsync(ct).ConfigureAwait(false);
                all = docs.Select(d => new VmStage(d["vm"].ToInt32(), d["achieved"].ToDouble(), d["attempts"].ToInt64(), d["errors"].ToInt64(), d["sampleAttempts"].ToInt64(),
                    d["sampleErrors"].ToInt64(), d["p99"].ToDouble(), d["cpuAvg"].ToDouble(), d["portsPctMax"].ToDouble())).ToList();
                if (all.All(v => v.Vm != Vm)) all.Add(mine);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.Warn($"bench_control read failed ({ex.GetType().Name})."); }
            if (all.Select(v => v.Vm).Distinct().Count() >= Vms || DateTime.UtcNow >= until) return all;
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Once per second: whole-VM CPU, ephemeral ports, connections to the target, plus test counters (bench.sec events, UTC).</summary>
// TODO(capbench-next): keep the raw 1-second samples. bench.sec events were not in the 2026-12-31 export, so per-second load-VM CPU
// (duration/frequency of 100 % spikes) could not be checked afterwards. Write each stage's rows to a local CSV and include bench.sec in the export.
public sealed class SecondSampler : IDisposable
{
    private sealed record Row(DateTime Utc, double Cpu, double PortsPct, int ToTarget, double Level);

    private readonly List<Row> _rows = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public SecondSampler(Bench b, string test, int targetPort, Func<double> level, Func<IDictionary<string, object?>> counters)
    {
        _loop = Task.Run(async () =>
        {
            var cpu = new SystemCpuMeter();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                {
                    var c = cpu.Percent();
                    cpu.Reset();
                    var tcp = HostStats.Tcp(targetPort);
                    var ports = tcp.EphemeralMax > 0 ? 100.0 * tcp.EphemeralInUse / tcp.EphemeralMax : 0;
                    var lv = level();
                    var row = new Row(DateTime.UtcNow, c, ports, tcp.ToDocDb, lv);
                    lock (_rows) _rows.Add(row);
                    var x = new Dictionary<string, object?>
                    {
                        ["test"] = test, ["vmCpuPct"] = double.IsFinite(c) ? Math.Round(c, 1) : null, ["ephemeralInUse"] = tcp.EphemeralInUse, ["ephemeralMax"] = tcp.EphemeralMax,
                        ["portsPct"] = Math.Round(ports, 1), ["toTarget"] = tcp.ToDocDb, ["established"] = tcp.Established, ["timeWait"] = tcp.TimeWait,
                    };
                    foreach (var kv in counters()) x[kv.Key] = kv.Value;
                    b.Log.Event(new ReproEvent { Phase = "bench.sec", Ok = true, Extra = x });
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    public (double CpuAvg, double CpuMax, double PortsPctMax, double LevelAvg, int ToTargetMax) Window(DateTime fromUtc, DateTime toUtc)
    {
        Row[] w;
        lock (_rows) w = _rows.Where(r => r.Utc > fromUtc && r.Utc <= toUtc).ToArray();
        if (w.Length == 0) return (double.NaN, double.NaN, 0, 0, 0);
        var cpu = w.Select(r => r.Cpu).Where(double.IsFinite).ToArray();
        return (cpu.Length > 0 ? cpu.Average() : double.NaN, cpu.Length > 0 ? cpu.Max() : double.NaN, w.Max(r => r.PortsPct), w.Average(r => r.Level), w.Max(r => r.ToTarget));
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
        _stop.Dispose();
    }
}

/// <summary>
/// One customer-like task with its OWN connection: new MongoClient (unique settings, pool size 1) -> read the 48 KiB input ->
/// calculation 1 -> update output (MatchedCount must be 1) -> calculation 2 -> update -> unregister and dispose the cluster.
/// ClusterRegistry.UnregisterAndDisposeCluster closes the task's sockets (MongoClient.Dispose alone leaves the registry cluster open).
/// </summary>
public sealed class CapTaskRunner
{
    private readonly MongoClientSettings _base;
    private readonly string _prefix;
    private readonly TimeSpan _calc;
    private long _taskNo;
    private long _seq;
    private long _poolOpened;
    private long _poolClosed;

    public long PoolOpened => Interlocked.Read(ref _poolOpened);
    public long PoolClosed => Interlocked.Read(ref _poolClosed);

    public CapTaskRunner(string conn, string prefix, TimeSpan calc)
    {
        _base = ClientProfile.Parse("bp").BuildSettings(conn);
        _base.MaxConnectionPoolSize = 1;
        _base.MinConnectionPoolSize = 0;
        _prefix = prefix;
        _calc = calc;
    }

    // TODO(capbench-next): record per-phase times (connect TCP/TLS/auth, read, update x2, cleanup, calculation) as histograms and
    // fill the step's "phases" field; only the total was recorded on 2026-12-31, so p99 tail latency could not be attributed.
    /// <returns>Total task time in ms.</returns>
    /// <param name="beforeCleanup">Called once the task's work is done, before its cluster is unregistered and disposed
    /// (used to count the connections one task holds, driver monitors included).</param>
    public async Task<double> RunAsync(int key, CancellationToken ct, Action? beforeCleanup = null)
    {
        var t0 = Stopwatch.GetTimestamp();
        var s = _base.Clone();
        s.ApplicationName = $"{_prefix}-{Interlocked.Increment(ref _taskNo)}";
        s.ClusterConfigurator = cb => cb
            .Subscribe<ConnectionOpenedEvent>(_ => Interlocked.Increment(ref _poolOpened))
            .Subscribe<ConnectionClosedEvent>(_ => Interlocked.Increment(ref _poolClosed));
        var client = new MongoClient(s);
        try
        {
            var db = client.GetDatabase(Repro.Common.Data.Names.Database);
            var filter = new BsonDocument("ReqId", CapData.Key(key));
            var input = await db.GetCollection<RawBsonDocument>(CapData.In).Find(filter).Limit(1).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (input is null) throw new TaskFailedException("notFound", null);
            var output = db.GetCollection<BsonDocument>(CapData.Out);
            foreach (var status in new[] { CapData.Calc1Status, CapData.DoneStatus })
            {
                await Task.Delay(_calc, ct).ConfigureAwait(false);
                var r = await output.UpdateOneAsync(filter, CapData.Update(status, Interlocked.Increment(ref _seq)), cancellationToken: ct).ConfigureAwait(false);
                if (r.MatchedCount != 1) throw new TaskFailedException($"matched{r.MatchedCount}", null);
            }
            return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        }
        finally
        {
            try { beforeCleanup?.Invoke(); } catch { }
            try { ClusterRegistry.Instance.UnregisterAndDisposeCluster(client.Cluster); } catch { }
            try { client.Dispose(); } catch { }
        }
    }
}

/// <summary>cseed / ca / cb / cgate: the capacity tests (DocumentDB tiers vs MongoDB). Synthetic results, not customer numbers.</summary>
public static class Capacity
{
    public const int MaxConnections = 50_000;

    // ------------------------------------------------------------------ cseed
    public static async Task<int> SeedAsync(Args a)
    {
        var mode = a.Str("mode", "seed");
        if (mode is not ("seed" or "reset" or "verify")) throw new ArgumentException("--mode must be seed|reset|verify.");
        await using var b = await Bench.StartAsync("CSEED", a, [new("mode", mode), new("codeCommit", CapCoord.CodeCommit.Value)]).ConfigureAwait(false);
        using var c = b.Client(8);
        var db = c.GetDatabase(Repro.Common.Data.Names.Database);
        var input = db.GetCollection<BsonDocument>(CapData.In);
        var output = db.GetCollection<BsonDocument>(CapData.Out);
        if (mode == "seed")
        {
            await db.DropCollectionAsync(CapData.In, b.Ct).ConfigureAwait(false);
            await db.DropCollectionAsync(CapData.Out, b.Ct).ConfigureAwait(false);
            await db.DropCollectionAsync(CapData.Control, b.Ct).ConfigureAwait(false);
            var sw = Stopwatch.StartNew();
            const int batch = 100;
            await Parallel.ForEachAsync(Enumerable.Range(0, CapData.Docs / batch), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = b.Ct }, async (i, ct) =>
            {
                var ids = Enumerable.Range(i * batch, batch).ToArray();
                await input.InsertManyAsync(ids.Select(CapData.Input), new InsertManyOptions { IsOrdered = false }, ct).ConfigureAwait(false);
                await output.InsertManyAsync(ids.Select(CapData.Output), new InsertManyOptions { IsOrdered = false }, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            b.Log.Info($"Inserted {CapData.Docs} input + {CapData.Docs} output documents in {sw.Elapsed.TotalSeconds:0} s.");
            foreach (var coll in new[] { input, output })
                await coll.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(new BsonDocument("ReqId", 1), new CreateIndexOptions { Name = "ReqId_1" }), cancellationToken: b.Ct).ConfigureAwait(false);
        }
        else if (mode == "reset")
        {
            var r = await output.UpdateManyAsync(FilterDocument.Empty, CapData.ResetUpdate(), cancellationToken: b.Ct).ConfigureAwait(false);
            b.Log.Info($"Reset {r.MatchedCount} output documents.");
        }

        var problems = await VerifyAsync(db, b).ConfigureAwait(false);
        var ok = problems.Count == 0;
        b.Result("dataset", ok ? "ok" : "FAILED", new Dictionary<string, object?>
        {
            ["docsPerCollection"] = CapData.Docs, ["inputBytes"] = CapData.InBytes, ["outputBytes"] = CapData.OutBytes,
            ["logicalBytes"] = (long)CapData.Docs * (CapData.InBytes + CapData.OutBytes), ["problems"] = string.Join("; ", problems),
        });
        b.Run.Footer(ok ? Verdict.NotReproduced : Verdict.Inconclusive, ok ? "dataset verified" : "dataset check failed");
        return ok ? 0 : 1;
    }

    private static class FilterDocument { public static readonly BsonDocument Empty = []; }

    /// <summary>Counts, index, exact sizes of 20 random documents per collection, every output in the seeded state.</summary>
    private static async Task<List<string>> VerifyAsync(IMongoDatabase db, Bench b)
    {
        var problems = new List<string>();
        foreach (var (name, bytes) in new[] { (CapData.In, CapData.InBytes), (CapData.Out, CapData.OutBytes) })
        {
            var raw = db.GetCollection<RawBsonDocument>(name);
            var n = await db.GetCollection<BsonDocument>(name).CountDocumentsAsync(FilterDocument.Empty, cancellationToken: b.Ct).ConfigureAwait(false);
            if (n != CapData.Docs) problems.Add($"{name}: {n} documents, expected {CapData.Docs}");
            var idx = await (await db.GetCollection<BsonDocument>(name).Indexes.ListAsync(b.Ct).ConfigureAwait(false)).ToListAsync(b.Ct).ConfigureAwait(false);
            if (!idx.Any(i => i["key"].AsBsonDocument.Names.SequenceEqual(["ReqId"]))) problems.Add($"{name}: no {{ReqId: 1}} index");
            foreach (var id in Enumerable.Range(0, 20).Select(_ => Random.Shared.Next(CapData.Docs)))
            {
                using var d = await raw.Find(new BsonDocument("_id", id)).FirstOrDefaultAsync(b.Ct).ConfigureAwait(false);
                if (d is null) { problems.Add($"{name}: _id {id} missing"); break; }
                if (d.Slice.Length != bytes) { problems.Add($"{name}: _id {id} is {d.Slice.Length} B, expected {bytes} B"); break; }
            }
            var storage = await LongRun.StorageAsync(db, name, b.Ct).ConfigureAwait(false);
            b.Log.Info($"{name}: {n} documents, " + string.Join(", ", storage.Where(kv => kv.Key is "size" or "storageSize" or "totalIndexSize" or "avgObjSize").Select(kv => $"{kv.Key} {kv.Value}")) + ".");
        }
        var notSeeded = await db.GetCollection<BsonDocument>(CapData.Out).CountDocumentsAsync(new BsonDocument("Status", new BsonDocument("$ne", CapData.SeededStatus)), cancellationToken: b.Ct).ConfigureAwait(false);
        if (notSeeded != 0) problems.Add($"{CapData.Out}: {notSeeded} documents not in the seeded state (run --mode reset)");
        return problems;
    }

    private static async Task<long> ResetPartitionAsync(IMongoCollection<BsonDocument> output, CapCoord co, CancellationToken ct)
    {
        var filter = co.Vms == 1 ? FilterDocument.Empty : new BsonDocument("_id", new BsonDocument("$mod", new BsonArray { co.Vms, co.Vm }));
        var r = await output.UpdateManyAsync(filter, CapData.ResetUpdate(), cancellationToken: ct).ConfigureAwait(false);
        var expected = CapData.Partition(co.Vms, co.Vm).Length;
        if (r.MatchedCount != expected) throw new InvalidOperationException($"Reset matched {r.MatchedCount} output documents, expected {expected} (seed the dataset first).");
        return r.MatchedCount;
    }

    private static IMongoCollection<BsonDocument> ControlColl(IMongoClient c) => Bench.Coll(c, CapData.Control);

    private static void CheckPorts(int perVmConnections, bool allowSmall)
    {
        var (_, count) = HostStats.EphemeralRange();
        if (perVmConnections > count * CapJudge.MaxPortsPct / 100 && !allowSmall)
            throw new ArgumentException($"{perVmConnections} connections per VM need more than 90 % of the {count} dynamic ports: widen the range (scripts\\set-portrange.ps1 -Start 1025 -Num 64510) and reboot.");
    }

    private sealed class HeldConn(Stream s)
    {
        public Stream S { get; } = s;
        public int Busy;
        public volatile bool Dead;
    }

    // ------------------------------------------------------------------ ca (test A)
    public static async Task<int> AAsync(Args a)
    {
        var stages = a.Ints("stages", "5000,10000,20000,30000,40000,50000");
        var maxTotal = a.Int("max-total", MaxConnections);
        var holdSec = a.Int("hold-sec", 60);
        var openRate = a.Int("open-rate", 200);
        var sampleRate = a.Int("sample-rate", 20);
        var slackSec = a.Int("open-slack-sec", 30);
        var allowSmall = a.Bool("allow-small-port-range", false);
        var co = CapCoord.Read(a, "A");
        if (maxTotal > MaxConnections) throw new ArgumentException($"--max-total is capped at {MaxConnections}.");
        var plan = stages.Where(s => s > 0 && s <= maxTotal).Distinct().Order().ToArray();
        if (plan.Length == 0) throw new ArgumentException("No stage at or below --max-total.");
        CheckPorts(co.Share(plan[^1]), allowSmall);
        await using var b = await Bench.StartAsync("CA", a, [new("stagesTotal", string.Join(",", plan)), new("holdSec", holdSec.ToString(CultureInfo.InvariantCulture)),
            new("openRateTotal", openRate.ToString(CultureInfo.InvariantCulture)), new("sampleRateTotal", sampleRate.ToString(CultureInfo.InvariantCulture)), .. co.Describe()]).ConfigureAwait(false);

        var probe = new RawProbe(b.Conn) { AbortiveClose = true, CacheAddresses = true };
        var ep = await probe.ResolveEndpointAsync(b.Ct).ConfigureAwait(false);
        using var admin = b.Client(2);
        var ctl = ControlColl(admin);
        var held = new ConcurrentDictionary<long, HeldConn>();
        var holders = new ConcurrentBag<Task>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long holdNo = 0;
        int Live() => held.Values.Count(h => !h.Dead);
        using var sampler = new SecondSampler(b, "A", ep.Port, () => held.Count, () => new Dictionary<string, object?> { ["held"] = held.Count });

        var refP99 = double.NaN;
        int lastValid = 0, firstInvalid = 0, prevTotal = 0;
        var t = co.StartUtc;
        b.Log.Info($"Test A: stages {string.Join(", ", plan)} connections in total over {co.Vms} VM(s), first stage at {t:HH:mm:ss} UTC.");
        try
        {
            for (var k = 0; k < plan.Length; k++)
            {
                var total = plan[k];
                var perVm = co.Share(total);
                var openSec = (total - prevTotal) / (double)openRate;
                var holdStart = t + TimeSpan.FromSeconds(openSec + slackSec);
                var holdEnd = holdStart + TimeSpan.FromSeconds(holdSec);
                await CapCoord.WaitUntilAsync(t, b.Ct).ConfigureAwait(false);

                var opens = new LatencyHistogram();
                var toOpen = Math.Max(0, perVm - Live());
                var rate = openRate / (double)co.Vms;
                var gate = new SemaphoreSlim(500);
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < toOpen; i++)
                {
                    var due = TimeSpan.FromSeconds(i / rate) - sw.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due, b.Ct).ConfigureAwait(false);
                    if (DateTime.UtcNow >= holdStart) { for (var j = i; j < toOpen; j++) opens.Error("openWindowExceeded"); break; }
                    await gate.WaitAsync(b.Ct).ConfigureAwait(false);
                    var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var task = Task.Run(async () =>
                    {
                        var id = Interlocked.Increment(ref holdNo);
                        HeldConn? mine = null;
                        var r = await probe.RunAsync(Repro.Common.Data.Names.Database, CapData.Out, CapData.Key(Random.Shared.Next(CapData.Docs)), b.Ct, ep,
                            hold: async (stream, ct) =>
                            {
                                mine = new HeldConn(stream);
                                held[id] = mine;
                                opened.TrySetResult();
                                await release.Task.WaitAsync(ct).ConfigureAwait(false);
                            },
                            onOpened: pt => opens.Record(Connections.HandshakeMs(pt))).ConfigureAwait(false);
                        held.TryRemove(id, out _);
                        if (!opened.Task.IsCompleted)
                        {
                            opens.Error(r.FailedPhase is null ? "closedEarly" : $"{r.FailedPhase}:{r.Error?.GetType().Name}");
                            opened.TrySetResult();
                        }
                        else if (r.FailedPhase is not null && !release.Task.IsCompleted && mine is not null) mine.Dead = true;
                    });
                    holders.Add(task);
                    _ = opened.Task.ContinueWith(_ => gate.Release(), TaskScheduler.Default);
                }

                await CapCoord.WaitUntilAsync(holdStart, b.Ct).ConfigureAwait(false);
                var heldAtStart = Live();
                var samples = new LatencyHistogram();
                await SampleAsync(held.Values.Where(h => !h.Dead).ToArray(), sampleRate / (double)co.Vms, holdEnd, samples, b.Ct).ConfigureAwait(false);
                var heldAtEnd = Live();
                var server = await Connections.ServerStatusAsync(admin, b.Ct).ConfigureAwait(false);
                var serverAtUtc = DateTime.UtcNow;
                var w = sampler.Window(t, holdEnd);
                var hs = opens.Summarize(t, holdEnd, w.CpuAvg);
                var ss = samples.Summarize(holdStart, holdEnd, w.CpuAvg);
                var mineStage = new VmStage(co.Vm, heldAtEnd, toOpen, hs.Errors, ss.Ops + ss.Errors, ss.Errors, ss.P99, w.CpuAvg, w.PortsPctMax);
                var all = await co.ExchangeAsync(ctl, "A", k + 1, mineStage, new BsonDocument { { "heldAtHoldStart", heldAtStart }, { "handshakeP99", hs.P99 } },
                    holdEnd.AddSeconds(10), b.Log, b.Ct).ConfigureAwait(false);
                var v = CapJudge.Judge(all, co.Vms, total, refP99);

                b.Step(hs, "A-open", k + 1, perVm, more: new Dictionary<string, object?>
                {
                    ["targetTotal"] = total, ["targetThisVm"] = perVm, ["opened"] = toOpen - hs.Errors, ["heldAtHoldStart"] = heldAtStart, ["heldAtHoldEnd"] = heldAtEnd,
                    ["sampleOk"] = ss.Ops, ["sampleErrors"] = ss.Errors, ["sampleErrorsByType"] = ss.ErrorsByType, ["sampleP50Ms"] = Bench.R(ss.P50), ["sampleP99Ms"] = Bench.R(ss.P99),
                    ["vmCpuAvgPct"] = Bench.R(w.CpuAvg), ["vmCpuMaxPct"] = Bench.R(w.CpuMax), ["portsPctMax"] = Bench.R(w.PortsPctMax), ["toTargetMax"] = w.ToTargetMax,
                    ["serverConnections"] = server.Connections, ["serverResidentMb"] = server.ResidentMb, ["serverStatus"] = server.Note,
                    ["serverStatusCommand"] = ServerStatusCommand, ["serverStatusAtUtc"] = serverAtUtc.ToString("o"),
                    ["stageStartUtc"] = t.ToString("o"), ["holdStartUtc"] = holdStart.ToString("o"), ["holdEndUtc"] = holdEnd.ToString("o"),
                });
                LogVerdict(b, "A", k + 1, total, v, all.Count, $"{v.Achieved:0} of {total} held, handshake p50 {HumanFormat.Ms(hs.P50)} ms p99 {HumanFormat.Ms(hs.P99)} ms (this VM), sample p99 {HumanFormat.Ms(v.MaxP99)} ms");
                if (!v.Valid) { firstInvalid = total; break; }
                lastValid = total;
                if (double.IsNaN(refP99)) refP99 = v.MaxP99;
                prevTotal = total;
                t = holdEnd.AddSeconds(20);
            }
        }
        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { b.Log.Warn("Test A cut by the deadline / Ctrl+C."); }
        finally
        {
            release.TrySetResult();
            try { await Task.WhenAll(holders.ToArray()).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false); } catch { }
        }
        b.Result("A", lastValid > 0 ? "measured" : "no valid stage", new Dictionary<string, object?>
        {
            ["lastValidTotal"] = lastValid, ["firstInvalidTotal"] = firstInvalid == 0 ? null : firstInvalid, ["maxTotal"] = maxTotal,
        });
        b.Run.Footer(Verdict.NotReproduced, $"A: last valid {lastValid}, first invalid {(firstInvalid == 0 ? "none" : firstInvalid)}");
        return 0;
    }

    /// <summary>During the hold: <paramref name="perSec"/> small finds per second, each on a random idle held connection.</summary>
    private static async Task SampleAsync(HeldConn[] conns, double perSec, DateTime until, LatencyHistogram h, CancellationToken ct)
    {
        if (conns.Length == 0 || perSec <= 0) { await CapCoord.WaitUntilAsync(until, ct).ConfigureAwait(false); return; }
        var tasks = new List<Task>();
        var sw = Stopwatch.StartNew();
        for (long n = 0; ; n++)
        {
            var due = TimeSpan.FromSeconds(n / perSec) - sw.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due, ct).ConfigureAwait(false);
            if (DateTime.UtcNow >= until) break;
            HeldConn? c = null;
            for (var tries = 0; tries < 16 && c is null; tries++)
            {
                var x = conns[Random.Shared.Next(conns.Length)];
                if (!x.Dead && Interlocked.CompareExchange(ref x.Busy, 1, 0) == 0) c = x;
            }
            if (c is null) { h.Error("noLiveHeldConnection"); continue; }
            tasks.Add(Task.Run(async () =>
            {
                var t0 = Stopwatch.GetTimestamp();
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(10));
                    var r = await OpMsg.RoundTripAsync(c.S, new BsonDocument
                    {
                        { "find", CapData.Out }, { "filter", new BsonDocument("ReqId", CapData.Key(Random.Shared.Next(CapData.Docs))) },
                        { "projection", new BsonDocument("_id", 1) }, { "limit", 1 }, { "singleBatch", true }, { "$db", Repro.Common.Data.Names.Database },
                    }, cts.Token).ConfigureAwait(false);
                    if (r.GetValue("ok", 0).ToDouble() != 1) h.Error("sampleCommandFailed");
                    else if (r["cursor"]["firstBatch"].AsBsonArray.Count != 1) h.Error("sampleNotFound");
                    else h.Record(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                }
                catch (Exception ex) { c.Dead = true; h.Error(ex is OperationCanceledException && !ct.IsCancellationRequested ? "sampleTimeout" : LatencyHistogram.ErrorKey(ex)); }
                finally { Volatile.Write(ref c.Busy, 0); }
            }, CancellationToken.None));
        }
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    private static void LogVerdict(Bench b, string test, int stage, double target, StageVerdict v, int reported, string detail)
    {
        b.Log.Event(new ReproEvent
        {
            Phase = "bench.verdict", Step = $"{test}-{stage}", Ok = v.Valid, Extra = new Dictionary<string, object?>
            {
                ["test"] = test, ["stage"] = stage, ["target"] = target, ["valid"] = v.Valid, ["reasons"] = v.Reasons, ["achievedTotal"] = Math.Round(v.Achieved, 1),
                ["errorPct"] = Math.Round(v.ErrorPct, 3), ["sampleErrorPct"] = Math.Round(v.SampleErrorPct, 3), ["maxP99Ms"] = Bench.R(v.MaxP99),
                ["maxVmCpuPct"] = Bench.R(v.MaxCpu), ["maxPortsPct"] = Bench.R(v.MaxPortsPct), ["vmsReported"] = reported, ["system"] = b.System, ["tier"] = b.Tier, ["ha"] = b.Ha,
            },
        });
        var line = $"{test} stage {stage} (target {target:0}): {(v.Valid ? "VALID" : "INVALID - " + string.Join("; ", v.Reasons))}. {detail}, errors {v.ErrorPct:0.##} %, load-VM CPU (stage avg, max of VMs) {v.MaxCpu:0} %, ports {v.MaxPortsPct:0} %.";
        if (v.Valid) b.Log.Result(line); else b.Log.Warn(line);
    }

    // ------------------------------------------------------------------ cb (test B)
    public static async Task<int> BAsync(Args a)
    {
        var rates = a.Ints("rates", "135,270,540");
        var stepSec = a.Int("step-sec", 180);
        var warmSec = a.Int("warmup-sec", 60);
        var gapSec = a.Int("gap-sec", 60);
        var calcMs = a.Int("calc-ms", 200);
        var maxInFlight = a.Int("max-in-flight", 5000);
        var repeatBest = a.Bool("repeat-best", true);
        var minVmsHigh = a.Int("min-vms-above-540", 3);
        var perTaskConn = a.Int("per-task-conn-tasks", 20);
        var co = CapCoord.Read(a, "B");
        if (warmSec >= stepSec) throw new ArgumentException("--warmup-sec must be shorter than --step-sec.");
        if (gapSec < 45) throw new ArgumentException("--gap-sec must be at least 45 (drain 30 s + verdict exchange + reset).");
        await using var b = await Bench.StartAsync("CB", a, [new("ratesTotal", string.Join(",", rates)), new("stepSec", stepSec.ToString(CultureInfo.InvariantCulture)),
            new("warmupSec", warmSec.ToString(CultureInfo.InvariantCulture)), new("calcMs", calcMs.ToString(CultureInfo.InvariantCulture)), new("calcAssumption", "simulated, test-only"),
            new("repeatBest", repeatBest.ToString()), .. co.Describe()]).ConfigureAwait(false);

        var ep = await new RawProbe(b.Conn).ResolveEndpointAsync(b.Ct).ConfigureAwait(false);
        using var admin = b.Client(2);
        var ctl = ControlColl(admin);
        var output = Bench.Coll(admin, CapData.Out);
        var free = new ConcurrentQueue<int>(CapData.Partition(co.Vms, co.Vm).OrderBy(_ => Random.Shared.Next()));
        var runner = new CapTaskRunner(b.Conn, $"cap-b-{co.Vm}", TimeSpan.FromMilliseconds(calcMs));
        long inFlight = 0, secStarted = 0, secOk = 0, secErr = 0;
        using var sampler = new SecondSampler(b, "B", ep.Port, () => Interlocked.Read(ref inFlight), () => new Dictionary<string, object?>
        {
            ["inFlight"] = Interlocked.Read(ref inFlight), ["started"] = Interlocked.Exchange(ref secStarted, 0), ["ok"] = Interlocked.Exchange(ref secOk, 0),
            ["errors"] = Interlocked.Exchange(ref secErr, 0), ["poolOpened"] = runner.PoolOpened, ["poolClosed"] = runner.PoolClosed,
        });

        await ResetPartitionAsync(output, co, b.Ct).ConfigureAwait(false);
        var refP99 = double.NaN;
        var best = 0;
        var stage = 0;
        var t = co.StartUtc;
        var plan = new Queue<(int Rate, bool Repeat)>(rates.Select(r => (r, false)));
        var failuresLogged = 0;
        b.Log.Info($"Test B: {string.Join(", ", rates)} tasks/s in total over {co.Vms} VM(s), {stepSec} s per step ({warmSec} s warm-up excluded), first step at {t:HH:mm:ss} UTC.");
        try
        {
            while (plan.TryDequeue(out var p))
            {
                if (p.Rate > 540 && co.Vms < minVmsHigh)
                {
                    b.Log.Warn($"Test B: {p.Rate} tasks/s skipped: needs {minVmsHigh} load VMs (running on {co.Vms}).");
                    continue;
                }
                stage++;
                var perVm = p.Rate / (double)co.Vms;
                var measFrom = t.AddSeconds(warmSec);
                var end = t.AddSeconds(stepSec);
                var h = new LatencyHistogram();
                long mStarted = 0, mSkipped = 0, started = 0, seq = 0;
                var running = new ConcurrentDictionary<long, Task>();
                await CapCoord.WaitUntilAsync(t, b.Ct).ConfigureAwait(false);
                // DB command sample in the middle of the measured window (connections.current under load, mem.resident).
                var serverAt = measFrom + (end - measFrom) / 2;
                var serverTask = Task.Run(async () =>
                {
                    await CapCoord.WaitUntilAsync(serverAt, b.Ct).ConfigureAwait(false);
                    var st = await Connections.ServerStatusAsync(admin, b.Ct).ConfigureAwait(false);
                    return (Status: st, AtUtc: DateTime.UtcNow);
                }, b.Ct);
                var sw = Stopwatch.StartNew();
                using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5)))
                {
                    while (DateTime.UtcNow < end && await timer.WaitForNextTickAsync(b.Ct).ConfigureAwait(false))
                    {
                        var due = (long)(perVm * Math.Min(sw.Elapsed.TotalSeconds, stepSec));
                        while (started < due)
                        {
                            started++;
                            Interlocked.Increment(ref secStarted);
                            var measured = DateTime.UtcNow >= measFrom;
                            if (measured) mStarted++;
                            if (Interlocked.Read(ref inFlight) >= maxInFlight || !free.TryDequeue(out var key))
                            {
                                Interlocked.Increment(ref secErr);
                                if (measured) { mSkipped++; h.Error(Interlocked.Read(ref inFlight) >= maxInFlight ? "skipped:maxInFlight" : "skipped:noFreeKey"); }
                                continue;
                            }
                            Interlocked.Increment(ref inFlight);
                            var id = ++seq;
                            running[id] = Task.Run(async () =>
                            {
                                try
                                {
                                    var ms = await runner.RunAsync(key, b.Ct).ConfigureAwait(false);
                                    Interlocked.Increment(ref secOk);
                                    if (measured) h.Record(ms);
                                }
                                catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { }
                                catch (Exception ex)
                                {
                                    Interlocked.Increment(ref secErr);
                                    if (measured) h.Error(ex);
                                    if (Interlocked.Increment(ref failuresLogged) <= 200) b.Log.Event(ReproEvent.FromException("bench.cb.task", ex, reqId: CapData.Key(key)));
                                }
                                finally
                                {
                                    free.Enqueue(key);
                                    Interlocked.Decrement(ref inFlight);
                                    running.TryRemove(id, out _);
                                }
                            });
                        }
                    }
                }
                try { await Task.WhenAll(running.Values.ToArray()).WaitAsync(TimeSpan.FromSeconds(30), b.Ct).ConfigureAwait(false); } catch (TimeoutException) { }
                var unfinished = running.Count;
                for (var i = 0; i < unfinished; i++) h.Error("unfinishedAfterDrain");
                var (server, serverAtUtc) = await serverTask.ConfigureAwait(false);
                var w = sampler.Window(measFrom, end);
                var s = h.Summarize(measFrom, end, w.CpuAvg);
                var secs = (end - measFrom).TotalSeconds;
                var actualRate = (mStarted - mSkipped) / secs;
                var mine = new VmStage(co.Vm, actualRate, mStarted, s.Errors, 0, 0, s.P99, w.CpuAvg, w.PortsPctMax);
                var all = await co.ExchangeAsync(ctl, "B", stage, mine, new BsonDocument { { "rate", p.Rate }, { "repeat", p.Repeat }, { "okPerSec", s.Ops / secs } },
                    end.AddSeconds(40), b.Log, b.Ct).ConfigureAwait(false);
                await ResetPartitionAsync(output, co, b.Ct).ConfigureAwait(false);
                var v = CapJudge.Judge(all, co.Vms, p.Rate, refP99);
                b.Step(s, p.Repeat ? "B-repeat" : "B", stage, (int)Math.Round(w.LevelAvg), targetRate: perVm, more: new Dictionary<string, object?>
                {
                    ["targetRateTotal"] = p.Rate, ["actualRateThisVm"] = Math.Round(actualRate, 2), ["okPerSecThisVm"] = Math.Round(s.Ops / secs, 2),
                    ["concurrentTasksAvg"] = Math.Round(w.LevelAvg, 1), ["concurrentTasksExpected"] = Math.Round(actualRate * s.P50 / 1000, 1),
                    ["vmCpuAvgPct"] = Bench.R(w.CpuAvg), ["vmCpuMaxPct"] = Bench.R(w.CpuMax), ["portsPctMax"] = Bench.R(w.PortsPctMax), ["toTargetMax"] = w.ToTargetMax,
                    ["unfinished"] = unfinished, ["poolOpened"] = runner.PoolOpened, ["poolClosed"] = runner.PoolClosed, ["calcMs"] = calcMs,
                    ["stageStartUtc"] = t.ToString("o"), ["measureFromUtc"] = measFrom.ToString("o"), ["measureToUtc"] = end.ToString("o"),
                    ["serverConnections"] = server.Connections, ["serverResidentMb"] = server.ResidentMb, ["serverStatus"] = server.Note,
                    ["serverStatusCommand"] = ServerStatusCommand, ["serverStatusAtUtc"] = serverAtUtc.ToString("o"),
                });
                LogVerdict(b, p.Repeat ? "B-repeat" : "B", stage, p.Rate, v, all.Count, $"{v.Achieved:0.#} tasks/s started, task p99 {HumanFormat.Ms(v.MaxP99)} ms");
                if (v.Valid && !p.Repeat)
                {
                    best = p.Rate;
                    if (double.IsNaN(refP99)) refP99 = v.MaxP99;
                }
                if (!v.Valid && !p.Repeat) plan = new Queue<(int, bool)>();
                if (repeatBest && best > 0 && plan.Count == 0 && !p.Repeat) plan.Enqueue((best, true));
                t = end.AddSeconds(gapSec);
            }
        }
        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { b.Log.Warn("Test B cut by the deadline / Ctrl+C."); }
        var result = new Dictionary<string, object?> { ["bestValidRateTotal"] = best, ["poolOpened"] = runner.PoolOpened, ["poolClosed"] = runner.PoolClosed };
        if (!b.Ct.IsCancellationRequested && perTaskConn > 0)
        {
            int ToTarget() => System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Count(c => c.RemoteEndPoint.Port == ep.Port && c.State == System.Net.NetworkInformation.TcpState.Established);
            var conn = await PerTaskConnectionsAsync(runner, ToTarget, CapData.Partition(co.Vms, co.Vm).Take(perTaskConn), b.Ct).ConfigureAwait(false);
            await ResetPartitionAsync(output, co, b.Ct).ConfigureAwait(false);
            foreach (var kv in conn) result[kv.Key] = kv.Value;
            b.Log.Info($"Test B: one task holds {conn["perTaskConnMedian"]} connection(s) to the target (median of {conn["perTaskConnTasks"]} sequential tasks, min {conn["perTaskConnMin"]}, max {conn["perTaskConnMax"]}; pool connections per task {conn["perTaskPoolConnAvg"]}).");
        }
        b.Result("B", best > 0 ? "measured" : "no valid step", result);
        b.Run.Footer(Verdict.NotReproduced, $"B: best valid {best} tasks/s");
        return 0;
    }

    // ------------------------------------------------------------------ cgate
    /// <summary>
    /// Go/no-go before the main tests: TLS + auth work, every task opens and closes its own connection, reads find the
    /// input, both updates match exactly one document. Exit code 0 = pass, 1 = fail (do not start the main tests).
    /// </summary>
    public static async Task<int> GateAsync(Args a)
    {
        var connections = a.Int("connections", 1000);
        var tasks = a.Int("tasks", 100);
        var openRate = a.Int("open-rate", 200);
        var taskRate = a.Int("task-rate", 20);
        var calcMs = a.Int("calc-ms", 200);
        var co = CapCoord.Read(a, "GATE");
        await using var b = await Bench.StartAsync("CGATE", a, [new("connections", connections.ToString(CultureInfo.InvariantCulture)), new("tasks", tasks.ToString(CultureInfo.InvariantCulture)), .. co.Describe()]).ConfigureAwait(false);
        var fails = new List<string>();
        var url = new MongoUrl(b.Conn);
        var tls = url.UseTls || url.Scheme == MongoDB.Driver.Core.Configuration.ConnectionStringScheme.MongoDBPlusSrv;
        if (b.System == "docdb" && !tls) fails.Add("TLS is off in the DocumentDB connection string");
        if (url.AllowInsecureTls) fails.Add("certificate validation is disabled (tlsInsecure / tlsAllowInvalidCertificates)");

        var probe = new RawProbe(b.Conn) { AbortiveClose = true, CacheAddresses = true };
        var ep = await probe.ResolveEndpointAsync(b.Ct).ConfigureAwait(false);
        using var admin = b.Client(2);
        await b.WarmAsync(admin).ConfigureAwait(false);
        int ToTarget() => System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
            .Count(c => c.RemoteEndPoint.Port == ep.Port && c.State == System.Net.NetworkInformation.TcpState.Established);
        var baseline = ToTarget();

        // 1. Held connections: TLS + SCRAM + first read on each, then all closed again.
        var held = new ConcurrentBag<Stream>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openErrors = new ConcurrentDictionary<string, int>();
        var notFound = 0;
        var holders = new List<Task>();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < connections; i++)
        {
            var due = TimeSpan.FromSeconds(i / (double)openRate) - sw.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due, b.Ct).ConfigureAwait(false);
            holders.Add(Task.Run(async () =>
            {
                var r = await probe.RunAsync(Repro.Common.Data.Names.Database, CapData.In, CapData.Key(Random.Shared.Next(CapData.Docs)), b.Ct, ep,
                    hold: async (s, ct) => { held.Add(s); await release.Task.WaitAsync(ct).ConfigureAwait(false); }).ConfigureAwait(false);
                if (r.FailedPhase is not null && !release.Task.IsCompleted) openErrors.AddOrUpdate($"{r.FailedPhase}:{r.Error?.GetType().Name}", 1, (_, v) => v + 1);
                else if (r.FailedPhase is null && !r.FoundDocument) Interlocked.Increment(ref notFound);
            }));
        }
        var until = DateTime.UtcNow.AddSeconds(60);
        while (held.Count + openErrors.Values.Sum() < connections && DateTime.UtcNow < until) await Task.Delay(500, b.Ct).ConfigureAwait(false);
        var heldCount = held.Count;
        var peakHeld = ToTarget() - baseline;
        release.TrySetResult();
        try { await Task.WhenAll(holders).WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false); } catch { }
        var afterHeld = await SettleAsync(ToTarget, baseline, b.Ct).ConfigureAwait(false);
        if (heldCount != connections) fails.Add($"held {heldCount} of {connections} connections (errors: {string.Join(", ", openErrors.Select(kv => $"{kv.Key} {kv.Value}"))})");
        if (notFound > 0) fails.Add($"{notFound} first reads found no input document");
        if (afterHeld > baseline) fails.Add($"{afterHeld - baseline} held connections still open after release");
        b.Log.Info($"Gate 1/2: {heldCount} of {connections} connections opened with {(tls ? "TLS + " : "")}SCRAM and held (peak {peakHeld} to the target), {afterHeld - baseline} left after release.");

        // 2. Tasks: own client per task, read, 2 updates matching exactly 1 document, connection closed.
        var output = Bench.Coll(admin, CapData.Out);
        await ResetPartitionAsync(output, co, b.Ct).ConfigureAwait(false);
        var runner = new CapTaskRunner(b.Conn, $"cap-gate-{co.Vm}", TimeSpan.FromMilliseconds(calcMs));
        var keys = CapData.Partition(co.Vms, co.Vm).OrderBy(_ => Random.Shared.Next()).Take(tasks).ToArray();
        var taskErrors = new ConcurrentDictionary<string, int>();
        var times = new ConcurrentBag<double>();
        var peakTasks = 0;
        var running = new List<Task>();
        sw.Restart();
        for (var i = 0; i < keys.Length; i++)
        {
            var due = TimeSpan.FromSeconds(i / (double)taskRate) - sw.Elapsed;
            if (due > TimeSpan.Zero) await Task.Delay(due, b.Ct).ConfigureAwait(false);
            var key = keys[i];
            running.Add(Task.Run(async () =>
            {
                try { times.Add(await runner.RunAsync(key, b.Ct).ConfigureAwait(false)); }
                catch (Exception ex) when (ex is not OperationCanceledException) { taskErrors.AddOrUpdate(LatencyHistogram.ErrorKey(ex), 1, (_, v) => v + 1); }
            }));
            peakTasks = Math.Max(peakTasks, ToTarget() - baseline);
        }
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(120)).ConfigureAwait(false); } catch { }
        var afterTasks = await SettleAsync(ToTarget, baseline, b.Ct).ConfigureAwait(false);
        var updated = await output.CountDocumentsAsync(new BsonDocument { { "_id", new BsonDocument("$in", new BsonArray(keys)) }, { "Status", CapData.DoneStatus } }, cancellationToken: b.Ct).ConfigureAwait(false);
        await ResetPartitionAsync(output, co, b.Ct).ConfigureAwait(false);
        if (times.Count != keys.Length) fails.Add($"{times.Count} of {keys.Length} tasks succeeded (errors: {string.Join(", ", taskErrors.Select(kv => $"{kv.Key} {kv.Value}"))})");
        if (runner.PoolOpened != keys.Length) fails.Add($"tasks opened {runner.PoolOpened} pool connections, expected exactly 1 per task ({keys.Length})");
        if (runner.PoolClosed != runner.PoolOpened) fails.Add($"tasks closed {runner.PoolClosed} of {runner.PoolOpened} pool connections");
        if (afterTasks > baseline) fails.Add($"{afterTasks - baseline} connections still open after the tasks (cleanup failed)");
        if (updated != keys.Length) fails.Add($"{updated} of {keys.Length} output documents reached the final state");
        var p = times.Order().ToArray();
        b.Log.Info($"Gate 2/2: {times.Count} of {keys.Length} tasks OK, {runner.PoolOpened} pool connections opened / {runner.PoolClosed} closed, peak {peakTasks} connections to the target (incl. driver monitors), {afterTasks - baseline} left after the tasks" +
                   (p.Length > 0 ? $", task p50 {p[p.Length / 2]:0} ms max {p[^1]:0} ms." : "."));

        var pass = fails.Count == 0;
        var perTask = pass ? await PerTaskConnectionsAsync(runner, ToTarget, keys.Take(10), b.Ct).ConfigureAwait(false) : new Dictionary<string, object?>();
        if (pass) await ResetPartitionAsync(output, co, b.Ct).ConfigureAwait(false);
        var gateResult = new Dictionary<string, object?>
        {
            ["tls"] = tls, ["held"] = heldCount, ["connections"] = connections, ["tasksOk"] = times.Count, ["tasks"] = keys.Length,
            ["poolOpened"] = runner.PoolOpened, ["poolClosed"] = runner.PoolClosed, ["leftAfterHeld"] = afterHeld - baseline, ["leftAfterTasks"] = afterTasks - baseline,
            ["failures"] = string.Join("; ", fails),
        };
        foreach (var kv in perTask) gateResult[kv.Key] = kv.Value;
        if (pass) b.Log.Info($"Gate: one task holds {perTask["perTaskConnMedian"]} connection(s) to the target (median of {perTask["perTaskConnTasks"]} sequential tasks).");
        b.Result("gate", pass ? "PASS" : "FAIL", gateResult);
        if (!pass) b.Log.Fail("GATE FAILED - do not start the main tests; go to stop and teardown. " + string.Join("; ", fails));
        b.Run.Footer(pass ? Verdict.NotReproduced : Verdict.Inconclusive, pass ? "gate passed" : "gate failed");
        return pass ? 0 : 1;
    }

    /// <summary>Waits up to 30 s for the connection count to the target to fall back to the baseline; returns the last count.</summary>
    private static async Task<int> SettleAsync(Func<int> count, int baseline, CancellationToken ct)
    {
        var n = count();
        for (var i = 0; i < 30 && n > baseline; i++) { await Task.Delay(1000, ct).ConfigureAwait(false); n = count(); }
        return n;
    }

    public const string ServerStatusCommand = "admin: { serverStatus: 1 } -> connections.current, mem.resident";

    /// <summary>
    /// Connections ONE task really opens (pool + driver monitoring / RTT), counted from the OS: tasks run one at a time,
    /// ESTABLISHED sockets to the target just before the task's cleanup minus the count before the task.
    /// </summary>
    internal static async Task<Dictionary<string, object?>> PerTaskConnectionsAsync(CapTaskRunner runner, Func<int> count, IEnumerable<int> keys, CancellationToken ct)
    {
        var deltas = new List<int>();
        var errors = 0;
        var opened0 = runner.PoolOpened;
        foreach (var key in keys)
        {
            var baseline = count();
            var during = -1;
            try { await runner.RunAsync(key, ct, () => during = count()).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors++; continue; }
            if (during >= 0) deltas.Add(during - baseline);
            await SettleAsync(count, baseline, ct).ConfigureAwait(false);
        }
        var n = deltas.Count;
        return new Dictionary<string, object?>
        {
            ["perTaskConnTasks"] = n, ["perTaskConnErrors"] = errors,
            ["perTaskConnMin"] = n > 0 ? deltas.Min() : null, ["perTaskConnMax"] = n > 0 ? deltas.Max() : null,
            ["perTaskConnMedian"] = n > 0 ? deltas.Order().ElementAt(n / 2) : null,
            ["perTaskPoolConnAvg"] = n + errors > 0 ? Math.Round((runner.PoolOpened - opened0) / (double)(n + errors), 2) : null,
            ["perTaskConnSource"] = "load VM: ESTABLISHED sockets to the target during one task (tasks run one at a time)",
        };
    }
}
