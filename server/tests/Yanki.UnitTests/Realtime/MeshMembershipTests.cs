using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Realtime.Cluster;

namespace Yanki.UnitTests.Realtime;

/// <summary>Which <c>cluster_nodes</c> rows the mesh takes as peers (docs/cluster.md "Üyelik").</summary>
public sealed class MeshMembershipTests
{
    [Fact]
    public void A_row_without_a_mesh_port_is_not_a_peer()
    {
        var options = Options.Create(new ClusterOptions());
        using var meters = new TestMeterFactory();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var mesh = new MeshNode(
            options,
            new Node(),
            TimeProvider.System,
            new MeshPeerCertificatePolicy(options.Value, TimeProvider.System),
            new MeshMetrics(meters),
            NullLogger<MeshNode>.Instance,
            services);
        mesh.Start();

        DateTime now = DateTime.UtcNow;
        // Both ids sort before "node-z", so the other side dials (no connection is attempted from this test); the peer
        // table is what this node would dial, catch up and wait for.
        mesh.UpdateMembership(
        [
            new ClusterNodeInfo("node-b", "app-02.corp.example", 9443, "1.0.0", NodeRole.Api, now, now),
            new ClusterNodeInfo("node-c", "app-03.corp.example", 0, "1.0.0", NodeRole.Api | NodeRole.Worker, now, now),
        ]);

        Assert.True(mesh.HasPeer("node-b"));
        Assert.False(mesh.HasPeer("node-c")); // an api node without the mesh listener: never dialed, never waited for
    }

    private sealed class Node : INodeInfo
    {
        public string NodeId => "node-z";

        public NodeRole Roles => NodeRole.Api;

        public string Version => "1.0.0";

        public string HostName => "app-01.corp.example";

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    }
}
