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

    /// <summary>KST wall-clock deadline (window-aware runs); null = none.</summary>
    public DateTime? DeadlineUtc { get; private set; }
    public string DeadlineText { get; private set; } = "none";
    private string _deadlineParam = "none";
    public bool DeadlineHit => DeadlineUtc is { } d && DateTime.UtcNow >= d.AddSeconds(-1);

    /// <summary>
    /// Stops the run (cancels Ct) at the next HH:mm KST (default 23:30, "none" = no deadline), so a whole test
    /// fits one daytime window. Warns if the planned duration does not fit.
    /// </summary>
    public void ApplyDeadline(string deadlineKst, TimeSpan? planned = null)
    {
        if (string.IsNullOrWhiteSpace(deadlineKst) || deadlineKst.Equals("none", StringComparison.OrdinalIgnoreCase)) return;
        var t = TimeSpan.ParseExact(deadlineKst, @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture);
        var nowKst = Kst.Now;
        var dKst = nowKst.Date + t;
        if (dKst <= nowKst) dKst = dKst.AddDays(1);
        DeadlineUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(dKst, DateTimeKind.Unspecified), Kst.Zone);
        DeadlineText = $"{dKst:yyyy-MM-dd HH:mm} KST";
        _deadlineParam = $"{dKst:yyyy-MM-ddTHH:mm}";
        Cts.CancelAfter(DeadlineUtc.Value - DateTime.UtcNow);
        if (planned is { } p && DateTime.UtcNow + p > DeadlineUtc)
            Log.Warn($"Planned duration {p:hh\\:mm} does not fit before the deadline {DeadlineText}; the run will be cut at the deadline.");
    }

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
            new("deadlineKst", _deadlineParam),
        };
        Log.Info(HumanFormat.Header(Ctx.Test, Ctx.RunId, Ctx.Profile, target, p.DistinctBy(kv => kv.Key)));
        Log.Info($"Clock offset vs time.windows.com at run start: {(offset is null ? "n/a" : offset.Value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture))} s.");
        Log.Event(new ReproEvent { Phase = "run.start", Ok = true, Extra = p.DistinctBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => (object?)kv.Value) });
    }

    public void Footer(Verdict verdict, string reason)
    {
        if (_footerWritten) return;
        _footerWritten = true;
        if (DeadlineHit) reason += $"; stopped at deadline {DeadlineText}";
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
