using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Yanki.Core.Hosting;
using Yanki.Core.Operations;
using Yanki.Server.Cli;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.UnitTests.Operations;

/// <summary>
/// The minute listener (T11): the catalog fits the column and its closed sets, a minute's row folds the right
/// measurements, and the exit code monitor tells a failed background service from a requested stop.
/// </summary>
public sealed class MinuteMetricsTests
{
    private static readonly DateTime Bucket = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void The_catalog_is_a_closed_set_of_short_unique_names()
    {
        // The collector refuses a name over 64 characters, a non-ASCII name and a duplicate.
        using var collector = new MinuteMetricsCollector(MinuteSeriesCatalog.All);
        Assert.InRange(MinuteSeriesCatalog.All.Count, 1, 64);
        Assert.All(MinuteSeriesCatalog.All, static s => Assert.False(string.IsNullOrWhiteSpace(s.Reason)));
        Assert.Throws<ArgumentException>(() => new MinuteMetricsCollector(
            [new MinuteSeries(new string('a', 65), "m", "i", MinuteSeriesKind.Total, "r")]));
    }

    [Fact]
    public void A_minute_folds_only_the_matching_measurements_and_starts_over()
    {
        string meterName = "Yanki.Test." + Guid.NewGuid().ToString("N");
        using var meter = new Meter(meterName);
        Histogram<double> duration = meter.CreateHistogram<double>("duration");
        Counter<long> errors = meter.CreateCounter<long>("errors");
        UpDownCounter<long> open = meter.CreateUpDownCounter<long>("open");
        using var collector = new MinuteMetricsCollector(
        [
            new("d{type=a}", meterName, "duration", MinuteSeriesKind.Distribution, "r", "type", static v => v is "a"),
            new("e", meterName, "errors", MinuteSeriesKind.Total, "r", "code", static v => v is not "ok"),
            new("o", meterName, "open", MinuteSeriesKind.Level, "r"),
        ]);
        collector.Start();

        for (int i = 1; i <= 100; i++)
        {
            duration.Record(i, new KeyValuePair<string, object?>("type", "a"));
        }

        duration.Record(10_000, new KeyValuePair<string, object?>("type", "b"));
        errors.Add(1, new KeyValuePair<string, object?>("code", "ok"));
        errors.Add(2, new KeyValuePair<string, object?>("code", "NotFound"));
        open.Add(5);
        open.Add(-2);

        IReadOnlyList<MetricRow> rows = collector.Rotate(Bucket, "node-1");

        MetricRow d = Assert.Single(rows, static r => r.Name == "d{type=a}");
        Assert.Equal((100L, 5050d, 1d, 100d), (d.Count, d.Sum, d.Min, d.Max));
        Assert.InRange(d.P50!.Value, 47, 53);  // the buckets are within ~6 %
        Assert.InRange(d.P99!.Value, 94, 100);
        Assert.Equal((Bucket, "node-1"), (d.Bucket, d.NodeId));
        Assert.Equal(2d, Assert.Single(rows, static r => r.Name == "e").Sum);
        MetricRow o = Assert.Single(rows, static r => r.Name == "o");
        Assert.Equal((3d, 0d, 5d), (o.Sum, o.Min, o.Max));

        // The next minute: no measurement, no distribution or total row; the level carries over.
        IReadOnlyList<MetricRow> quiet = collector.Rotate(Bucket.AddMinutes(1), "node-1");
        MetricRow level = Assert.Single(quiet);
        Assert.Equal(("o", 3d, 3d, 3d, 0L), (level.Name, level.Sum, level.Min, level.Max, level.Count));
    }

    [Fact]
    public async Task A_failed_background_service_turns_into_a_non_zero_exit_code()
    {
        Assert.Equal(ExitCode.Success, await ExitCodeAfterStopAsync(fault: null));
        Assert.Equal(ExitCode.ServiceFailed, await ExitCodeAfterStopAsync(new InvalidOperationException("broken on purpose")));

        // A cancellation nobody asked for ends the task Canceled, not Faulted; the gate stops the host for it all the same.
        Assert.Equal(ExitCode.ServiceFailed, await ExitCodeAfterStopAsync(new OperationCanceledException("cancelled on purpose")));
    }

    private static async Task<int> ExitCodeAfterStopAsync(Exception? fault)
    {
        bool fail = fault is not null;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostApplicationLifetime, TestLifetime>();
        services.AddSingleton<INodeInfo>(new TestNode());
        services.AddSingleton(new Failing(fault));
        services.AddHostedServiceForRole<Failing>(NodeRole.Api);
        services.AddSingleton<HostExitMonitor>();
        services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<HostExitMonitor>());
        await using ServiceProvider provider = services.BuildServiceProvider();

        var lifetime = (TestLifetime)provider.GetRequiredService<IHostApplicationLifetime>();
        IHostedService[] hosted = [.. provider.GetServices<IHostedService>()];
        foreach (IHostedService service in hosted)
        {
            await service.StartAsync(CancellationToken.None);
        }

        // A failing service stops the host itself (through the role gate); a healthy one is stopped from outside.
        if (!fail)
        {
            lifetime.StopApplication();
        }

        await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (IHostedService service in hosted.Reverse())
        {
            await service.StopAsync(CancellationToken.None);
        }

        return provider.GetRequiredService<HostExitMonitor>().ExitCode;
    }

    private sealed class Failing(Exception? fault) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            if (fault is not null)
            {
                throw fault;
            }

            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
    }

    private sealed class TestLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new();
        private readonly CancellationTokenSource _stopping = new();
        private readonly CancellationTokenSource _stopped = new();

        public CancellationToken ApplicationStarted => _started.Token;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => _stopped.Token;

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void StopApplication()
        {
            _stopping.Cancel();
            Stopped.TrySetResult();
        }

        public void Dispose()
        {
            _started.Dispose();
            _stopping.Dispose();
            _stopped.Dispose();
        }
    }

    private sealed class TestNode : INodeInfo
    {
        public string NodeId => "node-1";

        public NodeRole Roles => NodeRole.All;

        public string Version => "0";

        public string HostName => "host";

        public DateTimeOffset StartedAt => DateTimeOffset.UnixEpoch;
    }
}
