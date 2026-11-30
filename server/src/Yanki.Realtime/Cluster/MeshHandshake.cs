using System.Globalization;
using Yanki.Cluster.V1;
using Yanki.Core.Hosting;

namespace Yanki.Realtime.Cluster;

/// <summary><c>NodeHello</c>: what this node says and what it accepts (docs/cluster.md "El sıkışma").</summary>
internal static class MeshHandshake
{
    /// <summary>The mesh contract version of M2; M3 keeps it (its additions are announced by the feature level).</summary>
    public const uint MeshVersion = 1;

    /// <summary>The longest node id accepted (the <c>cluster_nodes.node_id</c> column).</summary>
    public const int MaxNodeIdLength = 128;

    /// <summary>
    /// This node's <c>NodeHello</c>. <paramref name="featureLevel"/> is the level the node announces to clients
    /// (<see cref="NodeFeatureLevel"/>, docs/m3-plan.md P1); 0 leaves the field absent, as an M2 node sends it.
    /// </summary>
    public static MeshFrame Hello(INodeInfo node, int featureLevel, string clusterId, string incarnation, ulong lastLinkSeq) => new()
    {
        Hello = new NodeHello
        {
            NodeId = node.NodeId,
            Version = node.Version,
            Role = node.Roles == NodeRole.All ? "all" : "api",
            ClusterId = clusterId,
            MeshVersion = MeshVersion,
            Incarnation = incarnation,
            LastLinkSeq = lastLinkSeq,
            FeatureLevel = (uint)Math.Max(0, featureLevel),
        },
    };

    /// <summary>
    /// Checks a peer's <c>NodeHello</c>. Returns null when accepted, else a short reason from a closed set (logged).
    /// <paramref name="expectedNodeId"/> is the node a dialer dialed (null on the accepting side).
    /// </summary>
    /// <remarks>
    /// The feature level (P1, docs/protocol.md "Mesh (M3)"): a peer whose <c>feature_level</c> is below this node's own
    /// <paramref name="ownFeatureLevel"/> is refused like a <c>mesh_version</c> mismatch (reason <c>feature_level</c>), so an
    /// M3 node (3) never links with an M2 node (0); a peer above it is accepted (a cluster opens a level only when every
    /// live node supports it; the mechanism is M7's). A node that announces 0 refuses nobody for its level.
    /// </remarks>
    public static string? Validate(NodeHello hello, INodeInfo self, int ownFeatureLevel, string clusterId, string? expectedNodeId, out Guid incarnation)
    {
        incarnation = Guid.Empty;
        if (hello.MeshVersion != MeshVersion)
        {
            return "mesh_version";
        }

        if (hello.FeatureLevel < (uint)Math.Max(0, ownFeatureLevel))
        {
            return "feature_level";
        }

        if (!string.Equals(hello.ClusterId, clusterId, StringComparison.Ordinal))
        {
            return "cluster_id";
        }

        if (string.IsNullOrWhiteSpace(hello.NodeId) || hello.NodeId.Length > MaxNodeIdLength ||
            string.Equals(hello.NodeId, self.NodeId, StringComparison.Ordinal))
        {
            return "node_id";
        }

        if (expectedNodeId is not null && !string.Equals(hello.NodeId, expectedNodeId, StringComparison.Ordinal))
        {
            return "unexpected_node";
        }

        if (hello.Role is not ("api" or "all"))
        {
            return "role";
        }

        if (!VersionsCompatible(self.Version, hello.Version))
        {
            return "version";
        }

        if (!Guid.TryParseExact(hello.Incarnation, "D", out incarnation) || incarnation.Version != 7)
        {
            return "incarnation";
        }

        return null;
    }

    /// <summary>Which node of a pair dials: the one whose node id sorts first (ordinal). One stream per pair.</summary>
    public static bool IsDialer(string selfNodeId, string peerNodeId) =>
        string.CompareOrdinal(selfNodeId, peerNodeId) < 0;

    /// <summary>Same major version and at most one minor version apart.</summary>
    public static bool VersionsCompatible(string own, string peer)
    {
        if (!TryParse(own, out int ownMajor, out int ownMinor) || !TryParse(peer, out int peerMajor, out int peerMinor))
        {
            return false;
        }

        return ownMajor == peerMajor && Math.Abs(ownMinor - peerMinor) <= 1;
    }

    private static bool TryParse(string version, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrEmpty(version))
        {
            return false;
        }

        ReadOnlySpan<char> span = version.AsSpan();
        int cut = span.IndexOfAny('-', '+');
        if (cut >= 0)
        {
            span = span[..cut];
        }

        int firstDot = span.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> rest = span[(firstDot + 1)..];
        int secondDot = rest.IndexOf('.');
        ReadOnlySpan<char> minorSpan = secondDot >= 0 ? rest[..secondDot] : rest;
        return int.TryParse(span[..firstDot], NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
               int.TryParse(minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out minor);
    }
}
