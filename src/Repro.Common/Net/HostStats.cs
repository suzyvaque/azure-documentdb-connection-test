using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace Repro.Common.Net;

public sealed record TcpCounts(int Established, int TimeWait, int CloseWait, int Other, int EphemeralInUse, int EphemeralMax, int ToDocDb);

/// <summary>Cheap host-side counters for T2 (called once per minute off the test path).</summary>
public static partial class HostStats
{
    private static (int Start, int Count)? _range;

    [GeneratedRegex(@"Start Port\s*:\s*(\d+).*?Number of Ports\s*:\s*(\d+)", RegexOptions.Singleline)]
    private static partial Regex RangeRx();

    /// <summary>TCP IPv4 dynamic port range (netsh on Windows; Linux/macOS fall back to the IANA range).</summary>
    public static (int Start, int Count) EphemeralRange(bool refresh = false)
    {
        if (_range is { } r && !refresh) return r;
        var result = (49152, 16384);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", "int ipv4 show dynamicport tcp") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = System.Diagnostics.Process.Start(psi)!;
                var text = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                var m = RangeRx().Match(text);
                if (m.Success) result = (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
            }
            catch { }
        }
        _range = result;
        return result;
    }

    public static TcpCounts Tcp(int docDbPort = 10260)
    {
        var (start, count) = EphemeralRange();
        int est = 0, tw = 0, cw = 0, other = 0, eph = 0, docdb = 0;
        foreach (var c in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
        {
            switch (c.State)
            {
                case TcpState.Established: est++; break;
                case TcpState.TimeWait: tw++; break;
                case TcpState.CloseWait: cw++; break;
                default: other++; break;
            }
            var lp = c.LocalEndPoint.Port;
            if (lp >= start && lp < start + count) eph++;
            if (c.RemoteEndPoint.Port == docDbPort) docdb++;
        }
        return new TcpCounts(est, tw, cw, other, eph, count, docdb);
    }

    public static (int Handles, int Threads) ProcessCounters()
    {
        using var p = System.Diagnostics.Process.GetCurrentProcess();
        p.Refresh();
        return (p.HandleCount, p.Threads.Count);
    }

    /// <summary>Clock offset vs time.windows.com in seconds (w32tm /stripchart), or null.</summary>
    public static double? ClockOffsetSeconds(string server = "time.windows.com")
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var psi = new ProcessStartInfo("w32tm", $"/stripchart /computer:{server} /samples:3 /dataonly") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(20_000);
            var vals = Regex.Matches(text, @",\s*([+-]?\d+\.\d+)s").Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            return vals.Length == 0 ? null : Math.Round(vals.Average(), 4);
        }
        catch { return null; }
    }

    /// <summary>Azure Monitor Agent state from its processes (AMA on Windows is not a service): "Running" / "Stopped".</summary>
    public static string AmaState()
    {
        foreach (var name in AmaProcesses)
        {
            var procs = System.Diagnostics.Process.GetProcessesByName(name);
            var any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (any) return "Running";
        }
        return "Stopped";
    }

    public static readonly string[] AmaProcesses = ["MonAgentCore", "MonAgentHost", "MonAgentLauncher", "MonAgentManager", "fluent-bit"];

    /// <summary>Azure region from IMDS (empty when not on Azure).</summary>
    public static async Task<string> RegionAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            http.DefaultRequestHeaders.Add("Metadata", "true");
            return (await http.GetStringAsync("http://169.254.169.254/metadata/instance/compute/location?api-version=2021-02-01&format=text").ConfigureAwait(false)).Trim();
        }
        catch { return ""; }
    }
}

/// <summary>
/// L:\repro-logs\RUNNING-{runId} exists while a test runs; scripts/pause.ps1 refuses to pause while
/// any RUNNING* marker exists. Deleted on dispose (also on Ctrl+C).
/// </summary>
public sealed class RunningMarker : IDisposable
{
    private readonly string _path;

    public RunningMarker(string logRoot, string runId)
    {
        Directory.CreateDirectory(logRoot);
        _path = Path.Combine(logRoot, $"RUNNING-{runId}");
        File.WriteAllText(_path, $"{runId} pid={Environment.ProcessId} startedUtc={DateTime.UtcNow:o}");
    }

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
    }
}
