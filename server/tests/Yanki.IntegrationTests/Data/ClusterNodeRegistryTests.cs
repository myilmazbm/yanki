using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Hosting;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// Heartbeat upsert and liveness window of the SQL cluster registry. Liveness is judged by the database
/// clock, so the tests age a row by moving its <c>last_seen_at</c> back in SQL instead of moving a fake clock.
/// </summary>
public sealed class ClusterNodeRegistryTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task A_heartbeat_registers_the_node_and_later_heartbeats_update_it()
    {
        var registry = fixture.Resolve<IClusterNodeRegistry>();
        var nodeId = NewNodeId();

        await registry.UpsertHeartbeatAsync(nodeId, "app-01", 7443, "0.1.0", NodeRole.All, CancellationToken.None);

        var node = Assert.Single(await Alive(registry, nodeId));
        Assert.Equal("app-01", node.HostName);
        Assert.Equal(7443, node.GrpcPort);
        Assert.Equal("0.1.0", node.Version);
        Assert.Equal(NodeRole.All, node.Roles);
        Assert.Equal(node.StartedAt, node.LastSeenAt);

        await AgeAsync(nodeId, TimeSpan.FromSeconds(5));

        // A rolling upgrade changes the version and the port but keeps started_at.
        await registry.UpsertHeartbeatAsync(
            nodeId, "app-01b", 7444, "0.2.0", NodeRole.Api | NodeRole.Worker, CancellationToken.None);

        var updated = Assert.Single(await Alive(registry, nodeId));
        Assert.Equal("app-01b", updated.HostName);
        Assert.Equal(7444, updated.GrpcPort);
        Assert.Equal("0.2.0", updated.Version);
        Assert.Equal(NodeRole.Api | NodeRole.Worker, updated.Roles);
        Assert.Equal(node.StartedAt - TimeSpan.FromSeconds(5), updated.StartedAt);
        Assert.True(updated.LastSeenAt > updated.StartedAt);
    }

    [RequiresSqlServerFact]
    public async Task A_node_that_stops_heartbeating_falls_out_of_the_alive_list()
    {
        var registry = fixture.Resolve<IClusterNodeRegistry>();
        var nodeId = NewNodeId();

        await registry.UpsertHeartbeatAsync(nodeId, "app-02", 7443, "0.1.0", NodeRole.Api, CancellationToken.None);
        Assert.Single(await Alive(registry, nodeId));

        // Default window is 15 s.
        await AgeAsync(nodeId, TimeSpan.FromSeconds(20));
        Assert.Empty(await Alive(registry, nodeId));

        // ...but the row is still there, and a wider window still sees it.
        Assert.Single(await Alive(registry, nodeId, TimeSpan.FromMinutes(5)));

        // A fresh heartbeat brings it back.
        await registry.UpsertHeartbeatAsync(nodeId, "app-02", 7443, "0.1.0", NodeRole.Api, CancellationToken.None);
        Assert.Single(await Alive(registry, nodeId));
    }

    [RequiresSqlServerFact]
    public async Task Removing_a_node_is_idempotent()
    {
        var registry = fixture.Resolve<IClusterNodeRegistry>();
        var nodeId = NewNodeId();

        await registry.UpsertHeartbeatAsync(nodeId, "app-03", 7443, "0.1.0", NodeRole.Worker, CancellationToken.None);
        Assert.Single(await Alive(registry, nodeId));

        Assert.True(await registry.RemoveAsync(nodeId, CancellationToken.None));
        Assert.Empty(await Alive(registry, nodeId, TimeSpan.FromDays(1)));
        Assert.False(await registry.RemoveAsync(nodeId, CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task Concurrent_first_heartbeats_of_one_node_do_not_collide()
    {
        var registry = fixture.Resolve<IClusterNodeRegistry>();
        var nodeId = NewNodeId();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            registry.UpsertHeartbeatAsync(
                nodeId, "app-04", 7443 + i, "0.1.0", NodeRole.Api, CancellationToken.None))));

        Assert.Single(await Alive(registry, nodeId));
    }

    /// <summary>Moves both timestamps of the row back by <paramref name="age"/> (the database clock keeps running).</summary>
    private async Task AgeAsync(string nodeId, TimeSpan age)
    {
        int affected = await fixture.ScalarAsync<int>(
            """
            UPDATE dbo.cluster_nodes
               SET started_at = DATEADD(millisecond, -@ms, started_at), last_seen_at = DATEADD(millisecond, -@ms, last_seen_at)
             WHERE node_id = @node_id;
            SELECT @@ROWCOUNT;
            """,
            CancellationToken.None,
            new SqlParameter("@ms", (int)age.TotalMilliseconds),
            new SqlParameter("@node_id", nodeId));
        Assert.Equal(1, affected);
    }

    private static string NewNodeId() => "node-" + Guid.NewGuid().ToString("N")[..8];

    private static async Task<IReadOnlyList<ClusterNodeInfo>> Alive(
        IClusterNodeRegistry registry,
        string nodeId,
        TimeSpan? maxAge = null)
    {
        var nodes = await registry.ListAliveAsync(maxAge, CancellationToken.None);
        return nodes.Where(n => n.NodeId == nodeId).ToArray();
    }
}
