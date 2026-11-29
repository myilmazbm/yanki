using System.Globalization;
using System.Text;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// Opt-in switches and shared paths of the M2 schema spike (docs/m2-measurements.md, first part).
/// </summary>
/// <remarks>
/// The spike creates databases of tens of gigabytes and runs for many minutes, so nothing in this
/// folder runs unless <c>YANKI_SPIKE=1</c>. Scale knobs are read from <c>YANKI_SPIKE_&lt;NAME&gt;</c>
/// so a run can be repeated at another size without editing code; the defaults are the sizes the
/// recorded run used.
/// </remarks>
internal static class SpikeEnvironment
{
    public const string EnableVariable = "YANKI_SPIKE";

    public static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable(EnableVariable), "1", StringComparison.Ordinal);

    public static string Server
    {
        get
        {
            var server = Environment.GetEnvironmentVariable("YANKI_TEST_DB_SERVER");
            return string.IsNullOrWhiteSpace(server) ? @"(localdb)\MSSQLLocalDB" : server;
        }
    }

    /// <summary>Data and log files of every spike database live here, under the user's temp directory.</summary>
    public static string DataFolder { get; } = Path.Combine(Path.GetTempPath(), "yanki_spike");

    public static string ResultFile
    {
        get
        {
            var path = Environment.GetEnvironmentVariable("YANKI_SPIKE_OUT");
            return string.IsNullOrWhiteSpace(path) ? Path.Combine(DataFolder, "results.md") : path;
        }
    }

    public static long Long(string name, long fallback)
    {
        var raw = Environment.GetEnvironmentVariable("YANKI_SPIKE_" + name);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }

    public static string Text(string name, string fallback)
    {
        var raw = Environment.GetEnvironmentVariable("YANKI_SPIKE_" + name);
        return string.IsNullOrWhiteSpace(raw) ? fallback : raw;
    }
}

/// <summary>A fact that only runs when <c>YANKI_SPIKE=1</c>.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SpikeFactAttribute : FactAttribute
{
    public SpikeFactAttribute()
    {
        if (!SpikeEnvironment.Enabled)
        {
            Skip = $"set {SpikeEnvironment.EnableVariable}=1 to run the schema spike";
        }
    }
}

/// <summary>Writes result lines both to the xunit output and to the shared result file.</summary>
internal sealed class SpikeReport(ITestOutputHelper output)
{
    private static readonly Lock FileLock = new();

    public void Line(string text)
    {
        var stamped = string.Create(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:HH:mm:ss}] {text}");
        output.WriteLine(stamped);
        lock (FileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SpikeEnvironment.ResultFile)!);
            File.AppendAllText(SpikeEnvironment.ResultFile, stamped + Environment.NewLine, Encoding.UTF8);
        }
    }

    public void Line(FormattableString text) => Line(FormattableString.Invariant(text));
}
