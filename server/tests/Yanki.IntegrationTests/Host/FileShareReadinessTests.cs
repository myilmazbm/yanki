using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Files;
using Yanki.Files;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// M4 exit criterion 10 through the real host: with the file share gone an <c>api</c> node stays ready (degraded, 200),
/// so the load balancer keeps sending it chat. The files module is added the way <c>Modules.AddModules</c> will add it.
/// </summary>
public sealed class FileShareReadinessTests
{
    [Fact]
    public async Task With_the_share_gone_the_node_stays_ready_as_degraded()
    {
        string missing = Path.Combine(Path.GetTempPath(), "yanki-tests", "no-share-" + Guid.NewGuid().ToString("N"));
        IConfiguration files = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Files:ShareUnc"] = missing,
                ["Yanki:Files:ShareProbeIntervalSeconds"] = "5",
            })
            .Build();

        await using var factory = new YankiApplicationFactory();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddYankiFiles(files)));
        using HttpClient client = host.CreateClient();

        // The monitor probes once at start.
        IFileShareStatus status = host.Services.GetRequiredService<IFileShareStatus>();
        for (int i = 0; i < 100 && status.State != FileShareState.Unavailable; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(FileShareState.Unavailable, status.State);

        using HttpResponseMessage response = await client.GetAsync(new Uri("/readyz", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Degraded", document.RootElement.GetProperty("status").GetString());
        JsonElement share = document.RootElement.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("name").GetString() == FileShareHealthCheck.Name);
        Assert.Equal("Degraded", share.GetProperty("status").GetString());
        Assert.False(Directory.Exists(missing));
    }
}
