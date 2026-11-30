using System.Globalization;

namespace Repro.Common.Logging;

/// <summary>Exact human-log templates from README section 7.3. Pure functions (unit-tested).</summary>
public static class HumanFormat
{
    public const string DriverVersion = "3.11.1";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Ms(double? ms) => ms is null ? "-" : ms.Value.ToString("0.0", Inv);
    public static string Num(double v, string fmt = "0.##") => v.ToString(fmt, Inv);

    /// <summary>{HH:mm:ss.fff KST} [{test}] [{vm}] [{level}] {sentence}</summary>
    public static string Line(DateTime utc, string test, string vm, Level level, string sentence) =>
        $"{Kst.FromUtc(utc).ToString("HH:mm:ss.fff", Inv)} KST [{test}] [{vm}] [{level}] {sentence}";

    public static string Header(string test, string runId, string profile, string target, IEnumerable<KeyValuePair<string, string>> parameters) =>
        $"=== {test} START runId={runId} profile={profile} driver={DriverVersion} target={target} params={string.Join(",", parameters.Select(kv => $"{kv.Key}={kv.Value}"))} ===";

    public static string Footer(string test, TimeSpan duration, long attempts, long ok, long fail, long droppedLogs, Verdict verdict, string reason) =>
        $"=== {test} END duration={(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00} attempts={attempts} ok={ok} fail={fail} droppedLogs={droppedLogs} VERDICT={VerdictText(verdict)} ({reason}) ===";

    public static string VerdictText(Verdict v) => v switch
    {
        Verdict.Reproduced => "REPRODUCED",
        Verdict.NotReproduced => "NOT REPRODUCED",
        _ => "INCONCLUSIVE",
    };

    // ---------------- T0 ----------------
    public static string T0Probe(long n, PhaseTimings t, string outcome) =>
        $"Probe #{n}: DNS {Ms(t.DnsMs)} ms, TCP {Ms(t.TcpMs)} ms, TLS {Ms(t.TlsMs)} ms, hello {Ms(t.HelloMs)} ms, SASL {Ms(t.SaslMs)} ms, first query {Ms(t.FirstQueryMs)} ms, total {Ms(t.TotalMs)} ms - {outcome}";

    public static string T0OutcomeOk => "OK";
    public static string T0OutcomeSlow => "SLOW (> 3x baseline p50)";
    public static string T0OutcomeFailed(string phase, string exType) => $"FAILED at {phase}: {exType}";

    public static string T0Window(int probes, double p50, double p99, double max, string maxPhase, int failures) =>
        $"Last 15 min: {probes} probes, p50 {Ms(p50)} ms, p99 {Ms(p99)} ms, max {Ms(max)} ms (phase {maxPhase}), failures {failures}";

    // ---------------- T1 ----------------
    public static string T1Connected(string connId, DateTime utc, double firstQueryMs, int idleMin) =>
        $"Connected conn#{connId} at {Kst.FromUtc(utc).ToString("HH:mm:ss", Inv)}. First query OK in {Ms(firstQueryMs)} ms. Now idling for {idleMin} min.";

    public static string T1AfterOk(int idleMin, string connId, double ms) =>
        $"After {idleMin} min idle, FindOne on conn#{connId}: OK in {Ms(ms)} ms";

    public static string T1AfterFailed(int idleMin, string connId, double ms, string exType, string innerExType) =>
        $"After {idleMin} min idle, FindOne on conn#{connId}: FAILED after {Ms(ms)} ms with {exType}/{innerExType}";

    public static string T1AfterReconnected(int idleMin, string connId, string newConnId) =>
        $"After {idleMin} min idle, FindOne on conn#{connId}: reconnected transparently (new conn#{newConnId})";

    public static string T1Summary(string failStart, string profile, string otherMax) =>
        $"Idle threshold: failures start at {failStart} min with profile {profile} (no failures up to {otherMax} min with the other profile).";

    // ---------------- T2 ----------------
    public static string T2Minute(long done, long delta, long liveClients, int established, int timeWait, int closeWait,
        int ephemeralInUse, int ephemeralMax, int handles, int threads, long errorsLastMin) =>
        $"Tasks done {done} (+{delta}/min), live MongoClients {liveClients}, ESTABLISHED {established}, TIME_WAIT {timeWait}, CLOSE_WAIT {closeWait}, " +
        $"ephemeral ports {ephemeralInUse}/{ephemeralMax} ({Pct(ephemeralInUse, ephemeralMax)}%), handles {handles}, threads {threads}, errors last min {errorsLastMin}";

    public static string T2FirstFailure(DateTime utc, TimeSpan elapsed, string exType, string innerExType, string phase, int portPct, int established) =>
        $"FIRST FAILURE at {Kst.FromUtc(utc).ToString("HH:mm:ss", Inv)} after {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}: {exType}/{innerExType} in phase {phase}; ports {portPct}%, ESTABLISHED {established}";

    public static int Pct(long part, long whole) => whole <= 0 ? 0 : (int)Math.Round(100.0 * part / whole);

    // ---------------- T3 ----------------
    public static string T3Checkpoint(int k, long cumulativeOps, CollSize aged, BurstStats agedStats, BurstStats freshStats) =>
        $"Checkpoint {k}: cumulative ops {cumulativeOps}. aged: size {Gb(aged.SizeBytes)} GB, storage {Gb(aged.StorageBytes)} GB, index {Gb(aged.IndexBytes)} GB, " +
        $"FindOne p50 {Ms(agedStats.P50)} ms p99 {Ms(agedStats.P99)} ms, 408 {agedStats.Count408}, exceptions {agedStats.Exceptions}. " +
        $"fresh: FindOne p50 {Ms(freshStats.P50)} ms p99 {Ms(freshStats.P99)} ms, 408 {freshStats.Count408}, exceptions {freshStats.Exceptions}. " +
        $"aged/fresh p99 ratio {Ratio(agedStats.P99, freshStats.P99)}.";

    public static string Gb(double bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.00", Inv);
    public static string Ratio(double a, double b) => b <= 0 ? "n/a" : (a / b).ToString("0.00", Inv);

    // ---------------- T4 ----------------
    public static string T4Start(double idleHours, int targetRate, int tasks, int vms, string collection) =>
        $"Idle {Num(idleHours)} h done. Starting burst: target {targetRate} new conn/s, {tasks} tasks on {vms} VMs, collection {collection}.";

    /// <summary>Template + "(target r)" after the achieved rate, so achieved vs target is visible.</summary>
    public static string T4Result(double achieved, int target, double p50, double p99, double max, string slowestPhase, int failures,
        string exBreakdown, double probeP99, double baselineP99) =>
        $"Burst result: achieved {Num(achieved, "0.0")} conn/s (target {target}), connect p50 {Ms(p50)} ms p99 {Ms(p99)} ms max {Ms(max)} ms, slowest phase {slowestPhase}, " +
        $"failures {failures} ({(string.IsNullOrEmpty(exBreakdown) ? "none" : exBreakdown)}), probe during burst p99 {Ms(probeP99)} ms vs baseline {Ms(baselineP99)} ms.";
}

public enum Verdict { Reproduced, NotReproduced, Inconclusive }

/// <summary>Per-phase durations of one connection attempt (null = phase not reached).</summary>
public sealed record PhaseTimings(double? DnsMs, double? TcpMs, double? TlsMs, double? HelloMs, double? SaslMs, double? FirstQueryMs, double? TotalMs);

public readonly record struct CollSize(double SizeBytes, double StorageBytes, double IndexBytes);

public readonly record struct BurstStats(double P50, double P99, double Max, int Count408, int Exceptions, int N);
