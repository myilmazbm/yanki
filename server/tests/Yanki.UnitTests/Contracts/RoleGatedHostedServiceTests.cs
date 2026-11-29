using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Hosting;

namespace Yanki.UnitTests.Contracts;

/// <summary>A gated service must not even be constructed on a node without the role (its dependencies may not exist there).</summary>
public sealed class RoleGatedHostedServiceTests
{
    [Theory]
    [InlineData(NodeRole.Api, true)]
    [InlineData(NodeRole.All, true)]
    [InlineData(NodeRole.Worker, false)]
    [InlineData(NodeRole.Search | NodeRole.PushRelay, false)]
    public async Task The_inner_service_starts_only_with_the_role(NodeRole nodeRoles, bool expected)
    {
        var services = new ServiceCollection();
        services.AddSingleton<INodeInfo>(new FixedNode(nodeRoles));
        services.AddHostedServiceForRole<CountingService>(NodeRole.Api);
        services.AddHostedServiceForRole<CountingService>(NodeRole.Api);
        await using ServiceProvider provider = services.BuildServiceProvider();

        IHostedService gate = Assert.Single(provider.GetServices<IHostedService>());
        await gate.StartAsync(CancellationToken.None);
        await gate.StopAsync(CancellationToken.None);

        Assert.Equal(expected ? 1 : 0, CountingService.Constructed.Value);
        Assert.Equal(expected ? 1 : 0, CountingService.Started.Value);
    }

    private sealed class CountingService : IHostedService
    {
        public static readonly AsyncLocal<int> Constructed = new();
        public static readonly AsyncLocal<int> Started = new();

        public CountingService() => Constructed.Value++;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started.Value++;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedNode(NodeRole roles) : INodeInfo
    {
        public string NodeId => "node-a";

        public NodeRole Roles => roles;

        public string Version => "0.0.0";

        public string HostName => "host-a";

        public DateTimeOffset StartedAt => DateTimeOffset.UnixEpoch;
    }
}
