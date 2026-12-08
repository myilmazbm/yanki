using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Server;
using Yanki.Realtime.Cluster;
using Yanki.Server.Hosting;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Composes a node the way <c>yanki serve</c> does, with chosen roles and settings, on real Kestrel
/// endpoints. The database is an address that refuses connections at once: these tests look at what a
/// node opens, not at what it stores, and the background services only log their failed polls.
/// </summary>
internal static class RoleHost
{
    /// <summary>Settings every composed node gets; later entries of a test override them.</summary>
    private static readonly string[] BaseSettings =
    [
        "Yanki:Database:ConnectionString=Server=tcp:127.0.0.1,1;Database=yanki_unused;Integrated Security=true;Connect Timeout=1;Encrypt=false",
        "Yanki:Database:MigrateOnStartup=false",
        "Yanki:Server:AllowInsecureHttp=true",
        "Yanki:Server:Certificate:Source=DevCert",
        "Yanki:Server:DrainSeconds=0",
        "Yanki:Realtime:AllowDevTokens=false",
        "Yanki:Logging:Console=false",
        "Yanki:Logging:EventLog=false",
        "Yanki:Logging:MinimumLevel=Warning",

        // A mesh node of a test listens on loopback only, and publishes 127.0.0.1 as the host its peers dial: a listener
        // beyond loopback makes Windows Firewall ask about the test host (LoopbackGuard refuses one).
        "Yanki:Cluster:MeshListenAddress=127.0.0.1",
    ];

    /// <summary>Builds (does not start) a node with <paramref name="roles"/>, the same sequence as <c>serve</c>.</summary>
    public static WebApplication Build(string roles, string dataDirectory, params string[] settings) =>
        Build(roles, dataDirectory, services: null, settings);

    /// <summary>
    /// As <see cref="Build(string, string, string[])"/>, with <paramref name="services"/> called before the modules register
    /// theirs (a module that registers with <c>TryAdd</c> then keeps the test's fake).
    /// </summary>
    public static WebApplication Build(string roles, string dataDirectory, Action<IServiceCollection>? services, params string[] settings) =>
        Build(roles, dataDirectory, services, servicesAfterModules: null, settings);

    /// <summary>
    /// As <see cref="Build(string, string, Action{IServiceCollection}?, string[])"/>, with <paramref name="servicesAfterModules"/>
    /// called after the modules and the drain registered theirs: a hosted service added there starts after every module's
    /// and before Kestrel's (which the web application builder pins last).
    /// </summary>
    public static WebApplication Build(
        string roles,
        string dataDirectory,
        Action<IServiceCollection>? services,
        Action<IServiceCollection>? servicesAfterModules,
        params string[] settings)
    {
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: roles,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                .. BaseSettings,
                $"Yanki:Logging:Directory={Path.Combine(dataDirectory, "logs")}",
                $"Yanki:Search:IndexDirectory={Path.Combine(dataDirectory, "search")}",
                .. settings,
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        services?.Invoke(builder.Services);
        Modules.AddModules(builder);
        builder.Services.AddHostedService<DrainHostedService>();
        servicesAfterModules?.Invoke(builder.Services);

        var app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        return app;
    }

    /// <summary>
    /// Removes a node's data directory after the node was disposed, best effort like every host test of the suite: the
    /// node's disposal closes its own log file, but another process (a scanner, an indexer) may hold a file of the folder
    /// for a moment, and a leftover folder under the temporary directory is harmless, while a failed clean-up must not
    /// fail the test.
    /// </summary>
    public static void DeleteDataDirectory(string dataDirectory)
    {
        try
        {
            if (Directory.Exists(dataDirectory))
            {
                Directory.Delete(dataDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a log file still being released.
        }
    }

    /// <summary>The bound plain-HTTP client address of a started node.</summary>
    public static Uri ClientAddress(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        return new Uri(addresses.Single(address => address.StartsWith("http://", StringComparison.Ordinal)));
    }

    /// <summary>A TCP port that was free a moment ago (the mesh port cannot be 0).</summary>
    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>
    /// A self-signed certificate for TLS client and server authentication, re-imported so its key is a
    /// persisted one (Schannel refuses ephemeral keys).
    /// </summary>
    public static X509Certificate2 CreateNodeCertificate(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(MeshPeerCertificatePolicy.ClientAuthenticationOid), new Oid(MeshPeerCertificatePolicy.ServerAuthenticationOid)],
            critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));

        var now = DateTimeOffset.UtcNow;
        using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(7));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), password: null, X509KeyStorageFlags.Exportable);
    }
}
