using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;
using Yanki.Media.Proxy;
using Yanki.Server.CallJobs;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.UnitTests.Operations;

/// <summary>
/// The call and media series of the administrator's Metrics screen, read from the product's own metric classes through the
/// product's catalog: a renamed instrument, tag or tag value would leave a series silently empty.
/// </summary>
public sealed class CallMinuteSeriesTests
{
    [Fact]
    public void Every_call_and_media_series_reads_the_instrument_the_product_writes()
    {
        using ServiceProvider services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        IMeterFactory meters = services.GetRequiredService<IMeterFactory>();
        var options = new MediaOptions
        {
            Nodes =
            [
                new MediaNodeOptions { Name = "media-1", Url = "http://127.0.0.1:1" },
                new MediaNodeOptions { Name = "media-2", Url = "http://127.0.0.1:2" },
            ],
        };
        var registry = new MediaNodeRegistry(Options.Create(options), TimeProvider.System, NullLogger<MediaNodeRegistry>.Instance);
        using var media = new LiveKitMetrics(meters, registry);
        using var proxy = new MediaProxyMetrics(meters);
        using var jobs = new CallJobsMetrics(meters);
        using var collector = new MinuteMetricsCollector(MinuteSeriesCatalog.All);
        collector.Start();

        registry.RecordProbe("media-1", failure: null);
        registry.RecordProbe("media-2", MediaNodeFailure.Unreachable);
        proxy.Opened(SignalRoute.Rtc);
        proxy.Opened(SignalRoute.Rtc);
        proxy.Opened(SignalRoute.Rtc);
        proxy.Closed();

        // Every way an upstream fails, once: only the two that mean "the media node could not be reached" count. "Upgrade"
        // is also an established socket reset at an ordinary hang-up.
        foreach (UpstreamError error in Enum.GetValues<UpstreamError>())
        {
            proxy.UpstreamFailed(error);
        }

        media.Placement("placed");
        media.Placement("moved");
        media.Placement("none");
        media.Refused("token_invalid");
        media.Refused("queue_full");
        jobs.Action("ring_expired", 5);
        jobs.Action("media_gone", 3);
        jobs.Action("unplaced_ended");
        jobs.Pass("ring", "ok");
        jobs.Pass("ring", "failed");
        jobs.Pass("reconcile", "overrun");

        Dictionary<string, double?> sums = collector.Rotate(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), "node-1")
            .Where(static r => r.Name.StartsWith("media.", StringComparison.Ordinal) || r.Name.StartsWith("calls.", StringComparison.Ordinal))
            .ToDictionary(static r => r.Name, static r => (double?)r.Sum, StringComparer.Ordinal);

        Assert.Equal(
            new Dictionary<string, double?>(StringComparer.Ordinal)
            {
                ["media.nodes_healthy"] = 1,
                ["media.signal_connections"] = 2,
                ["media.placements{result=none}"] = 1,
                ["media.proxy_failures"] = 2,
                ["media.webhook_refused"] = 2,
                ["calls.job_actions{action=media_gone}"] = 3,
                ["calls.job_actions{action=unplaced_ended}"] = 1,
                ["calls.job_passes_failed"] = 2,
            },
            sums);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_healthy_nodes_series_has_a_row_only_when_a_media_node_is_configured(bool configured)
    {
        using ServiceProvider services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var options = new MediaOptions
        {
            Nodes = configured ? [new MediaNodeOptions { Name = "media-1", Url = "http://127.0.0.1:1" }] : [],
        };
        var registry = new MediaNodeRegistry(Options.Create(options), TimeProvider.System, NullLogger<MediaNodeRegistry>.Instance);
        using var media = new LiveKitMetrics(services.GetRequiredService<IMeterFactory>(), registry);
        using var collector = new MinuteMetricsCollector(MinuteSeriesCatalog.All);
        collector.Start();
        registry.RecordProbe("media-1", MediaNodeFailure.Unreachable);

        double?[] rows = [.. collector.Rotate(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), "node-1")
            .Where(static r => r.Name == "media.nodes_healthy")
            .Select(static r => (double?)r.Sum)];

        // Calls that are off are no outage (no row); a configured node that is away is one (0).
        Assert.Equal(configured ? [0d] : [], rows);
    }
}
