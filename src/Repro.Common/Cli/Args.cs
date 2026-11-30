using System.Globalization;

namespace Repro.Common.Cli;

/// <summary>Minimal "--key value" / "--flag" parser. First positional token is the command.</summary>
public sealed class Args
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
    public string Command { get; }

    public Args(string[] argv)
    {
        Command = argv.Length > 0 && !argv[0].StartsWith("--") ? argv[0].ToLowerInvariant() : "";
        for (var i = Command.Length > 0 ? 1 : 0; i < argv.Length; i++)
        {
            if (!argv[i].StartsWith("--")) throw new ArgumentException($"Unexpected argument '{argv[i]}'.");
            var key = argv[i][2..];
            var eq = key.IndexOf('=');
            if (eq > 0) { _values[key[..eq]] = key[(eq + 1)..]; continue; }
            if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--")) _values[key] = argv[++i];
            else _values[key] = "true";
        }
    }

    public bool Has(string key) => _values.ContainsKey(key);

    public string Str(string key, string @default)
    {
        _used.Add(key);
        return _values.TryGetValue(key, out var v) ? v : @default;
    }

    public string? StrOrNull(string key)
    {
        _used.Add(key);
        return _values.TryGetValue(key, out var v) ? v : null;
    }

    public int Int(string key, int @default) => int.Parse(Str(key, @default.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
    public double Dbl(string key, double @default) => double.Parse(Str(key, @default.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
    public bool Bool(string key, bool @default) => bool.Parse(Str(key, @default ? "true" : "false"));

    public int[] Ints(string key, string @default) =>
        Str(key, @default).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();

    public string[] List(string key, string @default) =>
        Str(key, @default).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Throws on options that no command read (catches typos before a long run).</summary>
    public void EnsureAllUsed()
    {
        var unknown = _values.Keys.Where(k => !_used.Contains(k)).ToArray();
        if (unknown.Length > 0) throw new ArgumentException($"Unknown option(s): {string.Join(", ", unknown.Select(k => "--" + k))}");
    }

    /// <summary>All parsed options for the run header "params={k=v,...}".</summary>
    public IEnumerable<KeyValuePair<string, string>> All => _values.OrderBy(kv => kv.Key, StringComparer.Ordinal);
}
