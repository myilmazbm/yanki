using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Data;
using Yanki.Identity;
using Yanki.Identity.Handoff;
using Yanki.Identity.Secrets;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>
/// One Yanki node with only what the OIDC sign-in needs: the real key ring and secret protector, the real
/// hand-over store on the test database, the OIDC area itself, and fakes for the parts other packages
/// own (directory resolver, sign-in completer). Two hosts on one database are two nodes.
/// </summary>
internal sealed class OidcTestHost : IAsyncDisposable
{
    public const string PublicUrl = "https://yanki.test";
    public const string NativeRedirectUri = "yanki://auth/oidc";

    private readonly WebApplication _app;

    private OidcTestHost(WebApplication app, FakeDirectory directory, FakeCompleter completer, CollectingLoggerProvider logs)
    {
        _app = app;
        Directory = directory;
        Completer = completer;
        Logs = logs;
    }

    public FakeDirectory Directory { get; }

    public FakeCompleter Completer { get; }

    public CollectingLoggerProvider Logs { get; }

    public IServiceProvider Services => _app.Services;

    public static async Task<OidcTestHost> StartAsync(
        string connectionString,
        FakeOpenIdProvider provider,
        FakeTimeProvider clock,
        string environment = "Development",
        string? descriptor = null,
        FakeDirectory? directory = null,
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Yanki:Database:ConnectionString"] = connectionString,
            ["Yanki:Database:CommandTimeoutSeconds"] = "60",
            ["Yanki:Server:PublicUrl"] = PublicUrl,
            [$"{KeyRingOptions.SectionName}:ProtectionDescriptor"] = descriptor,
            [$"{OidcOptions.SectionName}:NativeRedirectUris:0"] = NativeRedirectUri,
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        var logs = new CollectingLoggerProvider();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(logs);

        // Everything at Trace, so a framework component that logs a url or a token on our behalf is
        // caught. The one exception is the generic request-start line of the hosting layer, which
        // prints every request's query string; the product host keeps Microsoft.AspNetCore at Warning
        // (YankiLogging) and its own request log leaves the query string out.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

        directory ??= new FakeDirectory();
        var completer = new FakeCompleter();
        IServiceCollection services = builder.Services;
        services.AddSingleton<TimeProvider>(clock);

        // Role-gated background services need the node's roles, as the real host registers them.
        services.AddSingleton<Yanki.Core.Hosting.INodeInfo>(new Yanki.Core.Hosting.NodeInfo(
            nodeId: null, Yanki.Core.Hosting.NodeRole.All, "test", Environment.MachineName, clock.GetUtcNow()));
        services.Configure<ServerOptions>(builder.Configuration.GetSection("Yanki:Server"));
        services.AddYankiData(builder.Configuration);
        services.AddRouting();
        services.AddRateLimiter(static options => options.RejectionStatusCode = StatusCodes.Status429TooManyRequests);

        // As AddYankiIdentity wires the foundation parts.
        SecretsRegistration.AddServices(services, builder.Configuration);
        services.TryAddSingleton<ISignInHandoffStore, SqlSignInHandoffStore>();
        services.AddSingleton<IDirectoryUserResolver>(directory);
        services.AddSingleton<ISignInCompleter>(completer);

        OidcSignInRegistration.AddServices(services, builder.Configuration);
        services.AddHttpClient(OidcMetadataCache.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(provider.CreateHandler)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseRateLimiter();
        RouteGroupBuilder auth = app.MapGroup(IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix);
        OidcSignInRegistration.MapEndpoints(auth);
        await app.StartAsync();
        return new OidcTestHost(app, directory, completer, logs);
    }

    /// <summary>A browser of this node. The base address deliberately differs from the public url.</summary>
    public HttpClient CreateBrowser()
    {
        HttpClient client = _app.GetTestServer().CreateClient();
        client.BaseAddress = new Uri("https://attacker-controlled-host.example");
        return client;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>Stands in for the directory area: a fixed map from (directory source, external id) to user.</summary>
internal sealed class FakeDirectory : IDirectoryUserResolver
{
    private readonly ConcurrentDictionary<(Guid Source, string ExternalId), DirectoryUser> _users = new();

    public ConcurrentBag<(Guid Source, string ExternalId)> Lookups { get; } = [];

    public void Add(Guid sourceId, string externalId, DirectoryUser user) => _users[(sourceId, externalId)] = user;

    public void SetState(Guid sourceId, string externalId, UserState state) =>
        _users[(sourceId, externalId)] = _users[(sourceId, externalId)] with { State = state };

    public ValueTask<DirectoryUser?> FindBySidAsync(string sid, CancellationToken cancellationToken) =>
        ValueTask.FromResult<DirectoryUser?>(null);

    /// <summary>When set, every lookup throws it (the directory or SQL is temporarily unavailable).</summary>
    public Exception? Failure { get; set; }

    public ValueTask<DirectoryUser?> FindByExternalIdAsync(Guid identitySourceId, string externalId, CancellationToken cancellationToken)
    {
        Lookups.Add((identitySourceId, externalId));
        if (Failure is { } failure)
        {
            return ValueTask.FromException<DirectoryUser?>(failure);
        }

        return ValueTask.FromResult(_users.TryGetValue((identitySourceId, externalId), out DirectoryUser? user) ? user : null);
    }
}

/// <summary>
/// Stands in for the sessions area's completer: a GET (a browser at the callback) gets the session
/// cookie, anything else the token in the body, like a Bearer client.
/// </summary>
internal sealed class FakeCompleter : ISignInCompleter
{
    public ConcurrentQueue<(Guid UserId, SessionAuthMethod Method, string Token)> Completed { get; } = new();

    /// <summary>When false, a browser sign-in gets no cookie (a completer that chose the body).</summary>
    public bool SetCookieForBrowser { get; set; } = true;

    public Task<IResult> CompleteAsync(HttpContext context, DirectoryUser user, SessionAuthMethod method, CancellationToken cancellationToken)
    {
        string token = "session-token-" + Guid.NewGuid().ToString("N");
        Completed.Enqueue((user.UserId, method, token));
        if (HttpMethods.IsGet(context.Request.Method) && SetCookieForBrowser)
        {
            context.Response.Cookies.Append(SessionCookie.Name, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                Path = "/",
            });
            return Task.FromResult(Results.NoContent());
        }

        return Task.FromResult(Results.Json(new { token }));
    }
}

/// <summary>Keeps every formatted log line, so tests can assert that no secret was written.</summary>
internal sealed class CollectingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    /// <summary>Fails when any of <paramref name="secrets"/> appears in any line.</summary>
    public void AssertContainsNone(IEnumerable<string> secrets)
    {
        foreach (string secret in secrets.Where(static s => s.Length >= 8))
        {
            string? line = Lines.FirstOrDefault(l =>
                l.Contains(secret, StringComparison.Ordinal) || l.Contains(Uri.EscapeDataString(secret), StringComparison.Ordinal));
            Assert.True(line is null, $"A secret value was written to the log: {line}");
        }
    }

    private sealed class Logger(CollectingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string structured = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(static p => $"{p.Key}={p.Value}"))
                : string.Empty;
            owner.Lines.Enqueue($"{logLevel} {category} {formatter(state, exception)} {structured} {exception}");
        }
    }
}

/// <summary>Cookie jar of one test browser: just enough to replay Set-Cookie on the next request.</summary>
internal sealed class TestCookies
{
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> All => _cookies;

    public void Set(string name, string value) => _cookies[name] = value;

    public void Take(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? headers))
        {
            return;
        }

        foreach (string header in headers)
        {
            string pair = header.Split(';', 2)[0];
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            string name = pair[..equals];
            string value = pair[(equals + 1)..];
            bool expired = header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase) ||
                           header.Contains("max-age=0", StringComparison.OrdinalIgnoreCase);
            if (expired || value.Length == 0)
            {
                _cookies.Remove(name);
            }
            else
            {
                _cookies[name] = value;
            }
        }
    }

    public void Apply(HttpRequestMessage request)
    {
        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(static c => $"{c.Key}={c.Value}")));
        }
    }
}

/// <summary>JSON helpers.</summary>
internal static class OidcJson
{
    public static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
