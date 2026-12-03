using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Servers;
using Repro.Common.Cli;
using Repro.Common.Data;
using Repro.Common.Logging;
using Repro.Common.Probe;

namespace Repro.Bench;

/// <summary>
/// Continuity probe (S / A2): pooled clients doing write + read every interval, plus one new connection per second,
/// while a scale / HA / failover transition happens. Gaps between successes per client = observed downtime.
/// </summary>
public static class Continuity
{
    public const string ProbeColl = "bench_probe";

    /// <summary>Tracks the gap between consecutive successes of one client.</summary>
    public sealed class GapTracker(TimeSpan interval)
    {
        private long _lastOk = Stopwatch.GetTimestamp();
        public double WorstMs { get; private set; }
        public int Over1s { get; private set; }
        public int Over5s { get; private set; }

        /// <summary>Call on every success; returns the gap beyond the normal interval (ms).</summary>
        public double Success(long now)
        {
            var gap = Math.Max(0, Stopwatch.GetElapsedTime(_lastOk, now).TotalMilliseconds - interval.TotalMilliseconds);
            _lastOk = now;
            if (gap > WorstMs) WorstMs = gap;
            if (gap > 1000) Over1s++;
            if (gap > 5000) Over5s++;
            return gap;
        }
    }

    public static async Task<int> ProbeAsync(Args a)
    {
        var transition = a.Str("transition", "unspecified");
        var minutes = a.Int("duration-min", 60);
        var retryWrites = a.Bool("retry-writes", false);
        var clients = a.Int("clients", 4);
        var interval = TimeSpan.FromMilliseconds(a.Int("interval-ms", 100));
        var newConnEvery = TimeSpan.FromMilliseconds(a.Int("newconn-ms", 1000));
        var stopFile = a.Str("stop-file", @"C:\repro-jobs\probe-stop.flag");
        await using var b = await Bench.StartAsync("PROBE", a, [new("transition", transition), new("durationMin", minutes.ToString()), new("retryWrites", retryWrites.ToString()), new("clients", clients.ToString()), new("intervalMs", interval.TotalMilliseconds.ToString())], TimeSpan.FromMinutes(minutes)).ConfigureAwait(false);
        using var c = b.Client(clients * 2, retryWrites: retryWrites);
        var coll = Bench.Coll(c, ProbeColl);
        var seeded = await b.SeededAsync(c).ConfigureAwait(false);
        var raw = new RawProbe(b.Conn, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

        var all = new LatencyHistogram();
        var minuteBox = new LatencyHistogram();
        var newConn = new LatencyHistogram();
        var gaps = Enumerable.Range(0, clients).Select(_ => new GapTracker(interval)).ToArray();
        DateTime? firstError = null, lastError = null;
        var errLock = new object();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
        stop.CancelAfter(TimeSpan.FromMinutes(minutes));
        if (File.Exists(stopFile)) File.Delete(stopFile);
        var start = DateTime.UtcNow;
        var vm = Environment.MachineName.ToLowerInvariant();

        void OnError(Exception ex, string what)
        {
            lock (errLock) { firstError ??= DateTime.UtcNow; lastError = DateTime.UtcNow; }
            b.Log.Event(ReproEvent.FromException($"bench.probe.{what}", ex));
        }

        var loops = Enumerable.Range(0, clients).Select(k => Task.Run(async () =>
        {
            var id = $"probe-{vm}-{k}";
            var tick = Stopwatch.StartNew();
            while (!stop.IsCancellationRequested)
            {
                var t0 = Stopwatch.GetTimestamp();
                try
                {
                    await coll.UpdateOneAsync(new BsonDocument("_id", id), new BsonDocument { { "$inc", new BsonDocument("n", 1L) }, { "$set", new BsonDocument("at", DateTime.UtcNow) } },
                        new UpdateOptions { IsUpsert = true }, stop.Token).ConfigureAwait(false);
                    await coll.Find(new BsonDocument("_id", id)).Limit(1).FirstOrDefaultAsync(stop.Token).ConfigureAwait(false);
                    var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    all.Record(ms);
                    minuteBox.Record(ms);
                    gaps[k].Success(Stopwatch.GetTimestamp());
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex) { all.Error(ex); minuteBox.Error(ex); OnError(ex, "op"); }
                var wait = interval - Stopwatch.GetElapsedTime(t0);
                if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, stop.Token).ConfigureAwait(false); } catch { return; } }
            }
        })).ToList();

        loops.Add(Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var t0 = Stopwatch.GetTimestamp();
                var ep = c.Cluster.Description.Servers.FirstOrDefault(s => s.Type == ServerType.ReplicaSetPrimary)?.EndPoint as DnsEndPoint;
                var r = await raw.RunAsync(Names.Database, Names.Input("aged"), ReqIds.Random(seeded), stop.Token, b.System == "mongo" ? ep : null).ConfigureAwait(false);
                if (r.FailedPhase is null) newConn.Record(Connections.HandshakeMs(r.Timings));
                else if (!stop.IsCancellationRequested) { var e = new ProbeFailedException(r.FailedPhase, r.Error); newConn.Error(e); OnError(e, "newconn"); }
                var wait = newConnEvery - Stopwatch.GetElapsedTime(t0);
                if (wait > TimeSpan.Zero) { try { await Task.Delay(wait, stop.Token).ConfigureAwait(false); } catch { return; } }
            }
        }));

        // Per-minute steps (for the timeline) and the stop file.
        var minute = 0;
        var minuteStart = DateTime.UtcNow;
        var cpu = new CpuMeter();
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(1000, stop.Token).ConfigureAwait(false); } catch { break; }
            if (File.Exists(stopFile)) { b.Log.Info("Probe: stop file found; stopping."); stop.Cancel(); break; }
            if ((DateTime.UtcNow - minuteStart).TotalSeconds >= 60)
            {
                var h = minuteBox;
                minuteBox = new LatencyHistogram();
                b.Step(h.Summarize(minuteStart, DateTime.UtcNow, cpu.Percent()), "continuity", ++minute, clients, more: new Dictionary<string, object?> { ["transition"] = transition, ["retryWrites"] = retryWrites });
                minuteStart = DateTime.UtcNow;
                cpu.Reset();
            }
        }
        try { await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); } catch { }

        var s = all.Summarize(start, DateTime.UtcNow, 0);
        b.Probe(new Dictionary<string, object?>
        {
            ["transition"] = transition, ["retryWrites"] = retryWrites, ["durationSec"] = Math.Round(s.Seconds, 0),
            ["attempts"] = s.Ops + s.Errors, ["errors"] = s.Errors, ["errorsByType"] = s.ErrorsByType,
            ["worstGapMs"] = Bench.R(gaps.Max(g => g.WorstMs)), ["gapsOver1s"] = gaps.Sum(g => g.Over1s), ["gapsOver5s"] = gaps.Sum(g => g.Over5s),
            ["p99Ms"] = Bench.R(s.P99), ["maxMs"] = Bench.R(s.Max),
            ["newConnAttempts"] = newConn.Count + newConn.ErrorCount, ["newConnErrors"] = newConn.ErrorCount,
            ["newConnErrorsByType"] = newConn.Summarize(start, DateTime.UtcNow, 0).ErrorsByType, ["newConnP99Ms"] = Bench.R(newConn.Percentile(99)),
            ["firstErrorUtc"] = firstError?.ToString("o"), ["lastErrorUtc"] = lastError?.ToString("o"),
            ["startUtc"] = start.ToString("o"), ["endUtc"] = DateTime.UtcNow.ToString("o"),
        });
        b.Run.Footer(Verdict.NotReproduced, $"probe {transition}: worst gap {gaps.Max(g => g.WorstMs):0} ms, errors {s.Errors}");
        return 0;
    }
}
