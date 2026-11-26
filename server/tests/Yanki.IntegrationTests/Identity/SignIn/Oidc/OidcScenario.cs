using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Data;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>
/// One provider, one or more nodes, one OIDC source and one directory user, and the browser steps of a
/// sign-in. Collects every secret value the flows produce so a test can assert none reached a log.
/// </summary>
internal sealed class OidcScenario : IAsyncDisposable
{
    private readonly List<OidcTestHost> _nodes = [];

    private OidcScenario(YankiDatabaseFixture fixture, FakeOpenIdProvider provider, FakeTimeProvider clock)
    {
        Fixture = fixture;
        Provider = provider;
        Clock = clock;
    }

    public YankiDatabaseFixture Fixture { get; }

    public FakeOpenIdProvider Provider { get; }

    public FakeTimeProvider Clock { get; }

    public OidcTestHost Node => _nodes[0];

    public Guid SourceId { get; private set; }

    public Guid UserId { get; private set; }

    public string ExternalId { get; } = Guid.NewGuid().ToString("D");

    /// <summary>Every value that must never be logged: codes, states, nonces, verifiers, tokens, secrets.</summary>
    public List<string> Secrets { get; } = [FakeOpenIdProvider.ClientSecret];

    public static async Task<OidcScenario> CreateAsync(YankiDatabaseFixture fixture, string environment = "Development", string? descriptor = null)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        FakeOpenIdProvider provider = await FakeOpenIdProvider.StartAsync(clock);
        var scenario = new OidcScenario(fixture, provider, clock);
        await scenario.AddNodeAsync(environment, descriptor);
        provider.Subject = scenario.ExternalId;
        return scenario;
    }

    /// <summary>Adds a node on the same database (and so the same key ring), sharing the directory fake.</summary>
    public async Task<OidcTestHost> AddNodeAsync(
        string environment = "Development",
        string? descriptor = null,
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        OidcTestHost node = await OidcTestHost.StartAsync(
            Fixture.ConnectionString, Provider, Clock, environment, descriptor, _nodes.Count > 0 ? Node.Directory : null, settings);
        _nodes.Add(node);
        return node;
    }

    /// <summary>
    /// Creates the OIDC source and the user it maps to. Through the config handler of <paramref name="via"/>
    /// (secret protected with the key ring), or, when <paramref name="protectSecret"/> is false, with a
    /// placeholder blob for a node that cannot protect secrets.
    /// </summary>
    public async Task SeedAsync(CancellationToken cancellationToken, OidcTestHost? via = null, bool protectSecret = true)
    {
        via ??= Node;
        string? config;
        if (protectSecret)
        {
            IIdentitySourceConfigHandler handler = via.Services.GetServices<IIdentitySourceConfigHandler>()
                .Single(static h => h.Kind == IdentitySourceKind.Oidc);
            IdentitySourceConfigResult prepared = await handler.PrepareAsync(
                OidcJson.Parse($$"""
                    {
                      "issuer": "{{FakeOpenIdProvider.Issuer}}",
                      "clientId": "{{FakeOpenIdProvider.ClientId}}",
                      "clientSecret": "{{FakeOpenIdProvider.ClientSecret}}",
                      "scopes": ["openid", "profile"],
                      "userIdClaim": "{{FakeOpenIdProvider.UserIdClaim}}",
                      "directorySourceId": "{{Fixture.IdentitySourceId}}"
                    }
                    """),
                existingConfig: null,
                cancellationToken);
            Assert.True(prepared.IsValid, string.Join("; ", prepared.Errors));
            config = prepared.Config;
        }
        else
        {
            config = $$"""
                {"issuer":"{{FakeOpenIdProvider.Issuer}}","metadataAddress":"{{FakeOpenIdProvider.Issuer}}/.well-known/openid-configuration",
                 "clientId":"{{FakeOpenIdProvider.ClientId}}","clientSecretProtected":"dp1:placeholder","scopes":["openid"],
                 "userIdClaim":"{{FakeOpenIdProvider.UserIdClaim}}","directorySourceId":"{{Fixture.IdentitySourceId}}","allowedAlgorithms":["RS256"]}
                """;
        }

        await using (AsyncServiceScope scope = via.Services.CreateAsyncScope())
        {
            YankiDbContext db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
            DateTime now = Clock.GetUtcNow().UtcDateTime;
            var source = new IdentitySource
            {
                Kind = IdentitySourceKind.Oidc,
                Name = "oidc-" + Guid.NewGuid().ToString("N")[..12],
                HomeDomain = "yanki.test",
                Config = config,
                Enabled = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.IdentitySources.Add(source);
            await db.SaveChangesAsync(cancellationToken);
            SourceId = source.Id;
        }

        UserId = (await Fixture.CreateUsersAsync(1, "oidc" + Guid.NewGuid().ToString("N")[..8], cancellationToken))[0];
        await using (SqlConnection connection = await Fixture.OpenAsync(cancellationToken))
        await using (var command = new SqlCommand("UPDATE users SET external_id = @external WHERE id = @id;", connection))
        {
            command.Parameters.AddWithValue("@external", ExternalId);
            command.Parameters.AddWithValue("@id", UserId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        Node.Directory.Add(Fixture.IdentitySourceId, ExternalId, new DirectoryUser(
            UserId, Fixture.IdentitySourceId, "yanki.test", "oidc-user", "OIDC User", UserState.Active, IsOrgAdmin: false));
    }

    /// <summary>Step 1: the browser opens <c>start</c>; returns the response (a redirect to the provider on success).</summary>
    public async Task<HttpResponseMessage> StartAsync(OidcTestHost node, TestCookies browser, string? query, CancellationToken cancellationToken)
    {
        using HttpClient client = node.CreateBrowser();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/auth/oidc/{SourceId}/start{query}");
        browser.Apply(request);
        HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        browser.Take(response);
        if (response.Headers.Location is { } location)
        {
            Dictionary<string, Microsoft.Extensions.Primitives.StringValues> parameters = QueryHelpers.ParseQuery(location.Query);
            foreach (string name in new[] { "state", "nonce", "code_challenge" })
            {
                if (parameters.TryGetValue(name, out var value))
                {
                    Secrets.Add(value.ToString());
                }
            }
        }

        Secrets.AddRange(browser.All.Values);
        return response;
    }

    /// <summary>Step 2: the provider authenticates the user and redirects back; returns the callback url.</summary>
    public async Task<Uri> AuthorizeAsync(Uri authorize, CancellationToken cancellationToken)
    {
        using HttpClient client = Provider.CreateBrowser();
        using HttpResponseMessage response = await client.GetAsync(authorize, cancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Secrets.AddRange(Provider.IssuedCodes);
        return response.Headers.Location!;
    }

    /// <summary>Step 3: the browser follows the redirect to the callback of <paramref name="node"/>.</summary>
    public async Task<HttpResponseMessage> CallbackAsync(OidcTestHost node, TestCookies browser, Uri callback, CancellationToken cancellationToken)
    {
        using HttpClient client = node.CreateBrowser();
        using var request = new HttpRequestMessage(HttpMethod.Get, callback.PathAndQuery);
        browser.Apply(request);
        HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
        browser.Take(response);
        Secrets.AddRange(Provider.IssuedTokens);
        Secrets.AddRange(node.Completer.Completed.Select(static c => c.Token));
        if (response.Headers.Location is { IsAbsoluteUri: true } location && location.Query.Length > 0)
        {
            foreach ((string _, var value) in QueryHelpers.ParseQuery(location.Query))
            {
                Secrets.Add(value.ToString());
            }
        }

        return response;
    }

    /// <summary>All three steps on one node and one browser.</summary>
    public async Task<(HttpResponseMessage Response, Uri Callback)> SignInAsync(TestCookies browser, string? query, CancellationToken cancellationToken)
    {
        using HttpResponseMessage start = await StartAsync(Node, browser, query, cancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Uri callback = await AuthorizeAsync(start.Headers.Location!, cancellationToken);
        return (await CallbackAsync(Node, browser, callback, cancellationToken), callback);
    }

    /// <summary>The native client redeems its hand-over code on <paramref name="node"/>.</summary>
    public async Task<HttpResponseMessage> RedeemAsync(OidcTestHost node, string code, string verifier, CancellationToken cancellationToken)
    {
        Secrets.Add(code);
        Secrets.Add(verifier);
        using HttpClient client = node.CreateBrowser();
        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/v1/auth/oidc/redeem", new { code, codeVerifier = verifier }, cancellationToken);
        Secrets.AddRange(node.Completer.Completed.Select(static c => c.Token));
        return response;
    }

    /// <summary>Audit outcomes written for this scenario's source, oldest first.</summary>
    public async Task<List<string>> AuditOutcomesAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT action + '|' + JSON_VALUE(data, '$.outcome') FROM audit_logs WHERE target_id = @source ORDER BY at, id;", connection);
        command.Parameters.AddWithValue("@source", SourceId.ToString("D"));
        var outcomes = new List<string>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            outcomes.Add(reader.GetString(0));
        }

        return outcomes;
    }

    /// <summary>Audit outcomes of <paramref name="action"/> that name no source (refused codes, forged states), oldest first.</summary>
    public async Task<List<string>> UntargetedAuditOutcomesAsync(string action, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await Fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT JSON_VALUE(data, '$.outcome') FROM audit_logs WHERE target_id IS NULL AND action = @action ORDER BY at, id;", connection);
        command.Parameters.AddWithValue("@action", action);
        var outcomes = new List<string>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            outcomes.Add(reader.GetString(0));
        }

        return outcomes;
    }

    /// <summary>Asserts that no node logged any collected secret.</summary>
    public void AssertNothingSecretLogged()
    {
        foreach (OidcTestHost node in _nodes)
        {
            node.Logs.AssertContainsNone(Secrets);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (OidcTestHost node in _nodes)
        {
            await node.DisposeAsync();
        }

        await Provider.DisposeAsync();
    }
}
