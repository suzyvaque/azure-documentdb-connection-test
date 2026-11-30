using System.Diagnostics;
using Repro.Common.Logging;
using Repro.Common.Net;

namespace Repro.Common;

/// <summary>
/// Run scaffolding shared by all CLIs: context + logger + RUNNING marker + Ctrl+C + header/footer.
/// Header params always include region, loadVmCount and the clock offset taken at run start.
/// </summary>
public sealed class ReproRun : IAsyncDisposable
{
    public RunContext Ctx { get; }
    public ReproLog Log { get; }
    public CancellationTokenSource Cts { get; } = new();
    public CancellationToken Ct => Cts.Token;
    public Stopwatch Elapsed { get; } = Stopwatch.StartNew();

    public long Attempts;
    public long Ok;
    public long Fail;

    private readonly RunningMarker _marker;
    private bool _footerWritten;

    public ReproRun(string test, string profile, string? logRoot = null, string? runId = null)
    {
        Ctx = RunContext.Create(test, profile, logRoot, runId);
        Log = new ReproLog(Ctx);
        _marker = new RunningMarker(Ctx.LogRoot, Ctx.RunId);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (!Cts.IsCancellationRequested) { Log.Warn("Ctrl+C received; stopping after in-flight work."); Cts.Cancel(); }
        };
    }

    /// <summary>Writes the START header (plus clock offset line). Call before the test path starts.</summary>
    public async Task HeaderAsync(string target, IEnumerable<KeyValuePair<string, string>> parameters, int loadVmCount)
    {
        var region = await HostStats.RegionAsync().ConfigureAwait(false);
        var offset = HostStats.ClockOffsetSeconds();
        var p = new List<KeyValuePair<string, string>>(parameters)
        {
            new("region", string.IsNullOrEmpty(region) ? "unknown" : region),
            new("loadVmCount", loadVmCount.ToString()),
            new("clockOffsetS", offset?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"),
        };
        Log.Info(HumanFormat.Header(Ctx.Test, Ctx.RunId, Ctx.Profile, target, p.DistinctBy(kv => kv.Key)));
        Log.Info($"Clock offset vs time.windows.com at run start: {(offset is null ? "n/a" : offset.Value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture))} s.");
        Log.Event(new ReproEvent { Phase = "run.start", Ok = true, Extra = p.DistinctBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => (object?)kv.Value) });
    }

    public void Footer(Verdict verdict, string reason)
    {
        if (_footerWritten) return;
        _footerWritten = true;
        Log.Event(new ReproEvent { Phase = "run.end", Ok = verdict != Verdict.Inconclusive, Message = $"{HumanFormat.VerdictText(verdict)}: {reason}",
            Extra = new Dictionary<string, object?> { ["attempts"] = Attempts, ["ok"] = Ok, ["fail"] = Fail, ["droppedLogs"] = Log.Dropped } });
        Log.Human(Level.RESULT, HumanFormat.Footer(Ctx.Test, Elapsed.Elapsed, Attempts, Ok, Fail, Log.Dropped, verdict, reason));
    }

    public async ValueTask DisposeAsync()
    {
        if (!_footerWritten) Footer(Verdict.Inconclusive, "run ended without a verdict");
        await Log.DisposeAsync().ConfigureAwait(false);
        _marker.Dispose();
        Cts.Dispose();
    }
}
