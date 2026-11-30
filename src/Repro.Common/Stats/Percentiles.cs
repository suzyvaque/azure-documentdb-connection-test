namespace Repro.Common.Stats;

public static class Percentiles
{
    /// <summary>Nearest-rank percentile (p in 0..100). Returns 0 for an empty set.</summary>
    public static double Of(IReadOnlyCollection<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    public static (double P50, double P99, double Max) Summary(IReadOnlyCollection<double> values) =>
        values.Count == 0 ? (0, 0, 0) : (Of(values, 50), Of(values, 99), values.Max());
}
