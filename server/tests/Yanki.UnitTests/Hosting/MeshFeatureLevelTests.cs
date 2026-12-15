using Yanki.Cluster.V1;
using Yanki.Core.Hosting;
using Yanki.Realtime.Cluster;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// P1 between nodes (docs/protocol.md "Mesh (M3)"): <c>NodeHello</c> carries the node's feature level, a peer below the
/// node's own level is refused like a <c>mesh_version</c> mismatch, a peer above it is accepted, and <c>mesh_version</c>
/// stays 1.
/// </summary>
public sealed class MeshFeatureLevelTests
{
    private const string Cluster = "corp-example";

    [Fact]
    public void An_m3_node_refuses_a_peer_below_its_level_and_an_m2_node_refuses_nobody_for_it()
    {
        var self = new Node("node-a");
        var peer = new Node("node-b");

        NodeHello m3Hello = MeshHandshake.Hello(peer, NodeFeatureLevel.M3, Cluster, Guid.CreateVersion7().ToString("D"), 0).Hello;
        NodeHello m2Hello = MeshHandshake.Hello(peer, 0, Cluster, Guid.CreateVersion7().ToString("D"), 0).Hello;
        NodeHello aboveHello = MeshHandshake.Hello(peer, NodeFeatureLevel.M3 + 1, Cluster, Guid.CreateVersion7().ToString("D"), 0).Hello;

        Assert.Equal(1u, m3Hello.MeshVersion);
        Assert.Equal((uint)NodeFeatureLevel.M3, m3Hello.FeatureLevel);
        Assert.Equal(0u, m2Hello.FeatureLevel); // absent on the wire, as an M2 node sends it

        Assert.Equal("feature_level", MeshHandshake.Validate(m2Hello, self, NodeFeatureLevel.M3, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(m3Hello, self, NodeFeatureLevel.M3, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(aboveHello, self, NodeFeatureLevel.M3, Cluster, null, out _));

        // A node that announces 0 (a build before NodeFeatureLevel.Current was raised to M3) links with both.
        Assert.Null(MeshHandshake.Validate(m2Hello, self, 0, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(m3Hello, self, 0, Cluster, null, out _));

        // m4-level4: an M4 node refuses an M3 peer as an M3 node refuses an M2 one (a cluster runs one build,
        // docs/protocol.md "Duyuru ve sürüm uyumu (T8)"), and the M3 node accepts the M4 peer.
        NodeHello m4Hello = MeshHandshake.Hello(peer, NodeFeatureLevel.M4, Cluster, Guid.CreateVersion7().ToString("D"), 0).Hello;
        Assert.Equal("feature_level", MeshHandshake.Validate(m3Hello, self, NodeFeatureLevel.M4, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(m4Hello, self, NodeFeatureLevel.M4, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(m4Hello, self, NodeFeatureLevel.M3, Cluster, null, out _));

        // The build's level (m5-level5, docs/protocol.md "Düzey 5 (T16)", Mesh): an M5 node refuses an M4 peer of the older
        // build; the M4 node would accept the M5 peer, but the link needs both sides, so during an upgrade the two builds
        // never link (one maintenance window, docs/operations.md §6 "M4'ten M5'e").
        Assert.Equal(NodeFeatureLevel.M5, NodeFeatureLevel.Current);
        NodeHello m5Hello = MeshHandshake.Hello(peer, NodeFeatureLevel.Current, Cluster, Guid.CreateVersion7().ToString("D"), 0).Hello;
        Assert.Equal((uint)NodeFeatureLevel.M5, m5Hello.FeatureLevel);
        Assert.Equal(1u, m5Hello.MeshVersion);
        Assert.Equal("feature_level", MeshHandshake.Validate(m4Hello, self, NodeFeatureLevel.Current, Cluster, null, out _));
        Assert.Equal("feature_level", MeshHandshake.Validate(m3Hello, self, NodeFeatureLevel.Current, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(m5Hello, self, NodeFeatureLevel.Current, Cluster, null, out _));
        Assert.Null(MeshHandshake.Validate(m5Hello, self, NodeFeatureLevel.M4, Cluster, null, out _));
    }

    private sealed class Node(string nodeId) : INodeInfo
    {
        public string NodeId { get; } = nodeId;

        public NodeRole Roles => NodeRole.Api;

        public string Version => "0.1.0";

        public string HostName => "127.0.0.1";

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    }
}
