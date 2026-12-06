using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Server;
using Yanki.Server.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Composes the host the way the commands do (<c>serve</c>, <c>doctor</c>) with settings the shared
/// test environment does not cover: a production node without development tokens, and a database
/// that does not exist yet.
/// </summary>
public sealed class HostCompositionTests : IDisposable
{
    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N"));

    static HostCompositionTests() => YankiTestEnvironment.Ensure();

    public HostCompositionTests() => Directory.CreateDirectory(_dataDirectory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover empty temp directory is harmless.
        }
    }

    [Fact]
    public async Task Production_node_composes_like_serve_with_the_real_session_authenticator()
    {
        // With dev tokens off a production node must build and map /ws, not fail at startup, and its
        // authenticator is the real one of the sessions area (m1-sessions), never the realtime
        // module's fail-closed or development fallback. Start-up validation (ValidateComposition) refuses
        // those fallbacks and resolves the realtime seams, so a missing registration fails here.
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
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = _dataDirectory,
        };

        // The same sequence as ServeCommand, up to (not including) StartAsync.
        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        builder.Services.AddHostedService<DrainHostedService>();

        await using var app = builder.Build();
        Assert.Equal("Production", app.Environment.EnvironmentName);

        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);

        Assert.IsType<Yanki.Identity.Sessions.SessionAuthenticator>(app.Services.GetRequiredService<ISessionAuthenticator>());

        // ValidateStartup resolved the M2 seams; they are the real implementations, not test doubles or fallbacks.
        Assert.IsType<Yanki.Realtime.Hub.Delivery.LocalDelivery>(app.Services.GetRequiredService<Yanki.Realtime.Contracts.IHubDelivery>());
        Assert.IsType<Yanki.Realtime.Hub.Delivery.MemberCache>(app.Services.GetRequiredService<Yanki.Core.Conversations.IConversationMembership>());
        Assert.IsType<Yanki.Data.Chat.SqlChatMessageWriter>(app.Services.GetRequiredService<Yanki.Core.Data.IChatMessageWriter>());
        Assert.IsType<Yanki.Data.Chat.SqlDeliveryReader>(app.Services.GetRequiredService<Yanki.Core.Data.IDeliveryReader>());
    }

    [Fact]
    public async Task A_worker_node_without_the_verdict_writer_stops_at_start_and_not_at_the_first_file()
    {
        // The node above (all roles) resolves the file seams of both lists; here one is missing on a worker-only node.
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: "worker",
            Urls: ["http://127.0.0.1:0"],
            Settings: ["Yanki:Database:MigrateOnStartup=false", "Yanki:Server:AllowInsecureHttp=true"],
            HostSettings: ["--environment", "Development"])
        {
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        builder.Services.RemoveAll<IAttachmentVerdictWriter>();
        await using var app = builder.Build();

        var failure = Assert.Throws<YankiStartupException>(() => YankiHostFactory.ValidateComposition(app));
        Assert.Contains(nameof(IAttachmentVerdictWriter), failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mesh_node_builds_without_loading_a_certificate_and_validation_reports_it()
    {
        // Every command builds the host (doctor, config validate, migrate, admin). Building must not bind Kestrel:
        // binding loads the mesh certificate and, on an https client url with DevCert, makes Kestrel look for the
        // development certificate, so a broken certificate (or an expired developer certificate on the machine)
        // used to end the command with an unexplained stack trace before any validation ran.
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: "api",
            Urls: ["https://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Server:Certificate:Source=DevCert",
                "Yanki:Cluster:Enabled=true",
                $"Yanki:Cluster:MeshPort={RoleHost.FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture)}",
                "Yanki:Cluster:Certificate:Source=Pfx",
                $"Yanki:Cluster:Certificate:PfxPath={Path.Combine(_dataDirectory, "missing.pfx")}",
                $"Yanki:Cluster:AllowedPeerThumbprints:0={new string('A', 40)}",
            ],
            HostSettings: ["--environment", "Development"])
        {
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        var failure = Assert.Throws<YankiStartupException>(() => YankiHostFactory.ValidateMesh(app));
        Assert.Contains("missing.pfx", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevCert_on_an_https_url_without_a_development_certificate_names_the_setting()
    {
        // Kestrel would look for the development certificate while binding and fail with an exception that names no
        // setting; serve refuses first (exit code 3), and doctor reports the same refusal as an error. The probe is
        // replaced, so the result does not depend on the certificates of the account running the test.
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: "api",
            Urls: ["https://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Server:Certificate:Source=DevCert",
            ],
            HostSettings: ["--environment", "Development"])
        {
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        builder.Services.AddSingleton(new DevelopmentCertificateProbe(_ => false));
        await using var app = builder.Build();

        var failure = Assert.Throws<YankiStartupException>(() => YankiHostFactory.ValidateStartup(app));
        Assert.StartsWith("Yanki:Server:Certificate:Source is 'DevCert'", failure.Message, StringComparison.Ordinal);

        var check = app.Services.GetServices<IDoctorCheck>().Single(check => check.Name == "certificate");
        var result = await check.RunAsync(CancellationToken.None);
        Assert.Equal(DoctorSeverity.Error, result.Severity);
        Assert.Equal(failure.Message, result.Message);
    }

    [RequiresSqlServerFact]
    public async Task Doctor_reports_a_missing_database_well_inside_the_check_timeout()
    {
        // A fresh machine before 'yanki migrate': the server is reachable, the database is not
        // there. SqlClient's connect retry (10 s by default) used to outlast the check timeout.
        var server = Environment.GetEnvironmentVariable(YankiDatabaseFixture.ServerVariable);
        var missing = new SqlConnectionStringBuilder
        {
            DataSource = string.IsNullOrWhiteSpace(server) ? YankiDatabaseFixture.DefaultServer : server,
            InitialCatalog = "yanki_missing_" + Guid.NewGuid().ToString("N"),
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Encrypt = false,
        };

        var arguments = HostStartupArguments.Empty with
        {
            Settings =
            [
                $"Yanki:Database:ConnectionString={missing.ConnectionString}",
                "Yanki:Database:MigrateOnStartup=false",
            ],
            DataDirectory = _dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        var sql = app.Services.GetServices<IDoctorCheck>().Single(check => check.Name == "sql");
        var outcome = Assert.Single(await DoctorRunner.RunAsync([sql], TimeProvider.System, CancellationToken.None));

        Assert.Equal(DoctorSeverity.Error, outcome.Result.Severity);
        Assert.Contains("does not exist", outcome.Result.Message, StringComparison.Ordinal);
        Assert.Contains("run 'yanki migrate'", outcome.Result.Message, StringComparison.Ordinal);
        Assert.True(
            outcome.Elapsed < DoctorRunner.CheckTimeout / 2,
            $"The sql check took {outcome.Elapsed.TotalMilliseconds:0} ms.");
    }
}
