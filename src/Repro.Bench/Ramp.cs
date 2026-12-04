using System.Collections.Concurrent;
using System.Diagnostics;

namespace Repro.Bench;

public static class Ramp
{
    private sealed class Box { public volatile LatencyHistogram H = new(); }

    /// <summary>Why a ramp stops before its last level (null = continue).</summary>
    public static string? StopReason(int stepIndex, StepSummary s, double bestOpsPerSec, double firstP99)
    {
        var total = s.Ops + s.Errors;
        if (total > 0 && (double)s.Errors / total > 0.05) return $"error rate {(double)s.Errors / total:P1} > 5 %";
        if (stepIndex > 0 && s.OpsPerSec < bestOpsPerSec * 1.05) return $"throughput gain < 5 % ({s.OpsPerSec:0.0} vs best {bestOpsPerSec:0.0} ops/s)";
        if (stepIndex > 0 && firstP99 > 0 && s.P99 > 10 * firstP99) return $"p99 {s.P99:0.0} ms > 10x step-1 p99 {firstP99:0.0} ms";
        return null;
    }

    /// <summary>
    /// Closed-loop ramp: <paramref name="levels"/> = operations kept in flight. Workers persist across levels (only added).
    /// Each level: settle (discarded), then a measured step. Stops early by <see cref="StopReason"/> unless disabled.
    /// </summary>
    public static async Task<List<(int Level, StepSummary S)>> ClosedLoopAsync(Bench b, string variant, IReadOnlyList<int> levels, TimeSpan step,
        TimeSpan settle, Func<int, CancellationToken, Task> op, bool stopRule = true, Func<int, StepSummary, IDictionary<string, object?>?>? more = null, TimeSpan? warmup = null, Func<Task>? beforeEachStep = null)
    {
        var results = new List<(int, StepSummary)>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(b.Ct);
        var box = new Box();
        var workers = new List<Task>();
        var cpu = new CpuMeter();
        double best = 0, firstP99 = 0;

        try
        {
            for (var i = 0; i < levels.Count; i++)
            {
                while (workers.Count < levels[i])
                {
                    var w = workers.Count;
                    workers.Add(Task.Run(() => WorkerAsync(w)));
                }
                if (beforeEachStep is not null) await beforeEachStep().ConfigureAwait(false);
                box.H = new LatencyHistogram();
                await Task.Delay(i == 0 && warmup is { } wu ? wu : settle, b.Ct).ConfigureAwait(false);
                var h = new LatencyHistogram();
                box.H = h;
                cpu.Reset();
                var start = DateTime.UtcNow;
                await Task.Delay(step, b.Ct).ConfigureAwait(false);
                var s = h.Summarize(start, DateTime.UtcNow, cpu.Percent());
                b.Step(s, variant, i + 1, levels[i], more: more?.Invoke(levels[i], s));
                results.Add((levels[i], s));
                if (i == 0) firstP99 = s.P99;
                var why = stopRule ? StopReason(i, s, best, firstP99) : null;
                best = Math.Max(best, s.OpsPerSec);
                if (why is not null)
                {
                    b.Log.Info($"{b.Id} {variant}: ramp stops after {levels[i]} in flight: {why}.");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { b.Log.Warn($"{b.Id} {variant}: ramp cut by the deadline / Ctrl+C."); }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(workers).WaitAsync(TimeSpan.FromMinutes(3)).ConfigureAwait(false); } catch { }
        }
        return results;

        async Task WorkerAsync(int w)
        {
            while (!stop.IsCancellationRequested)
            {
                var h = box.H;
                var t0 = Stopwatch.GetTimestamp();
                try
                {
                    await op(w, stop.Token).ConfigureAwait(false);
                    h.Record(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    h.Error(ex);
                    try { await Task.Delay(50, stop.Token).ConfigureAwait(false); } catch { return; }
                }
            }
        }
    }

    /// <summary>
    /// Open-loop step: starts <paramref name="op"/> at <paramref name="rate"/> per second for <paramref name="duration"/> with at most
    /// <paramref name="maxInFlight"/> running. op returns the latency to record (ms); exceptions are errors. Starts that would exceed
    /// maxInFlight are skipped and counted in errorsByType["skipped:maxInFlight"] (the target rate was not reached).
    /// </summary>
    public static async Task<StepSummary> OpenLoopAsync(Bench b, double rate, TimeSpan duration, int maxInFlight, Func<CancellationToken, Task<double>> op,
        LatencyHistogram? into = null, TimeSpan? drain = null)
    {
        var h = into ?? new LatencyHistogram();
        var running = new ConcurrentDictionary<long, Task>();
        long started = 0, inFlight = 0, seq = 0;
        var cpu = new CpuMeter();
        var start = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
        try
        {
            while (sw.Elapsed < duration && await timer.WaitForNextTickAsync(b.Ct).ConfigureAwait(false))
            {
                var due = (long)(rate * Math.Min(sw.Elapsed.TotalSeconds, duration.TotalSeconds));
                while (started < due)
                {
                    started++;
                    if (Interlocked.Read(ref inFlight) >= maxInFlight) { h.Error("skipped:maxInFlight"); continue; }
                    Interlocked.Increment(ref inFlight);
                    var id = Interlocked.Increment(ref seq);
                    running[id] = Task.Run(async () =>
                    {
                        try { h.Record(await op(b.Ct).ConfigureAwait(false)); }
                        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { }
                        catch (Exception ex) { h.Error(ex); }
                        finally { Interlocked.Decrement(ref inFlight); running.TryRemove(id, out _); }
                    });
                }
            }
        }
        catch (OperationCanceledException) when (b.Ct.IsCancellationRequested) { }
        var end = DateTime.UtcNow;
        var cpuPct = cpu.Percent();
        try { await Task.WhenAll(running.Values.ToArray()).WaitAsync(drain ?? TimeSpan.FromSeconds(60)).ConfigureAwait(false); } catch { }
        return h.Summarize(start, end, cpuPct);
    }
}
