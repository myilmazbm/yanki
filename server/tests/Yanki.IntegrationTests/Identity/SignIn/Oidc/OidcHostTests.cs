using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Diagnostics;
using Yanki.IntegrationTests.Host;
using Yanki.Server;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>
/// The OIDC area inside the real composition root: a production node without the shared key ring starts,
/// and its OIDC endpoints answer 503 instead of starting sign-ins that another node could not finish.
/// </summary>
public sealed class OidcHostTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N"));

    static OidcHostTests() => YankiTestEnvironment.Ensure();

    public OidcHostTests() => System.IO.Directory.CreateDirectory(_dataDirectory);

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover empty temp directory is harmless.
        }
    }

    [Fact]
    public async Task A_production_node_without_the_shared_key_ring_starts_with_the_oidc_sign_in_off()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: null,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Realtime:AllowDevTokens=false",
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Server:Certificate:Source=DevCert",
                "Yanki:Server:PublicUrl=https://yanki.test",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        builder.WebHost.UseTestServer();
        Modules.AddModules(builder);

        await using var app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        await app.StartAsync(cts.Token);

        try
        {
            using HttpClient http = app.GetTestServer().CreateClient();
            foreach (string path in new[]
                     {
                         $"/api/v1/auth/oidc/{Guid.NewGuid()}/start",
                         "/api/v1/auth/oidc/callback?code=x&state=y",
                         "/api/v1/auth/oidc/sources",
                     })
            {
                using HttpResponseMessage response = await http.GetAsync(new Uri(path, UriKind.Relative), cts.Token);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.False(response.Headers.Contains("Set-Cookie"));
            }

            IDoctorCheck doctor = app.Services.GetServices<IDoctorCheck>().Single(static c => c.Name == "oidc");
            Assert.Equal("oidc", doctor.Name);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }
}
