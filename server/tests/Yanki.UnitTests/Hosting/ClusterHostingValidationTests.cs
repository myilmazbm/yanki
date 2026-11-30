using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Data;
using Yanki.Server.Hosting;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// The catch-up margin rests on the SQL timeouts (docs/protocol.md "Mesh (M2)"): the shipped defaults must
/// satisfy the rule, and a configuration that breaks it must not start.
/// </summary>
public sealed class ClusterHostingValidationTests
{
    private const string Configured = "Server=sql.corp.example;Database=Yanki;Integrated Security=true";

    private static readonly HostingPlan MeshNode = new(NodeRole.Api, MeshListener: true, ClusterOptions.DefaultMeshPort);

    [Fact]
    public void Pool_defaults_fill_only_what_the_operator_left_out()
    {
        var single = new SqlConnectionStringBuilder(SqlConnectionPoolDefaults.Apply(Configured, meshNode: false));
        Assert.Equal(SqlConnectionPoolDefaults.DefaultMaxPoolSize, single.MaxPoolSize);
        Assert.Equal(15, single.ConnectTimeout);
        Assert.Equal(PoolBlockingPeriod.NeverBlock, single.PoolBlockingPeriod);

        var mesh = new SqlConnectionStringBuilder(SqlConnectionPoolDefaults.Apply(Configured, meshNode: true));
        Assert.Equal(SqlConnectionPoolDefaults.MeshConnectTimeoutSeconds, mesh.ConnectTimeout);
        Assert.Equal(0, mesh.ConnectRetryCount);
        Assert.Equal(1, single.ConnectRetryCount);

        var explicitValues = new SqlConnectionStringBuilder(
            SqlConnectionPoolDefaults.Apply(Configured + ";Max Pool Size=100;Connection Timeout=15", meshNode: true));
        Assert.Equal(100, explicitValues.MaxPoolSize);
        Assert.Equal(15, explicitValues.ConnectTimeout);

        var blocking = new SqlConnectionStringBuilder(SqlConnectionPoolDefaults.Apply(Configured + ";Pool Blocking Period=AlwaysBlock", meshNode: true));
        Assert.Equal(PoolBlockingPeriod.AlwaysBlock, blocking.PoolBlockingPeriod);
    }

    [Fact]
    public void The_margin_must_exceed_command_timeout_plus_pool_wait_plus_skew()
    {
        // The shipped defaults: 5 s command timeout + 4 s pool wait + 0.5 s skew < 10 s margin.
        Assert.True(Validate(new ClusterOptions(), SqlConnectionPoolDefaults.Apply(Configured, meshNode: true)).Succeeded);

        // SqlClient's own 15 s pool wait does not fit the default margin...
        string slowPool = SqlConnectionPoolDefaults.Apply(Configured + ";Connect Timeout=15", meshNode: true);
        var failed = Validate(new ClusterOptions(), slowPool);
        Assert.True(failed.Failed);
        Assert.Contains("CatchUpMarginMs", failed.FailureMessage, StringComparison.Ordinal);

        // ...an unbounded one never does, and a margin raised above it does.
        Assert.True(Validate(new ClusterOptions { CatchUpMarginMs = 60_000 }, Configured + ";Connect Timeout=0").Failed);
        Assert.True(Validate(new ClusterOptions { CatchUpMarginMs = 21_000 }, slowPool).Succeeded);

        // Connect retries the operator sets join the window: 5 + 4 + 2 x (3 + 4) = 23 s, plus 0.5 s skew.
        string retrying = SqlConnectionPoolDefaults.Apply(Configured + ";Connect Retry Count=2;Connect Retry Interval=3", meshNode: true);
        Assert.True(Validate(new ClusterOptions { CatchUpMarginMs = 23_500 }, retrying).Failed);
        Assert.True(Validate(new ClusterOptions { CatchUpMarginMs = 23_501 }, retrying).Succeeded);

        // The mesh port must not be a client port.
        Assert.True(Validate(new ClusterOptions { MeshPort = 8443 }, SqlConnectionPoolDefaults.Apply(Configured, meshNode: true)).Failed);
    }

    [Fact]
    public void A_search_only_node_runs_the_mesh_listener_without_the_broadcast_rules()
    {
        var plan = new HostingPlan(NodeRole.Search, MeshListener: true, ClusterOptions.DefaultMeshPort);
        Assert.False(plan.JoinsBroadcast);
        Assert.True(MeshNode.JoinsBroadcast);

        // Neither the mesh pool defaults nor the catch-up margin: it publishes nothing and runs no catch-up.
        var services = new ServiceCollection();
        services.Configure<DatabaseOptions>(o => o.ConnectionString = Configured);
        SqlConnectionPoolDefaults.AddServices(services, plan);
        using ServiceProvider provider = services.BuildServiceProvider();
        var pooled = new SqlConnectionStringBuilder(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString);
        Assert.Equal(15, pooled.ConnectTimeout);
        Assert.Equal(1, pooled.ConnectRetryCount);
        Assert.True(Validate(new ClusterOptions(), Configured + ";Connect Timeout=15", plan).Succeeded);
    }

    private static ValidateOptionsResult Validate(ClusterOptions cluster, string connectionString, HostingPlan? plan = null)
    {
        cluster.Certificate = new CertificateOptions { Source = CertificateSource.Store, Thumbprint = new string('A', 40) };
        var validator = new ValidateClusterHosting(
            plan ?? MeshNode,
            Options.Create(new DatabaseOptions { ConnectionString = connectionString }),
            Options.Create(new ServerOptions { Urls = ["https://+:8443"] }));
        return validator.Validate(Options.DefaultName, cluster);
    }
}
