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

    [Fact]
    public async Task A_faulted_background_service_stops_the_host_and_a_cancellation_at_stop_does_not()
    {
        var lifetime = new RecordingLifetime();
        var services = new ServiceCollection();
        services.AddSingleton<INodeInfo>(new FixedNode(NodeRole.Api));
        services.AddSingleton<IHostApplicationLifetime>(lifetime);
        services.AddHostedServiceForRole<FailingService>(NodeRole.Api);
        services.AddHostedServiceForRole<WaitingService>(NodeRole.Api);
        await using ServiceProvider provider = services.BuildServiceProvider();
        IHostedService[] gates = [.. provider.GetServices<IHostedService>()];
        var failing = gates.OfType<RoleGatedHostedService<FailingService>>().Single();
        var waiting = gates.OfType<RoleGatedHostedService<WaitingService>>().Single();
        await failing.StartAsync(CancellationToken.None);
        await waiting.StartAsync(CancellationToken.None);
        await failing.Watch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, lifetime.StopRequests);

        await waiting.StopAsync(CancellationToken.None);
        await waiting.Watch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, lifetime.StopRequests);
    }

    private sealed class FailingService : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }
    }

    private sealed class WaitingService : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        private int _stopRequests;

        public int StopRequests => Volatile.Read(ref _stopRequests);

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Interlocked.Increment(ref _stopRequests);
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
