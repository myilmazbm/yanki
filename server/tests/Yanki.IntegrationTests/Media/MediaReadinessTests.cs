using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Host;
using Yanki.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Media;

/// <summary>
/// M5 exit line 12 (T6) through the real host: with no healthy media node an api node stays ready (degraded, 200), so the
/// load balancer keeps sending it chat (calls answer 503: no node takes a room, LiveKitTests).
/// </summary>
public sealed class MediaReadinessTests
{
    [Fact]
    public async Task With_every_media_node_dead_the_node_stays_ready_as_degraded()
    {
        using var livekit = new FakeLiveKit();
        FakeLiveKitNode dead = livekit.AddNode("media-gone", new MediaNodeKey("APIgone", "secret-of-the-gone-node-0123456789abcdef"));
        dead.Die();

        await using var factory = new YankiApplicationFactory();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // The lead's Modules line (m5-integration) is not on this branch: the module is added here, over the fake.
            services.RemoveAll<LiveKitTransport>();
            services.AddSingleton(livekit.Transport());
            services.AddSingleton<Yanki.Core.Calls.ICallStore>(new CallStoreStub());
            services.AddYankiMedia();
            services.PostConfigure<MediaOptions>(options =>
                options.Nodes = [new MediaNodeOptions { Name = dead.Name, Url = dead.Address.ToString() }]);
        }));
        using HttpClient client = host.CreateClient();

        await host.Services.GetRequiredService<MediaNodeProber>().ProbeAllAsync(CancellationToken.None);
        Assert.False(Assert.Single(host.Services.GetRequiredService<MediaNodeRegistry>().Snapshot()).Healthy);

        using JsonDocument document = JsonDocument.Parse(await Readiness.WaitAsync(client));
        Assert.Equal("Degraded", document.RootElement.GetProperty("status").GetString());
        JsonElement media = document.RootElement.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("name").GetString() == MediaHealthCheck.Name);
        Assert.Equal("Degraded", media.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_node_address_that_answers_but_is_not_LiveKits_room_service_is_not_healthy()
    {
        // A path in the address: the fake answers 404 "bad_route" there, as Twirp does (or a web server's 404 page would).
        using var livekit = new FakeLiveKit();
        FakeLiveKitNode node = livekit.AddNode("media-misrouted", new MediaNodeKey("APImis", "secret-of-the-misrouted-node-0123456789ab"));

        await using var factory = new YankiApplicationFactory();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<LiveKitTransport>();
            services.AddSingleton(livekit.Transport());
            services.AddSingleton<Yanki.Core.Calls.ICallStore>(new CallStoreStub());
            var keys = new InMemoryKeys();
            keys.Set(node.Name, node.Key);
            services.RemoveAll<IMediaNodeKeyStore>();
            services.AddSingleton<IMediaNodeKeyStore>(keys);
            services.AddYankiMedia();
            services.PostConfigure<MediaOptions>(options =>
                options.Nodes = [new MediaNodeOptions { Name = node.Name, Url = new Uri(node.Address, "wrong/").ToString() }]);
        }));

        await host.Services.GetRequiredService<MediaNodeProber>().ProbeAllAsync(CancellationToken.None);
        MediaNodeRegistry registry = host.Services.GetRequiredService<MediaNodeRegistry>();
        Assert.False(registry.IsHealthy(node.Name));
        Assert.Equal(MediaNodeFailure.NotLiveKit, registry.LastFailure(node.Name));
    }
}
