using System.Globalization;

namespace Yanki.Cluster;

/// <summary>
/// <c>yanki-cluster &lt;command&gt; [positional] --name value … --flag</c>. Options are read once; an option nobody read
/// is a typo and stops the command. <c>--seed:&lt;opt&gt; v</c> and <c>--wsload:&lt;opt&gt; v</c> pass options through to
/// <c>yanki-seed run</c> and <c>yanki-wsload</c> (a value of <c>-</c> passes a flag).
/// </summary>
internal sealed class ClusterArguments
{
    private static readonly HashSet<string> Flags = ["--no-seed", "--no-start", "--keep-database", "--insecure", "--yes", "--search", "--files", "--help", "--mesh-probe", "--mesh-faults"];

    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    private ClusterArguments(string command) => Command = command;

    public string Command { get; }

    public List<string> Positional { get; } = [];

    public static ClusterArguments? Parse(string[] args, TextWriter error)
    {
        if (args.Length == 0)
        {
            return null;
        }

        var parsed = new ClusterArguments(args[0]);
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal))
            {
                parsed.Positional.Add(name);
                continue;
            }

            string value = "true";
            if (!Flags.Contains(name))
            {
                if (i + 1 >= args.Length)
                {
                    error.WriteLine($"Missing value for {name}.");
                    return null;
                }

                value = args[++i];
            }

            if (!parsed._values.TryGetValue(name, out List<string>? list))
            {
                list = [];
                parsed._values[name] = list;
            }

            list.Add(value);
        }

        return parsed;
    }

    public bool Has(string name)
    {
        _used.Add(name);
        return _values.ContainsKey(name);
    }

    public string? String(string name)
    {
        _used.Add(name);
        return _values.TryGetValue(name, out List<string>? list) ? list[^1] : null;
    }

    public string String(string name, string fallback) => String(name) ?? fallback;

    public IReadOnlyList<string> All(string name)
    {
        _used.Add(name);
        return _values.TryGetValue(name, out List<string>? list) ? list : [];
    }

    public int Int(string name, int fallback) => String(name) is { } text
        ? int.TryParse(text.Replace("_", string.Empty, StringComparison.Ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value >= 0
            ? value
            : throw new FormatException($"{name} must be a non-negative integer, got '{text}'.")
        : fallback;

    public double Double(string name, double fallback) => String(name) is { } text
        ? double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value >= 0
            ? value
            : throw new FormatException($"{name} must be a non-negative number, got '{text}'.")
        : fallback;

    public TimeSpan Duration(string name, TimeSpan fallback) => String(name) is { } text
        ? TryParseDuration(text, out TimeSpan value) ? value : throw new FormatException($"{name} must look like 30s or 20m, got '{text}'.")
        : fallback;

    /// <summary>Pass-through options with the given prefix (<c>--seed:</c>, <c>--wsload:</c>) as tool arguments.</summary>
    public List<string> PassThrough(string prefix)
    {
        var list = new List<string>();
        foreach ((string key, List<string> values) in _values)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            _used.Add(key);
            foreach (string value in values)
            {
                list.Add("--" + key[prefix.Length..]);
                if (value != "-")
                {
                    list.Add(value);
                }
            }
        }

        return list;
    }

    public IEnumerable<string> Unused() => _values.Keys.Where(key => !_used.Contains(key));

    public static bool TryParseDuration(string value, out TimeSpan result)
    {
        result = default;
        (string Suffix, double Factor)[] units = [("ms", 1), ("s", 1_000), ("m", 60_000), ("h", 3_600_000)];
        foreach ((string suffix, double factor) in units)
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && double.TryParse(value[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out double scaled)
                && scaled >= 0)
            {
                result = TimeSpan.FromMilliseconds(scaled * factor);
                return true;
            }
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds >= 0)
        {
            result = TimeSpan.FromSeconds(seconds);
            return true;
        }

        return false;
    }

    /// <summary>Formats a duration the way the tools parse it back (whole seconds).</summary>
    public static string Seconds(TimeSpan value) => ((long)Math.Ceiling(value.TotalSeconds)).ToString(CultureInfo.InvariantCulture) + "s";
}
