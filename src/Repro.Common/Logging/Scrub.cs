using System.Text.RegularExpressions;

namespace Repro.Common.Logging;

/// <summary>
/// Removes values that must never reach logs: credentials in URIs, real DocumentDB host names,
/// private IPs. Driver exception messages can contain endpoints, so they pass through here.
/// </summary>
public static partial class Scrub
{
    [GeneratedRegex(@"mongodb(\+srv)?://[^\s/@]+@", RegexOptions.IgnoreCase)]
    private static partial Regex CredUri();

    [GeneratedRegex(@"[a-z0-9-]+(\.[a-z0-9-]+)*\.mongocluster\.cosmos\.azure\.com", RegexOptions.IgnoreCase)]
    private static partial Regex Host();

    [GeneratedRegex(@"\b(?:10(?:\.\d{1,3}){3}|172\.(?:1[6-9]|2\d|3[01])(?:\.\d{1,3}){2}|192\.168(?:\.\d{1,3}){2})\b")]
    private static partial Regex PrivateIp();

    public static string? Text(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        s = CredUri().Replace(s, "mongodb://<redacted>@");
        s = Host().Replace(s, m => m.Value.StartsWith("privatelink.", StringComparison.OrdinalIgnoreCase) ? m.Value : "<lab-cluster-host>");
        s = PrivateIp().Replace(s, "<lab-ip>");
        return s;
    }
}
