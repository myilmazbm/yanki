using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Yanki.IntegrationTests.Host;
using Yanki.Media.LiveKit;

namespace Yanki.IntegrationTests.Operations;

/// <summary>
/// The series <c>media.nodes_healthy</c> is a gauge that every node with the instrument reports each minute. Only an api
/// node probes the media nodes, so only an api node may have it: a row of 0 from a worker or a search node would look like
/// a media outage.
/// </summary>
public sealed class MediaSeriesRoleTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "media-series-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => RoleHost.DeleteDataDirectory(_dataDirectory);

    [Theory]
    [InlineData("api", true)]
    [InlineData("worker", false)]
    [InlineData("search", false)]
    public async Task Only_an_api_node_reports_the_healthy_media_nodes(string roles, bool reports)
    {
        await using WebApplication app = RoleHost.Build(
            roles,
            _dataDirectory,
            "Yanki:Server:PublicUrl=http://127.0.0.1:1",
            "Yanki:Media:Nodes:0:Name=media-1",
            "Yanki:Media:Nodes:0:Url=http://127.0.0.1:1");
        await app.StartAsync();
        try
        {
            // Of this node's own meters only: other tests run nodes in this process at the same time.
            IMeterFactory meters = app.Services.GetRequiredService<IMeterFactory>();
            var values = new List<int>();
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument.Name == LiveKitMetrics.NodesHealthy)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<int>((_, value, _, _) => values.Add(value));
            listener.Start();
            listener.RecordObservableInstruments();

            Assert.Equal(reports ? [0] : [], values);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
