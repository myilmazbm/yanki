using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Hosting;
using Yanki.Core.Operations;
using Yanki.Data;
using Yanki.Data.Operations;
using Yanki.Files.Scanning;
using Yanki.Realtime.Cluster;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// A long-running loop of the node ends only on the node's stop signal: a cancellation that is not the stop, or an
/// exception nobody expected, is a failed turn. One test per shape of loop; the catch-up's is <c>CatchUpLoopTests</c>.
/// </summary>
public sealed class LoopSurvivalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_loops_must_avoid_a_cancellation_that_is_not_the_stop_stops_the_whole_host(bool gated)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton<INodeInfo>(Node(NodeRole.Api));
        if (gated)
        {
            builder.Services.AddHostedServiceForRole<Cancelled>(NodeRole.Api);
        }
        else
        {
            builder.Services.AddHostedService<Cancelled>();
        }

        using IHost host = builder.Build();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(stopping.SetResult);

        await host.StartAsync();
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(10)); // nobody asked for it

        // The generic host rethrows a directly registered service's failure from its stop; the gate has logged it.
        Exception? thrown = await Record.ExceptionAsync(() => host.StopAsync());
        Assert.True(thrown is null or OperationCanceledException or AggregateException, thrown?.ToString());
    }

    [Fact]
    public async Task The_node_record_heartbeat_goes_on_after_a_cancellation_that_is_not_the_stop()
    {
        var time = new FakeTimeProvider();
        var registry = new CancellingRegistry();
        await using ServiceProvider services = new ServiceCollection().AddSingleton<IClusterNodeRegistry>(registry).BuildServiceProvider();
        var options = new ClusterOptions();
        using var record = new NodeRecordService(services, Options.Create(options), Node(NodeRole.All), time, NullLogger<NodeRecordService>.Instance);

        await record.StartAsync(CancellationToken.None);
        await UntilAsync(() => registry.Heartbeats == 1);
        await Task.Delay(100);
        Assert.Equal(1, registry.Heartbeats); // a failed turn waits for the next tick

        for (int beat = 2; beat <= 3; beat++)
        {
            time.Advance(TimeSpan.FromMilliseconds(options.NodeHeartbeatIntervalMs));
            await UntilAsync(() => registry.Heartbeats == beat);
        }

        await record.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(registry.Removed);
    }

    [Fact]
    public async Task The_file_check_keeps_claiming_and_maintaining_while_every_queue_call_is_cancelled_and_stops_when_told()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        NodeInfo node = Node(NodeRole.Worker);
        IJobQueue jobs = DispatchProxy.Create<IJobQueue, CancellingJobs>();
        var calls = (CancellingJobs)(object)jobs;
        IOptions<FilesOptions> options = Options.Create(new FilesOptions { ScanWithAmsi = false, ScannerProofAutomatic = false });
        await using ServiceProvider services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<IAttachmentVerdictWriter>(new NoWriter())
            .BuildServiceProvider();
        var watch = new ScanCallWatch(time, node, services.GetRequiredService<IMeterFactory>());
        var sql = new SqlConnectionSource(Options.Create(RefusedDatabase()));
        var store = new FileCheckStore(sql);
        var processor = new FileCheckProcessor(
            store, null!, null!, new ScannerProofStore(sql), null!, options, node, time, watch, services, NullLogger<FileCheckProcessor>.Instance);
        var log = new Events<FileCheckWorker>();
        using var worker = new FileCheckWorker(processor, store, jobs, options, node, time, FileCheckTimings.Default, watch, log);

        await worker.StartAsync(CancellationToken.None);
        await UntilAsync(() => calls.Count(nameof(IJobQueue.ClaimAsync)) == 1 && calls.Count(nameof(IJobQueue.RequeueStaleAsync)) == 1);
        await Task.Delay(100);
        Assert.Equal((1, 1), (calls.Count(nameof(IJobQueue.ClaimAsync)), calls.Count(nameof(IJobQueue.RequeueStaleAsync)))); // no spin

        // More failed claims than there are scan slots: a failed claim gives its slot back.
        await UntilAsync(
            () => calls.Count(nameof(IJobQueue.ClaimAsync)) > FileCheckWorker.MaxConcurrentChecks + 1 && calls.Count(nameof(IJobQueue.RequeueStaleAsync)) >= 3,
            () => time.Advance(FileCheckTimings.Default.PollInterval));
        Assert.False(worker.ExecuteTask!.IsCompleted);
        Assert.True(log.Count(4306) >= 4);

        await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task The_retention_sweep_goes_on_after_a_failure_that_is_not_SQL_Servers()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var log = new Events<RetentionSweeper>();
        var options = new OperationsOptions();
        using var sweeper = new RetentionSweeper(new SqlOperationsStore(new SqlConnectionSource(Options.Create(RefusedDatabase()))), Options.Create(options), time, log);

        await sweeper.StartAsync(CancellationToken.None);
        // Five tables, each logged once per sweep: the first sweep two minutes after the start, the next at the interval.
        await UntilAsync(() => log.Count(3804) == 5, () => time.Advance(TimeSpan.FromMinutes(1)));
        await UntilAsync(() => log.Count(3804) >= 10, () => time.Advance(TimeSpan.FromMinutes(options.RetentionSweepIntervalMinutes)));

        await sweeper.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(sweeper.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_batch_of_client_errors_that_keeps_failing_unexpectedly_is_given_up_and_the_writer_goes_on()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var log = new Events<ClientErrorWriter>();
        var queue = new ClientErrorSink();
        using var writer = new ClientErrorWriter(queue, new SqlOperationsStore(new SqlConnectionSource(Options.Create(RefusedDatabase()))), time, log);
        DateTime at = time.GetUtcNow().UtcDateTime;
        Assert.True(queue.TryAccept(new ClientErrorReport(Guid.NewGuid(), Guid.NewGuid(), at, at, DevicePlatform.Web, null, ClientErrorKinds.Unhandled, "m", null, null)));

        await writer.StartAsync(CancellationToken.None);
        await UntilAsync(() => log.Count(3806) == 1);
        await Task.Delay(100);
        Assert.Equal(1, log.Count(3806)); // it waits before the next attempt

        // 5 attempts: four kept, the fifth gives the batch up.
        await UntilAsync(() => log.Count(3802) == 1, () => time.Advance(TimeSpan.FromSeconds(5)));
        Assert.Equal(4, log.Count(3806));

        await writer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(writer.ExecuteTask!.IsCompletedSuccessfully);
    }

    /// <summary>
    /// A database whose every open fails at once, before any network, with an <see cref="ArgumentException"/>: SqlClient
    /// refuses the two settings together. Not a failure the stores translate.
    /// </summary>
    private static DatabaseOptions RefusedDatabase() => new()
    {
        ConnectionString = "Server=sql.corp.example;Database=yanki;Integrated Security=true;MultiSubnetFailover=true;Failover Partner=sql2.corp.example",
    };

    private static NodeInfo Node(NodeRole roles) =>
        NodeInfo.Create(new NodeOptions { Id = "loop-test", Roles = roles == NodeRole.All ? "all" : roles.ToString().ToLowerInvariant() }, TimeProvider.System);

    private static async Task UntilAsync(Func<bool> condition, Action? step = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the loop's next turn.");
            step?.Invoke();
            await Task.Delay(10);
        }
    }

    private sealed class Cancelled : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new OperationCanceledException("a time limit of its own");
        }
    }

    /// <summary>The first two heartbeats end in a cancellation nobody asked for.</summary>
    private sealed class CancellingRegistry : IClusterNodeRegistry
    {
        private int _heartbeats;

        public int Heartbeats => Volatile.Read(ref _heartbeats);

        public bool Removed { get; private set; }

        public Task UpsertHeartbeatAsync(string nodeId, string hostName, int grpcPort, string version, NodeRole roles, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _heartbeats) <= 2 ? Task.FromException(new OperationCanceledException()) : Task.CompletedTask;

        public Task<IReadOnlyList<ClusterNodeInfo>> ListAliveAsync(TimeSpan? maxAge = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ClusterNodeInfo>>([]);

        public Task<bool> RemoveAsync(string nodeId, CancellationToken cancellationToken = default)
        {
            Removed = true;
            return Task.FromResult(true);
        }
    }

    /// <summary>A job queue whose every call ends in a cancellation nobody asked for; counts the calls.</summary>
    public class CancellingJobs : DispatchProxy
    {
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

        public int Count(string method) => _calls.GetValueOrDefault(method);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _calls.AddOrUpdate(targetMethod!.Name, 1, static (_, n) => n + 1);
            throw new OperationCanceledException();
        }
    }

    private sealed class NoWriter : IAttachmentVerdictWriter
    {
        public Task<VerdictPublication?> WriteAsync(AttachmentVerdict verdict, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Events<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<int> _ids = new();

        public int Count(int id) => _ids.Count(i => i == id);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _ids.Enqueue(eventId.Id);
    }
}
