namespace Repro.Common;

/// <summary>Identity of one test run: runId = {test}-{yyyyMMdd-HHmm}-{shortGuid} (KST time).</summary>
public sealed class RunContext
{
    public required string RunId { get; init; }
    public required string Test { get; init; }
    public required string Vm { get; init; }
    public required string Profile { get; init; }
    public required string LogRoot { get; init; }
    public DateTime StartUtc { get; init; } = DateTime.UtcNow;

    public string RunDir => Path.Combine(LogRoot, RunId);

    public static string NewRunId(string test, DateTime utcNow, Guid? guid = null)
    {
        var shortGuid = (guid ?? Guid.NewGuid()).ToString("N")[..8];
        return $"{test}-{Kst.FromUtc(utcNow):yyyyMMdd-HHmm}-{shortGuid}";
    }

    public static RunContext Create(string test, string profile, string? logRoot = null, string? runId = null)
    {
        var now = DateTime.UtcNow;
        return new RunContext
        {
            RunId = runId ?? NewRunId(test, now),
            Test = test,
            Vm = Environment.MachineName.ToLowerInvariant(),
            Profile = profile,
            LogRoot = logRoot
                ?? Environment.GetEnvironmentVariable("REPRO_LOG_ROOT")
                ?? (OperatingSystem.IsWindows() && Directory.Exists(@"L:\") ? @"L:\repro-logs" : Path.Combine(Path.GetTempPath(), "repro-logs")),
            StartUtc = now,
        };
    }

    /// <summary>{test}-{vm}-{yyyyMMdd-HHmm} (KST), without extension.</summary>
    public string FileStem => $"{Test}-{Vm}-{Kst.FromUtc(StartUtc):yyyyMMdd-HHmm}";
}
