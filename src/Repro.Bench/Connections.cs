using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using Repro.Common.Cli;
using Repro.Common.Data;
using Repro.Common.Logging;
using Repro.Common.Probe;

namespace Repro.Bench;

/// <summary>H1-H4: connection metrics (one connection per task is the HPC pattern).</summary>
public static class Connections
{
    private static readonly string[] PhaseNames = ["DNS", "TCP", "TLS", "hello", "SASL", "first query"];

    private static double?[] PhasesOf(PhaseTimings t) => [t.DnsMs, t.TcpMs, t.TlsMs, t.HelloMs, t.SaslMs, t.FirstQueryMs];

    /// <summary>TCP + TLS + hello + SASL: the server-facing handshake.</summary>
    public static double HandshakeMs(PhaseTimings t) => (t.TcpMs ?? 0) + (t.TlsMs ?? 0) + (t.HelloMs ?? 0) + (t.SaslMs ?? 0);

    private static Dictionary<string, object?> PhaseDict(Dictionary<string, LatencyHistogram> ph) =>
        ph.ToDictionary(kv => kv.Key, kv => (object?)new Dictionary<string, object?>
        {
            ["p50Ms"] = Bench.R(kv.Value.Percentile(50)), ["p99Ms"] = Bench.R(kv.Value.Percentile(99)), ["p999Ms"] = Bench.R(kv.Value.Percentile(99.9)),
        });

    private static async Task<string> RandomReqIdAsync(Bench b)
    {
        using var c = b.Client(2);
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        return ReqIds.Random(seeded);
    }

    // ------------------------------------------------------------------ H1
    public static async Task<int> H1Async(Args a)
    {
        var n = a.Int("count", 200);
        var every = TimeSpan.FromMilliseconds(a.Int("interval-ms", 500));
        await using var b = await Bench.StartAsync("H1", a, [new("count", n.ToString()), new("intervalMs", every.TotalMilliseconds.ToString())]).ConfigureAwait(false);
        var reqId = await RandomReqIdAsync(b).ConfigureAwait(false);
        var probe = new RawProbe(b.Conn);
        var total = new LatencyHistogram();
        var phases = PhaseNames.ToDictionary(p => p, _ => new LatencyHistogram());
        var cpu = new CpuMeter();
        var start = DateTime.UtcNow;
        for (var i = 0; i < n && !b.Ct.IsCancellationRequested; i++)
        {
            var tick = Stopwatch.StartNew();
            var r = await probe.RunAsync(Names.Database, Names.Input("aged"), reqId, b.Ct).ConfigureAwait(false);
            b.Run.Attempts++;
            if (r.FailedPhase is null)
            {
                b.Run.Ok++;
                total.Record(r.Timings.TotalMs ?? 0);
                var v = PhasesOf(r.Timings);
                for (var p = 0; p < PhaseNames.Length; p++) if (v[p] is { } ms) phases[PhaseNames[p]].Record(ms);
            }
            else
            {
                b.Run.Fail++;
                total.Error($"{r.FailedPhase}:{r.Error?.GetType().Name}");
                b.Log.Event(ReproEvent.FromException("bench.h1", r.Error ?? new Exception(r.FailedPhase), r.Timings.TotalMs, step: r.FailedPhase));
            }
            var wait = every - tick.Elapsed;
            if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, b.Ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
        var s = total.Summarize(start, DateTime.UtcNow, cpu.Percent());
        b.Step(s, "newconn-serial", 1, 1, phases: PhaseDict(phases));
        b.Run.Footer(Verdict.NotReproduced, $"{s.Ops} probes, {s.Errors} failures");
        return 0;
    }

    // ------------------------------------------------------------------ H2
    public static async Task<int> H2Async(Args a)
    {
        var rates = a.Ints("rates", "100,300,600,1200,2400");
        var stepSec = a.Int("step-sec", 120);
        var pauseSec = a.Int("pause-sec", 30);
        var vms = Math.Max(1, a.Int("load-vm-count", Math.Max(1, Bench.EnvInt("REPRO_LOAD_VM_COUNT"))));
        var maxInFlight = a.Int("max-in-flight", 16000);
        var minVmsHigh = a.Int("min-vms-from-1200", 2);
        var abortive = a.Bool("abortive-close", true);
        var dnsOnce = a.Bool("dns-once", true);
        await using var b = await Bench.StartAsync("H2", a, [new("ratesTotal", string.Join(",", rates)), new("stepSec", stepSec.ToString()), new("loadVmCount", vms.ToString()), new("abortiveClose", abortive.ToString()), new("dnsOnce", dnsOnce.ToString())]).ConfigureAwait(false);
        var reqId = await RandomReqIdAsync(b).ConfigureAwait(false);
        var probe = new RawProbe(b.Conn) { AbortiveClose = abortive, CacheAddresses = dnsOnce };
        // Drivers resolve SRV once; per-probe uncached SRV lookups made DocumentDB DNS-bound (~170/s) on day 1.
        DnsEndPoint? ep = dnsOnce ? await probe.ResolveEndpointAsync(b.Ct).ConfigureAwait(false) : null;
        for (var i = 0; i < rates.Length && !b.Ct.IsCancellationRequested; i++)
        {
            if (rates[i] >= 1200 && vms < minVmsHigh)
            {
                b.Log.Warn($"H2: skipping {rates[i]}/s and above: needs at least {minVmsHigh} load VMs (running on {vms}); one VM is the client limit there.");
                break;
            }
            var perVm = rates[i] / (double)vms;
            var phases = PhaseNames.ToDictionary(p => p, _ => new LatencyHistogram());
            var s = await Ramp.OpenLoopAsync(b, perVm, TimeSpan.FromSeconds(stepSec), maxInFlight, async ct =>
            {
                var r = await probe.RunAsync(Names.Database, Names.Input("aged"), reqId, ct, ep).ConfigureAwait(false);
                if (r.FailedPhase is not null) throw new ProbeFailedException(r.FailedPhase, r.Error);
                var v = PhasesOf(r.Timings);
                for (var p = 0; p < PhaseNames.Length; p++) if (v[p] is { } ms) phases[PhaseNames[p]].Record(ms);
                return HandshakeMs(r.Timings);
            }).ConfigureAwait(false);
            var total = s.Ops + s.Errors;
            var skipped = s.ErrorsByType.TryGetValue("skipped:maxInFlight", out var sk) ? sk : 0;
            var clientErrors = s.ErrorsByType.Where(kv => ClientSide(kv.Key)).Sum(kv => kv.Value);
            // Skips alone don't mean client-bound: they also happen when the SERVER handshake slows down (in-flight cap fills).
            // Client-bound = client-side errors, slow client DNS, or skips while the server-facing phases stayed fast.
            double P50(string ph) => phases.TryGetValue(ph, out var h) && h.Count > 0 ? h.Percentile(50) : 0;
            var serverSlow = P50("TCP") + P50("TLS") + P50("hello") + P50("SASL") > 1000;
            var dnsSlow = P50("DNS") > 100;
            var clientBound = total > 0 && (clientErrors > 0 || dnsSlow || ((double)skipped / total > 0.01 && !serverSlow));
            b.Step(s, "newconn-rate", i + 1, maxInFlight, targetRate: perVm, phases: PhaseDict(phases),
                more: new Dictionary<string, object?>
                {
                    ["targetRateTotal"] = rates[i], ["achievedPerSec"] = Math.Round(s.Ops / s.Seconds, 1), ["dnsOnce"] = dnsOnce, ["abortiveClose"] = abortive,
                    ["skippedPct"] = total > 0 ? Math.Round(100.0 * skipped / total, 2) : 0, ["clientErrors"] = clientErrors, ["clientBound"] = clientBound, ["serverHandshakeSlow"] = serverSlow, ["clientDnsSlow"] = dnsSlow,
                });
            var achieved = s.Ops / s.Seconds;
            if (achieved < perVm * 0.9 || (total > 0 && (double)s.Errors / total > 0.05))
            {
                b.Log.Info($"H2: stops after {rates[i]}/s total: achieved {achieved:0.0}/s of {perVm:0.0}/s on this VM, errors {s.Errors}{(clientBound ? " - CLIENT-BOUND (client errors, slow client DNS, or skips with fast server phases): not a server limit" : serverSlow ? " - SERVER-BOUND (server handshake phases p50 > 1 s)" : "")}.");
                break;
            }
            if (i < rates.Length - 1) { try { await Task.Delay(TimeSpan.FromSeconds(pauseSec), b.Ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; } }
        }
        b.Run.Footer(Verdict.NotReproduced, "H2 done");
        return 0;
    }

    // ------------------------------------------------------------------ H3
    /// <summary>Error keys caused by the client harness, not the server (report splits on the same rule).</summary>
    public static bool ClientSide(string key) =>
        key.StartsWith("skipped:", StringComparison.Ordinal) || key.Contains("MongoWaitQueueFullException", StringComparison.Ordinal)
        || key.Contains("SocketException:AddressAlreadyInUse", StringComparison.Ordinal) || key.Contains("SocketException:NoBufferSpaceAvailable", StringComparison.Ordinal)
        || key.Contains("TimeoutException:checkout", StringComparison.Ordinal) || key.StartsWith("DNS:", StringComparison.Ordinal);

    public static async Task<int> H3Async(Args a)
    {
        var stepTotal = a.Int("step", 2000);
        var maxTotal = a.Int("max", 20000);
        var holdSec = a.Int("hold-sec", 60);
        var openRate = a.Int("open-rate", 200);
        var vms = Math.Max(1, a.Int("load-vm-count", Math.Max(1, Bench.EnvInt("REPRO_LOAD_VM_COUNT"))));
        await using var b = await Bench.StartAsync("H3", a, [new("stepTotal", stepTotal.ToString()), new("maxTotal", maxTotal.ToString()), new("loadVmCount", vms.ToString())]).ConfigureAwait(false);
        var reqId = await RandomReqIdAsync(b).ConfigureAwait(false);
        var probe = new RawProbe(b.Conn) { AbortiveClose = true, CacheAddresses = true }; var ep = await probe.ResolveEndpointAsync(b.Ct).ConfigureAwait(false); // SRV once, like a driver
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new ConcurrentDictionary<long, Stream>();
        long holdNo = 0;
        using var admin = b.Client(2);
        try
        {
            for (var target = stepTotal; target <= maxTotal && !b.Ct.IsCancellationRequested; target += stepTotal)
            {
                var perVm = target / vms;
                var toOpen = perVm - held.Count;
                var opens = new LatencyHistogram();
                var start = DateTime.UtcNow;
                var cpu = new CpuMeter();
                var tasks = new List<Task>();
                var gate = new SemaphoreSlim(500);
                var sw = Stopwatch.StartNew();
                for (var k = 0; k < toOpen && !b.Ct.IsCancellationRequested; k++)
                {
                    var due = TimeSpan.FromSeconds(k / (double)openRate) - sw.Elapsed;
                    if (due > TimeSpan.Zero) await Task.Delay(due, b.Ct).ConfigureAwait(false);
                    await gate.WaitAsync(b.Ct).ConfigureAwait(false);
                    var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    tasks.Add(Task.Run(async () =>
                    {
                        var id = Interlocked.Increment(ref holdNo);
                        var openSw = Stopwatch.StartNew();
                        var r = await probe.RunAsync(Names.Database, Names.Input("aged"), reqId, b.Ct, ep, hold: async (stream, ct) =>
                        {
                            held[id] = stream;
                            opens.Record(openSw.Elapsed.TotalMilliseconds);
                            opened.TrySetResult();
                            await release.Task.WaitAsync(ct).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                        held.TryRemove(id, out _);
                        if (!opened.Task.IsCompleted)
                        {
                            if (r.FailedPhase is null) opens.Error("closedEarly");
                            else opens.Error($"{r.FailedPhase}:{r.Error?.GetType().Name}");
                            opened.TrySetResult();
                        }
                        else if (r.FailedPhase is not null && !release.Task.IsCompleted) b.Log.Event(ReproEvent.FromException("bench.h3.dropped", r.Error ?? new Exception("dropped")));
                    }));
                    _ = opened.Task.ContinueWith(_ => gate.Release(), TaskScheduler.Default);
                    _ = tasks[^1].ContinueWith(_ => { if (!opened.Task.IsCompleted) gate.Release(); }, TaskScheduler.Default);
                }
                // Wait for this step's opens, then hold.
                var waitUntil = DateTime.UtcNow.AddSeconds(60);
                while (held.Count < perVm && DateTime.UtcNow < waitUntil && !b.Ct.IsCancellationRequested) await Task.Delay(500, b.Ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(holdSec), b.Ct).ConfigureAwait(false);
                var ping = await PingSampleAsync(held.Values.ToArray(), 100, b.Ct).ConfigureAwait(false);
                var server = await ServerStatusAsync(admin, b.Ct).ConfigureAwait(false);
                var s = opens.Summarize(start, DateTime.UtcNow, cpu.Percent());
                var h3ClientErrors = s.ErrorsByType.Where(kv => ClientSide(kv.Key) || kv.Key.Contains("AddressAlreadyInUse", StringComparison.Ordinal)).Sum(kv => kv.Value);
                var more = new Dictionary<string, object?>
                {
                    ["heldTarget"] = perVm, ["heldNow"] = held.Count, ["heldTargetTotal"] = target, ["pingOk"] = ping.Ok, ["pingFailed"] = ping.Failed,
                    ["serverConnections"] = server.Connections, ["serverResidentMb"] = server.ResidentMb, ["serverStatus"] = server.Note,
                    ["clientErrors"] = h3ClientErrors, ["clientBound"] = h3ClientErrors > 0,
                };
                b.Step(s with { Ops = held.Count }, "held", target / stepTotal, held.Count, more: more);
                var failRate = toOpen > 0 ? (double)s.Errors / toOpen : 0;
                if (failRate > 0.05 || held.Count < perVm * 0.95)
                {
                    b.Log.Info($"H3: stops at {target} total held: {held.Count} of {perVm} held on this VM, open failures {s.Errors}.");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { }
        finally
        {
            release.TrySetResult();
            await Task.Delay(2000).ConfigureAwait(false);
        }
        b.Run.Footer(Verdict.NotReproduced, "H3 done");
        return 0;
    }

    private static async Task<(int Ok, int Failed)> PingSampleAsync(Stream[] streams, int sample, CancellationToken ct)
    {
        var pick = streams.OrderBy(_ => Random.Shared.Next()).Take(sample).ToArray();
        var ok = 0;
        var failed = 0;
        await Parallel.ForEachAsync(pick, new ParallelOptions { MaxDegreeOfParallelism = 20, CancellationToken = ct }, async (s, t) =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(t);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var r = await OpMsg.RoundTripAsync(s, new BsonDocument { { "ping", 1 }, { "$db", "admin" } }, cts.Token).ConfigureAwait(false);
                if (r.GetValue("ok", 0).ToDouble() == 1) Interlocked.Increment(ref ok); else Interlocked.Increment(ref failed);
            }
            catch { Interlocked.Increment(ref failed); }
        }).ConfigureAwait(false);
        return (ok, failed);
    }

    /// <summary>serverStatus connections.current / mem.resident; DocumentDB may not expose them (Note says why).</summary>
    public static async Task<(long? Connections, long? ResidentMb, string Note)> ServerStatusAsync(IMongoClient c, CancellationToken ct)
    {
        try
        {
            var r = await c.GetDatabase("admin").RunCommandAsync<BsonDocument>(new BsonDocument("serverStatus", 1), cancellationToken: ct).ConfigureAwait(false);
            long? conns = r.TryGetValue("connections", out var cv) && cv.IsBsonDocument && cv.AsBsonDocument.TryGetValue("current", out var cur) ? cur.ToInt64() : null;
            long? res = r.TryGetValue("mem", out var mv) && mv.IsBsonDocument && mv.AsBsonDocument.TryGetValue("resident", out var rs) ? rs.ToInt64() : null;
            return (conns, res, conns is null ? "serverStatus has no connections section" : "ok");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, null, $"serverStatus failed: {LatencyHistogram.ErrorKey(ex)}");
        }
    }

    // ------------------------------------------------------------------ H4
    public static async Task<int> H4Async(Args a)
    {
        var idleMin = a.Int("idle-min", 30);
        var clients = a.Int("clients", 176);
        await using var b = await Bench.StartAsync("H4", a, [new("idleMin", idleMin.ToString()), new("clients", clients.ToString())], TimeSpan.FromMinutes(idleMin + 5)).ConfigureAwait(false);
        using var c = b.Client(clients);
        var coll = Bench.Coll(c, Names.Input("aged"));
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);

        async Task<StepSummary> BurstAsync()
        {
            var h = new LatencyHistogram();
            var cpu = new CpuMeter();
            var start = DateTime.UtcNow;
            await Parallel.ForEachAsync(Enumerable.Range(0, clients), new ParallelOptions { MaxDegreeOfParallelism = clients, CancellationToken = b.Ct }, async (_, ct) =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    await coll.Find(new BsonDocument("ReqId", ReqIds.Random(seeded))).Project(new BsonDocument { { "_id", 0 }, { "ReqId", 1 } }).Limit(1).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                    h.Record(sw.Elapsed.TotalMilliseconds);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { h.Error(ex); }
            }).ConfigureAwait(false);
            return h.Summarize(start, DateTime.UtcNow, cpu.Percent());
        }

        var warm = await BurstAsync().ConfigureAwait(false);
        b.Step(warm, "burst-warm", 1, clients);
        b.Log.Info($"H4: pool warmed with {clients} concurrent reads; idling {idleMin} min (driver max idle {b.Settings(1).MaxConnectionIdleTime.TotalSeconds:0} s, so the pool is expected to be empty).");
        await Task.Delay(TimeSpan.FromMinutes(idleMin), b.Ct).ConfigureAwait(false);
        var cold = await BurstAsync().ConfigureAwait(false);
        b.Step(cold, "burst-after-idle", 2, clients, more: new Dictionary<string, object?> { ["idleMin"] = idleMin });
        var again = await BurstAsync().ConfigureAwait(false);
        b.Step(again, "burst-again", 3, clients);
        b.Run.Footer(Verdict.NotReproduced, $"after {idleMin} min idle: p99 {cold.P99:0.0} ms, errors {cold.Errors}");
        return 0;
    }
}

/// <summary>A raw probe failed; ErrorKey becomes "{phase}:{inner type}".</summary>
public sealed class ProbeFailedException(string phase, Exception? inner) : Exception($"{phase} failed", inner)
{
    public string FailedPhase { get; } = phase;
}