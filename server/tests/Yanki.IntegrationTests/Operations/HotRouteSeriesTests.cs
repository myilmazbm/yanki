using Yanki.Core.Domain;
using Yanki.Core.Operations;
using Yanki.IntegrationTests.Chat;
using Yanki.Server.Diagnostics.Metrics;

namespace Yanki.IntegrationTests.Operations;

/// <summary>
/// P20 (the m3-ops entry): the hot HTTP routes have their own minute series, read from the request duration the web host
/// records per request and told apart by its route template. Pins that the templates the catalog names are the ones the
/// host reports, so a renamed route cannot leave a series silently empty.
/// </summary>
public sealed class HotRouteSeriesTests(ChatHostFixture host) : IClassFixture<ChatHostFixture>
{
    [Fact]
    public async Task Sync_and_the_history_page_each_land_in_their_own_series()
    {
        using var collector = new MinuteMetricsCollector(MinuteSeriesCatalog.All);
        collector.Start();
        Guid user = host.Store.AddUser();
        Guid conversation = host.Store.AddConversation(ConversationType.Group, "g", user);
        using HttpClient client = host.Client(user);

        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/sync")).Status);
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{conversation:D}/messages")).Status);

        IReadOnlyList<MetricRow> rows = collector.Rotate(DateTime.UtcNow, "node");
        Assert.Contains(rows, static r => r.Name == "http.request_ms{route=/api/v1/sync}" && r.Count >= 1);
        Assert.Contains(rows, static r => r.Name == "http.request_ms{route=/api/v1/conversations/{id}/messages}" && r.Count >= 1);
    }
}
