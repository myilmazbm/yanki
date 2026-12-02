using System.Globalization;
using System.Numerics;
using System.Runtime.Versioning;

namespace Yanki.Cluster;

/// <summary>
/// Processor masks aligned to physical cores (plan §6): by default the first four cores for the generator, the next
/// four for SQL (LocalDB Express uses at most four cores), the rest split over the nodes. <c>--gen-cores 0-3</c>,
/// <c>--sql-cores 4-7</c>, <c>--node-cores 8-10/11-13/14-15</c> override (physical core numbers); <c>--affinity
/// none</c> sets no mask. Masks do not reserve cores: other work on the machine still runs there; the report says so.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CoreLayout
{
    public static (AffinityInfo Affinity, string?[] Nodes) Plan(ClusterArguments arguments, int nodes)
    {
        IReadOnlyList<ulong> cores = Native.PhysicalCores();
        int logical = cores.Sum(static c => BitOperations.PopCount(c));
        string topology = string.Create(CultureInfo.InvariantCulture, $"{cores.Count} physical cores / {logical} logical processors");
        string? generatorText = arguments.String("--gen-cores");
        string? sqlText = arguments.String("--sql-cores");
        string? nodeText = arguments.String("--node-cores");
        if (arguments.String("--affinity") == "none")
        {
            return (new AffinityInfo { Topology = topology }, new string?[nodes]);
        }

        if (generatorText is null && sqlText is null && nodeText is null && cores.Count < 4 + 4 + nodes)
        {
            // Too few cores to give everyone its own: no masks rather than a crowded pretence.
            return (new AffinityInfo { Topology = topology }, new string?[nodes]);
        }

        ulong Mask(int from, int to)
        {
            if (from < 0 || to >= cores.Count || from > to)
            {
                throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"Core range {from}-{to} is outside 0-{cores.Count - 1}."));
            }

            ulong mask = 0;
            for (int i = from; i <= to; i++)
            {
                mask |= cores[i];
            }

            return mask;
        }

        ulong Range(string text)
        {
            string[] parts = text.Split('-');
            int from = int.Parse(parts[0], CultureInfo.InvariantCulture);
            int to = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : from;
            return Mask(from, to);
        }

        ulong generator = generatorText is null ? Mask(0, 3) : Range(generatorText);
        ulong sql = sqlText is null ? Mask(4, 7) : Range(sqlText);
        var masks = new string?[nodes];
        if (nodeText is not null)
        {
            string[] ranges = nodeText.Split('/');
            if (ranges.Length != nodes)
            {
                throw new FormatException($"--node-cores needs {nodes} ranges separated by '/'.");
            }

            for (int i = 0; i < nodes; i++)
            {
                masks[i] = Native.Hex(Range(ranges[i]));
            }
        }
        else
        {
            int first = 8;
            int left = cores.Count - first;
            for (int i = 0; i < nodes; i++)
            {
                int share = (left / nodes) + (i < left % nodes ? 1 : 0);
                masks[i] = Native.Hex(Mask(first, first + share - 1));
                first += share;
            }
        }

        return (new AffinityInfo { Generator = Native.Hex(generator), Sql = Native.Hex(sql), Topology = topology }, masks);
    }

    /// <summary>The mask (hex) of a physical-core range <c>a-b</c> (or one core <c>a</c>).</summary>
    public static string MaskOf(string range)
    {
        IReadOnlyList<ulong> cores = Native.PhysicalCores();
        string[] parts = range.Split('-');
        int from = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int to = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : from;
        if (from < 0 || to >= cores.Count || from > to)
        {
            throw new FormatException(string.Create(CultureInfo.InvariantCulture, $"Core range {from}-{to} is outside 0-{cores.Count - 1}."));
        }

        ulong mask = 0;
        for (int i = from; i <= to; i++)
        {
            mask |= cores[i];
        }

        return Native.Hex(mask);
    }

    /// <summary>The union of every node's mask: the one-node load run gets all node cores.</summary>
    public static string? Union(IEnumerable<NodeInfo> nodes)
    {
        ulong mask = 0;
        foreach (NodeInfo node in nodes)
        {
            if (node.Affinity is null)
            {
                return null;
            }

            mask |= Native.ParseHex(node.Affinity);
        }

        return mask == 0 ? null : Native.Hex(mask);
    }

    public static int Cores(string? mask, int fallback) =>
        mask is null ? fallback : BitOperations.PopCount(Native.ParseHex(mask));
}
