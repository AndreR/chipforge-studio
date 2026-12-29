namespace ChipForge.Tools.Common;

/// <summary>
/// Simple key-value and flag parser for CLI commands.
/// Supports <c>--key value</c>, <c>--key=value</c>, and boolean switches <c>--flag</c>.
/// </summary>
public sealed class ArgParser
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _positional = [];

    private ArgParser() { }

    public IReadOnlyList<string> Positional => _positional;

    public static ArgParser Parse(string[] args, ISet<string>? booleanFlags = null)
    {
        var p = new ArgParser();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                string body = a[2..];
                int eq = body.IndexOf('=');
                if (eq >= 0)
                {
                    string k = body[..eq];
                    string v = body[(eq + 1)..];
                    p._options[k] = v;
                }
                else if (booleanFlags is not null && booleanFlags.Contains(body))
                {
                    p._options[body] = "true";
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    p._options[body] = args[++i];
                }
                else
                {
                    p._options[body] = "true";
                }
            }
            else if (a is "-h" or "-?")
            {
                p._options["help"] = "true";
            }
            else
            {
                p._positional.Add(a);
            }
        }
        return p;
    }

    public bool HasFlag(string name) =>
        _options.TryGetValue(name, out var v) && !string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);

    public string? GetString(string name, string? defaultValue = null) =>
        _options.TryGetValue(name, out var v) && !string.IsNullOrEmpty(v) ? v : defaultValue;

    public int GetInt(string name, int defaultValue)
    {
        if (!_options.TryGetValue(name, out var v) || string.IsNullOrWhiteSpace(v))
            return defaultValue;
        if (!int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
            throw new ArgumentException($"Invalid integer for --{name}: '{v}'");
        return parsed;
    }

    public double GetDouble(string name, double defaultValue)
    {
        if (!_options.TryGetValue(name, out var v) || string.IsNullOrWhiteSpace(v))
            return defaultValue;
        if (!double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) || !double.IsFinite(parsed))
            throw new ArgumentException($"Invalid number for --{name}: '{v}'");
        return parsed;
    }

    public static string DefaultSf2 => Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SF2") ?? "";

    public static int[] ParsePrograms(string raw)
    {
        if (string.Equals(raw.Trim(), "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, 128).ToArray();

        var list = new List<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int p) || p < 0 || p > 127)
                throw new ArgumentException($"Invalid GM program '{part}' in --programs (expected 0..127 or 'all').");
            if (!list.Contains(p))
                list.Add(p);
        }
        if (list.Count == 0)
            throw new ArgumentException("--programs must contain at least one program or 'all'.");
        return [.. list];
    }

    public static string[] ParseEnumList(string raw, IEnumerable<string> allowed, string optName)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string norm = part.ToLowerInvariant();
            if (!allowedSet.Contains(norm))
                throw new ArgumentException($"Invalid value '{part}' in --{optName}. Allowed: {string.Join(", ", allowedSet)}");
            if (!list.Contains(norm))
                list.Add(norm);
        }
        if (list.Count == 0)
            throw new ArgumentException($"--{optName} must not be empty.");
        return [.. list];
    }
}
