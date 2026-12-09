using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Yanki.Server.Diagnostics;

/// <summary>A range of TCP ports, both ends included.</summary>
/// <param name="First">The first port.</param>
/// <param name="Last">The last port.</param>
/// <param name="Administered">
/// True for an exclusion an administrator added (<c>netsh ... add excludedportrange</c>, marked <c>*</c> in the list): a program
/// may still bind such a port explicitly, Windows only keeps it out of its own use. False for a range Windows' own networking
/// holds (Hyper-V, containers, WinNAT, http.sys): no program may bind a port in it (socket error 10013).
/// </param>
internal readonly record struct PortRange(int First, int Last, bool Administered = false)
{
    /// <summary>Whether <paramref name="port"/> lies inside the range.</summary>
    public bool Contains(int port) => port >= First && port <= Last;

    /// <inheritdoc />
    public override string ToString() =>
        First == Last ? First.ToString(CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{First}-{Last}");
}

/// <summary>
/// What Windows says about its TCP ports at this moment: the excluded (reserved) ranges and the dynamic range, IPv4 and IPv6
/// together. <see cref="Problem"/> is set when they could not be read; the lists are then empty and must not be read as
/// "nothing is reserved".
/// </summary>
/// <param name="Excluded">Every excluded range of either family.</param>
/// <param name="Dynamic">The dynamic (ephemeral) ranges of either family.</param>
/// <param name="Problem">Why the ranges could not be read; null when they were.</param>
internal sealed record PortRangeReading(IReadOnlyList<PortRange> Excluded, IReadOnlyList<PortRange> Dynamic, string? Problem)
{
    /// <summary>A reading that failed.</summary>
    public static PortRangeReading Failed(string problem) => new([], [], problem);

    /// <summary>The range Windows holds that contains <paramref name="port"/> (not an administrator's exclusion), if any.</summary>
    public PortRange? ReservedBySystem(int port) =>
        Excluded.Where(range => !range.Administered && range.Contains(port)).Select(static r => (PortRange?)r).FirstOrDefault();

    /// <summary>An administrator's exclusion that contains <paramref name="port"/>, if any.</summary>
    public PortRange? ReservedByAdministrator(int port) =>
        Excluded.Where(range => range.Administered && range.Contains(port)).Select(static r => (PortRange?)r).FirstOrDefault();

    /// <summary>The dynamic range that contains <paramref name="port"/>, if any.</summary>
    public PortRange? DynamicRangeOf(int port) =>
        Dynamic.Where(range => range.Contains(port)).Select(static r => (PortRange?)r).FirstOrDefault();

    /// <summary>The dynamic ranges as one readable text (<c>49152-65535</c>; both families are usually equal).</summary>
    public string DescribeDynamic() => string.Join(", ", Dynamic.Distinct().Select(static r => r.ToString()));
}

/// <summary>Reads Windows' reserved and dynamic TCP port ranges; a seam for tests.</summary>
internal interface IPortRangeReader
{
    /// <summary>Reads the ranges now. Never throws for a failed read: the result carries the problem.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<PortRangeReading> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Reads the ranges with <c>netsh int ipv4|ipv6 show excludedportrange protocol=tcp</c> and
/// <c>show dynamicportrange protocol=tcp</c>: read-only commands that need no elevation. No documented API returns the
/// excluded ranges (the IP helper's persistent reservation functions see only reservations made through them), so the text
/// is parsed, and only its numbers, the dash rule under the column titles, the colon before a value and the <c>*</c> mark
/// are read: the words are in the system's language. A command that cannot run, ends with an error or prints a shape that
/// is not recognised is a failed read, never an empty list.
/// </summary>
internal sealed partial class NetshPortRangeReader : IPortRangeReader
{
    /// <summary>How long one netsh call may take.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A read that fails for any reason is reported as a reading with its problem.")]
    public async Task<PortRangeReading> ReadAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return PortRangeReading.Failed("this process does not run on Windows");
        }

        var excluded = new List<PortRange>();
        var dynamic = new List<PortRange>();
        foreach (string family in (string[])["ipv4", "ipv6"])
        {
            string? text;
            try
            {
                text = await RunAsync(["interface", family, "show", "excludedportrange", "protocol=tcp"], cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return PortRangeReading.Failed($"netsh could not be run ({ex.GetType().Name}: {ex.Message})");
            }

            if (text is null || ParseExcluded(text) is not { } ranges)
            {
                return PortRangeReading.Failed($"'netsh interface {family} show excludedportrange protocol=tcp' failed or printed a list this version cannot read");
            }

            excluded.AddRange(ranges);

            try
            {
                text = await RunAsync(["interface", family, "show", "dynamicportrange", "protocol=tcp"], cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return PortRangeReading.Failed($"netsh could not be run ({ex.GetType().Name}: {ex.Message})");
            }

            if (text is null || ParseDynamic(text) is not { } range)
            {
                return PortRangeReading.Failed($"'netsh interface {family} show dynamicportrange protocol=tcp' failed or printed a range this version cannot read");
            }

            dynamic.Add(range);
        }

        return new PortRangeReading([.. excluded.Distinct()], [.. dynamic.Distinct()], null);
    }

    /// <summary>
    /// The excluded ranges of one <c>show excludedportrange</c> output: every line that holds two port numbers and at most a
    /// <c>*</c> (an administrator's exclusion), below the dash rule that underlines the column titles. Null when there is no
    /// dash rule (the output is not the list), so an unreadable output is never an empty list.
    /// </summary>
    /// <param name="text">The command's standard output.</param>
    internal static IReadOnlyList<PortRange>? ParseExcluded(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var ranges = new List<PortRange>();
        bool rule = false;
        foreach (string line in text.Split('\n'))
        {
            if (!rule)
            {
                rule = DashRule().IsMatch(line);
                continue;
            }

            Match match = ExcludedLine().Match(line);
            if (match.Success &&
                TryPort(match.Groups["first"].Value, out int first) &&
                TryPort(match.Groups["last"].Value, out int last) &&
                first <= last)
            {
                ranges.Add(new PortRange(first, last, match.Groups["admin"].Success));
            }
        }

        return rule ? ranges : null;
    }

    /// <summary>
    /// The dynamic range of one <c>show dynamicportrange</c> output: its two values, each the number after a colon at the end
    /// of a line (the start port, then the number of ports). Null unless exactly two such values describe a range of ports.
    /// </summary>
    /// <param name="text">The command's standard output.</param>
    internal static PortRange? ParseDynamic(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var values = new List<int>();
        foreach (string line in text.Split('\n'))
        {
            Match match = ValueLine().Match(line);
            if (match.Success && int.TryParse(match.Groups["value"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            {
                values.Add(value);
            }
        }

        if (values.Count != 2 || values[0] is < 1 or > 65_535 || values[1] < 1 || values[0] + values[1] - 1 > 65_535)
        {
            return null;
        }

        return new PortRange(values[0], values[0] + values[1] - 1);
    }

    private static bool TryPort(string value, out int port) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65_535;

    /// <summary>Runs netsh from the system folder; null when it ends with a non-zero exit code.</summary>
    private static async Task<string?> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CallTimeout);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("netsh did not start");
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            string text = await output;
            _ = await errors;
            return process.ExitCode == 0 ? text : null;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"netsh did not answer within {CallTimeout.TotalSeconds:0} seconds");
        }
    }

    [GeneratedRegex(@"^\s*-{3,}(\s+-{3,})+\s*$")]
    private static partial Regex DashRule();

    [GeneratedRegex(@"^\s*(?<first>\d{1,5})\s+(?<last>\d{1,5})\s*(?<admin>\*)?\s*$")]
    private static partial Regex ExcludedLine();

    [GeneratedRegex(@":\s*(?<value>\d{1,5})\s*$")]
    private static partial Regex ValueLine();
}
