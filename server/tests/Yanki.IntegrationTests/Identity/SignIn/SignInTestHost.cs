using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yanki.Identity;
using Yanki.Identity.SignIn.Ldap;
using Yanki.Identity.SignIn.Negotiate;

namespace Yanki.IntegrationTests.Identity.SignIn;

/// <summary>
/// The two Windows sign-in areas on their own, the way <c>AddYankiIdentity</c>/<c>MapYankiIdentity</c>
/// register and map them, with fakes for the directory and sessions contracts. In memory by default;
/// <see cref="StartKestrelAsync"/> listens on a real loopback socket with TLS for the Negotiate tests.
/// </summary>
internal sealed class SignInTestHost : IAsyncDisposable
{
    /// <summary>An endpoint that requires authorization (the default policy and scheme).</summary>
    public const string ProtectedPath = "/api/v1/protected";

    private readonly WebApplication _app;

    private SignInTestHost(WebApplication app, CapturingLoggerProvider logs)
    {
        _app = app;
        Logs = logs;
    }

    public CapturingLoggerProvider Logs { get; }

    public IServiceProvider Services => _app.Services;

    /// <summary>Base address of the Kestrel listener (Kestrel hosts only).</summary>
    public Uri? BaseAddress { get; private set; }

    public static Task<SignInTestHost> StartAsync(
        IDictionary<string, string?> settings,
        Action<IServiceCollection> configureServices,
        bool fakeNegotiate = true) =>
        StartCoreAsync(settings, configureServices, fakeNegotiate, kestrel: null);

    public static async Task<SignInTestHost> StartKestrelAsync(
        IDictionary<string, string?> settings,
        Action<IServiceCollection> configureServices,
        System.Security.Cryptography.X509Certificates.X509Certificate2 certificate)
    {
        SignInTestHost host = await StartCoreAsync(settings, configureServices, fakeNegotiate: false, kestrel: certificate);
        string address = host._app.Urls.Single();
        host.BaseAddress = new Uri(address.Replace("127.0.0.1", "localhost", StringComparison.Ordinal));
        return host;
    }

    private static async Task<SignInTestHost> StartCoreAsync(
        IDictionary<string, string?> settings,
        Action<IServiceCollection> configureServices,
        bool fakeNegotiate,
        System.Security.Cryptography.X509Certificates.X509Certificate2? kestrel)
    {
        var builder = WebApplication.CreateBuilder();
        if (kestrel is null)
        {
            builder.WebHost.UseTestServer();
        }
        else
        {
            builder.WebHost.ConfigureKestrel(options => options.Listen(
                System.Net.IPAddress.Loopback,
                0,
                listen =>
                {
                    // The host's own protocol setting (YankiHostFactory.ConfigureKestrel).
                    listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2;
                    listen.UseHttps(kestrel);
                }));
        }

        var logs = new CapturingLoggerProvider();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(logs);
        builder.Configuration.AddInMemoryCollection(settings);

        configureServices(builder.Services);
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        NegotiateSignInRegistration.AddServices(builder.Services, builder.Configuration);
        LdapSignInRegistration.AddServices(builder.Services, builder.Configuration);
        if (fakeNegotiate)
        {
            builder.Services.Configure<AuthenticationOptions>(options =>
                options.SchemeMap[IdentityAuthenticationSchemes.Negotiate].HandlerType = typeof(FakeNegotiateHandler));
        }

        WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var auth = app.MapGroup(IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix);
        NegotiateSignInRegistration.MapEndpoints(auth);
        LdapSignInRegistration.MapEndpoints(auth);
        app.MapPost("/api/v1/other", () => "other");

        // Asks for an authenticated user under the default policy: until the sessions scheme exists the
        // lone Negotiate scheme is the implicit default, so this is where its challenge would leak.
        app.MapPost(ProtectedPath, () => "protected").RequireAuthorization();

        await app.StartAsync();
        return new SignInTestHost(app, logs);
    }

    public HttpClient CreateClient() => _app.GetTestServer().CreateClient();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
