using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.IntegrationTests.Search;
using Yanki.Realtime.Cluster;

namespace Yanki.IntegrationTests.Cluster;

/// <summary>
/// Every node keeps its <c>cluster_nodes</c> row, mesh or not (the admin panel's node list reads it): a single node without
/// the mesh was missing from the list. Composed through the realtime module's own registration, as the host does.
/// </summary>
public sealed class NodeRecordTests
{
    [Theory]
    [InlineData(false, NodeRole.All, true)] // the single-node installation (the pilot's)
    [InlineData(true, NodeRole.Worker, true)] // a worker in a cluster: the mesh does not run there
    [InlineData(true, NodeRole.Api | NodeRole.Worker, false)] // the mesh's membership loop writes this one
    public async Task A_node_writes_its_own_row_unless_the_mesh_does(bool mesh, NodeRole roles, bool expectRow)
    {
        var registry = new FakeClusterRegistry();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Yanki:Cluster:Enabled"] = mesh ? "true" : "false" })
            .Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<INodeInfo>(new Node(roles))
            .AddSingleton<IClusterNodeRegistry>(registry);
        services.AddOptions<Yanki.Core.Configuration.ClusterOptions>().Bind(configuration.GetSection("Yanki:Cluster"));
        services.AddRealtimeCluster(configuration);

        await using ServiceProvider provider = services.BuildServiceProvider();
        NodeRecordService record =provider.GetServices<IHostedService>().OfType<NodeRecordService>().Single();
        await record.StartAsync(CancellationToken.None);
        try
        {
            if (!expectRow)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200));
                Assert.False(registry.Contains(Node.Id, out _));
                return;
            }

            ClusterNodeInfo? row = null;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!registry.Contains(Node.Id, out row) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20));
            }

            Assert.NotNull(row);
            Assert.Equal(roles, row.Roles);
            Assert.Equal("0.1.0", row.Version);
            Assert.Equal(0, row.GrpcPort); // no mesh listener on this node
        }
        finally
        {
            await record.StopAsync(CancellationToken.None);
        }

        Assert.False(registry.Contains(Node.Id, out _)); // a graceful stop removes the row
    }

    private sealed class Node(NodeRole roles) : INodeInfo
    {
        public const string Id = "node-record-test";

        public string NodeId => Id;

        public NodeRole Roles { get; } = roles;

        public string Version => "0.1.0";

        public string HostName => "app-01.corp.example";

        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    }
}
