using System.Globalization;
using Yanki.Core.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.Server.Diagnostics;

/// <summary>
/// <c>listen-ports</c> (M4, m4-bind-refused): every TCP port this node's roles listen on (<see cref="ListenPoints"/>) against
/// Windows' port ranges as they are now. A port inside a range Windows holds for its own networking is an Error naming the
/// range: the node cannot start on it. A port inside the dynamic range is a Warning: Windows draws its reserved ranges from
/// there anew at every restart, so a node that starts today may not after the next restart. A port inside an administrator's
/// own exclusion is fine (that is the cure). When the ranges cannot be read the check says so as a Warning: it never passes
/// unjudged. Reads only; changes nothing.
/// </summary>
internal sealed class ListenPortsDoctorCheck(IServiceProvider services, IPortRangeReader reader) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "listen-ports";

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<ListenPoint> points = ListenerBindReporting.PointsOf(services);
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (points.Count == 0)
        {
            return DoctorResult.Ok("This node listens on no fixed TCP port.", details);
        }

        PortRangeReading reading = await reader.ReadAsync(cancellationToken);
        return Judge(points, reading, details);
    }

    /// <summary>The verdict for <paramref name="points"/> against <paramref name="reading"/>.</summary>
    internal static DoctorResult Judge(IReadOnlyList<ListenPoint> points, PortRangeReading reading, Dictionary<string, string> details)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(details);

        if (reading.Problem is not null)
        {
            foreach (ListenPoint point in points)
            {
                details[Key(point)] = "not judged";
            }

            return DoctorResult.Warning(
                $"Could not read Windows' reserved and dynamic port ranges ({reading.Problem}); the listen ports were not judged. " +
                "Run 'netsh int ipv4 show excludedportrange protocol=tcp' and 'netsh int ipv4 show dynamicportrange protocol=tcp' to judge them by hand.",
                details);
        }

        details["dynamicRange"] = reading.DescribeDynamic();
        var reserved = new List<string>();
        var dynamic = new List<string>();
        foreach (ListenPoint point in points)
        {
            if (reading.ReservedBySystem(point.Port) is { } range)
            {
                details[Key(point)] = $"in the range {range} Windows has reserved now";
                reserved.Add(string.Create(CultureInfo.InvariantCulture, $"TCP {point.Port} ({point.Setting}) lies in the range {range}"));
            }
            else if (reading.ReservedByAdministrator(point.Port) is { } own)
            {
                details[Key(point)] = $"reserved by an administrator ({own})";
            }
            else if (reading.DynamicRangeOf(point.Port) is not null)
            {
                details[Key(point)] = "in the dynamic range";
                dynamic.Add(string.Create(CultureInfo.InvariantCulture, $"TCP {point.Port} ({point.Setting})"));
            }
            else
            {
                details[Key(point)] = "outside the dynamic range";
            }
        }

        if (reserved.Count > 0)
        {
            return DoctorResult.Error(
                $"{string.Join("; ", reserved)} that Windows has reserved for its own networking: the node cannot listen there " +
                "(socket error 10013). Give the node a port outside the dynamic range, or have an administrator reserve the port " +
                "('netsh int ipv4 add excludedportrange protocol=tcp startport=<port> numberofports=1', and ipv6) once Windows has released it.",
                details);
        }

        if (dynamic.Count > 0)
        {
            return DoctorResult.Warning(
                $"{string.Join("; ", dynamic)} inside Windows' dynamic port range ({reading.DescribeDynamic()}): Windows draws its " +
                "reserved ranges from it anew at every restart, so the node may fail to start after one (socket error 10013). " +
                "Use a port outside the dynamic range, or have an administrator reserve the port " +
                "('netsh int ipv4 add excludedportrange protocol=tcp startport=<port> numberofports=1', and ipv6).",
                details);
        }

        return DoctorResult.Ok("Every listen port lies outside Windows' dynamic range and outside every range Windows has reserved now.", details);
    }

    private static string Key(ListenPoint point) => string.Create(CultureInfo.InvariantCulture, $"{(point.Mesh ? "mesh" : "client")}:{point.Port}");
}
