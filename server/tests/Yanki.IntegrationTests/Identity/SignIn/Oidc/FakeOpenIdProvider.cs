using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>How the fake provider signs the next id token.</summary>
public enum FakeSigning
{
    /// <summary>RS256 with the published key.</summary>
    Published,

    /// <summary>No signature, <c>alg: none</c>.</summary>
    None,

    /// <summary>HS256 with the client secret as key (the algorithm-confusion attack).</summary>
    SymmetricWithClientSecret,

    /// <summary>RS256 with a key the provider never publishes.</summary>
    UnpublishedKey,

    /// <summary>The published key and its kid, but RS512, an algorithm the source does not allow.</summary>
    PublishedKeyWithAnotherAlgorithm,

    /// <summary>RS256 with the key the provider published before its last <see cref="FakeOpenIdProvider.RotateSigningKey"/>.</summary>
    RetiredKey,
}

/// <summary>What goes into the next id token; tests change one field to build a negative case.</summary>
public sealed record FakeTokenSpec
{
    public string? Issuer { get; init; }

    public string[]? Audiences { get; init; }

    public string? Nonce { get; init; }

    public DateTimeOffset? Expires { get; init; }

    public DateTimeOffset? NotBefore { get; init; }

    public string? AuthorizedParty { get; init; }

    public FakeSigning Signing { get; init; } = FakeSigning.Published;

    /// <summary>Claims added to the token; a null value removes the claim.</summary>
    public IReadOnlyDictionary<string, object?> Claims { get; init; } = new Dictionary<string, object?>();
}

/// <summary>
/// A small OpenID provider in this test process, standing in for ADFS (which the lab does not have,
/// decision K2): discovery, keys, authorization endpoint and token endpoint, with the checks a real
/// provider makes on its side (registered redirect URI exactly, client authentication, one-time codes,
/// PKCE S256). Test code only; never part of the product.
/// </summary>
internal sealed class FakeOpenIdProvider : IAsyncDisposable
{
    public const string Issuer = "https://op.test";
    public const string ClientId = "yanki-test-client";
    public const string ClientSecret = "test-client-secret-0123456789abcdef";
    public const string UserIdClaim = "objectguid";

    private readonly WebApplication _app;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, PendingCode> _codes = new(StringComparer.Ordinal);
    private RsaSecurityKey _signingKey = NewKey();
    private RsaSecurityKey? _retiredKey;
    private int _metadataRequests;
    private int _tokenRequests;

    private FakeOpenIdProvider(WebApplication app, TimeProvider clock)
    {
        _app = app;
        _clock = clock;
    }

    /// <summary>The exact redirect URI registered for <see cref="ClientId"/>.</summary>
    public string RegisteredRedirectUri { get; set; } = "https://yanki.test/api/v1/auth/oidc/callback";

    /// <summary>Applied to every id token the token endpoint issues.</summary>
    public Func<FakeTokenSpec, FakeTokenSpec> Customize { get; set; } = static spec => spec;

    /// <summary>The value of <see cref="UserIdClaim"/> in the next token.</summary>
    public string Subject { get; set; } = "00000000-0000-0000-0000-000000000000";

    public int MetadataRequests => Volatile.Read(ref _metadataRequests);

    public int TokenRequests => Volatile.Read(ref _tokenRequests);

    /// <summary>Last parameters the authorization endpoint received.</summary>
    public IReadOnlyDictionary<string, string> LastAuthorizeRequest { get; private set; } = new Dictionary<string, string>();

    /// <summary>Every id token issued, so tests can assert none of them reached a log.</summary>
    public ConcurrentBag<string> IssuedTokens { get; } = [];

    /// <summary>Every authorization code issued.</summary>
    public ConcurrentBag<string> IssuedCodes { get; } = [];

    public static async Task<FakeOpenIdProvider> StartAsync(TimeProvider clock)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        var provider = new FakeOpenIdProvider(app, clock);
        provider.Map(app);
        await app.StartAsync();
        return provider;
    }

    /// <summary>Backchannel handler for the relying party (metadata, keys, token endpoint).</summary>
    public HttpMessageHandler CreateHandler() => _app.GetTestServer().CreateHandler();

    /// <summary>A browser-side client of the provider (the authorization endpoint).</summary>
    public HttpClient CreateBrowser()
    {
        HttpClient client = _app.GetTestServer().CreateClient();
        client.BaseAddress = new Uri(Issuer);
        return client;
    }

    /// <summary>Replaces the signing key; the old one disappears from the key set, as after an ADFS certificate rollover.</summary>
    public void RotateSigningKey()
    {
        _retiredKey?.Rsa?.Dispose();
        _retiredKey = _signingKey;
        _signingKey = NewKey();
    }

    public async ValueTask DisposeAsync()
    {
        _signingKey.Rsa?.Dispose();
        _retiredKey?.Rsa?.Dispose();
        await _app.DisposeAsync();
    }

    private static RsaSecurityKey NewKey() =>
        new(RSA.Create(2048)) { KeyId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) };

    private void Map(WebApplication app)
    {
        app.MapGet("/.well-known/openid-configuration", () =>
        {
            Interlocked.Increment(ref _metadataRequests);
            return Results.Json(new Dictionary<string, object>
            {
                ["issuer"] = Issuer,
                ["authorization_endpoint"] = Issuer + "/authorize",
                ["token_endpoint"] = Issuer + "/token",
                ["jwks_uri"] = Issuer + "/jwks",
                ["response_types_supported"] = new[] { "code" },
                ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post" },
                ["code_challenge_methods_supported"] = new[] { "S256" },
            });
        });

        app.MapGet("/jwks", () =>
        {
            RSAParameters parameters = _signingKey.Rsa.ExportParameters(false);
            return Results.Json(new
            {
                keys = new[]
                {
                    new Dictionary<string, string>
                    {
                        ["kty"] = "RSA",
                        ["use"] = "sig",
                        ["alg"] = "RS256",
                        ["kid"] = _signingKey.KeyId,
                        ["n"] = Base64Url.EncodeToString(parameters.Modulus),
                        ["e"] = Base64Url.EncodeToString(parameters.Exponent),
                    },
                },
            });
        });

        app.MapGet("/authorize", (HttpRequest request) =>
        {
            Dictionary<string, string> query = request.Query.ToDictionary(static q => q.Key, static q => q.Value.ToString(), StringComparer.Ordinal);
            LastAuthorizeRequest = query;

            // What ADFS refuses on its side: an unknown client, a redirect URI that is not exactly the
            // registered one, anything but the code flow with PKCE S256.
            if (Get(query, "client_id") != ClientId ||
                Get(query, "redirect_uri") != RegisteredRedirectUri ||
                Get(query, "response_type") != "code" ||
                Get(query, "code_challenge_method") != "S256" ||
                string.IsNullOrEmpty(Get(query, "code_challenge")) ||
                string.IsNullOrEmpty(Get(query, "nonce")) ||
                string.IsNullOrEmpty(Get(query, "state")))
            {
                return Results.BadRequest();
            }

            string code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
            _codes[code] = new PendingCode(Get(query, "nonce")!, Get(query, "code_challenge")!, Get(query, "redirect_uri")!);
            IssuedCodes.Add(code);
            return Results.Redirect(
                $"{query["redirect_uri"]}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(query["state"])}");
        });

        app.MapPost("/token", async (HttpRequest request) =>
        {
            Interlocked.Increment(ref _tokenRequests);
            IFormCollection form = await request.ReadFormAsync();
            if (!IsClientAuthenticated(request, form) ||
                form["grant_type"] != "authorization_code" ||
                !_codes.TryRemove(form["code"].ToString(), out PendingCode? pending) ||
                form["redirect_uri"] != pending.RedirectUri ||
                Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != pending.Challenge)
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
            }

            string idToken = CreateIdToken(Customize(DefaultSpec(pending.Nonce)));
            IssuedTokens.Add(idToken);
            return Results.Json(new { access_token = "opaque-access-token", token_type = "Bearer", expires_in = 3600, id_token = idToken });
        });
    }

    private FakeTokenSpec DefaultSpec(string nonce)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        return new FakeTokenSpec
        {
            Issuer = Issuer,
            Audiences = [ClientId],
            Nonce = nonce,
            Expires = now.AddMinutes(5),
            NotBefore = now.AddSeconds(-5),
            Claims = new Dictionary<string, object?> { [UserIdClaim] = Subject, ["sub"] = "pairwise-subject", ["upn"] = "user@corp.example" },
        };
    }

    private string CreateIdToken(FakeTokenSpec spec)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iat"] = now.ToUnixTimeSeconds(),
        };
        if (spec.Issuer is not null)
        {
            payload["iss"] = spec.Issuer;
        }

        if (spec.Audiences is { Length: 1 })
        {
            payload["aud"] = spec.Audiences[0];
        }
        else if (spec.Audiences is { Length: > 1 })
        {
            payload["aud"] = spec.Audiences;
        }

        if (spec.Nonce is not null)
        {
            payload["nonce"] = spec.Nonce;
        }

        if (spec.Expires is { } exp)
        {
            payload["exp"] = exp.ToUnixTimeSeconds();
        }

        if (spec.NotBefore is { } nbf)
        {
            payload["nbf"] = nbf.ToUnixTimeSeconds();
        }

        if (spec.AuthorizedParty is not null)
        {
            payload["azp"] = spec.AuthorizedParty;
        }

        foreach ((string name, object? value) in spec.Claims)
        {
            if (value is null)
            {
                payload.Remove(name);
            }
            else
            {
                payload[name] = value;
            }
        }

        string json = JsonSerializer.Serialize(payload);
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        switch (spec.Signing)
        {
            case FakeSigning.None:
                string header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
                return header + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json)) + ".";
            case FakeSigning.SymmetricWithClientSecret:
                var symmetric = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ClientSecret)) { KeyId = _signingKey.KeyId };
                return handler.CreateToken(json, new SigningCredentials(symmetric, SecurityAlgorithms.HmacSha256));
            case FakeSigning.UnpublishedKey:
                using (RSA rogue = RSA.Create(2048))
                {
                    var key = new RsaSecurityKey(rogue) { KeyId = _signingKey.KeyId };
                    return handler.CreateToken(json, new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
                }

            case FakeSigning.PublishedKeyWithAnotherAlgorithm:
                return handler.CreateToken(json, new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha512));
            case FakeSigning.RetiredKey:
                RsaSecurityKey retired = _retiredKey ?? throw new InvalidOperationException("No key has been rotated out yet.");
                return handler.CreateToken(json, new SigningCredentials(retired, SecurityAlgorithms.RsaSha256));

            default:
                return handler.CreateToken(json, new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256));
        }
    }

    private static bool IsClientAuthenticated(HttpRequest request, IFormCollection form)
    {
        string authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Basic ", StringComparison.Ordinal))
        {
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization["Basic ".Length..]));
            int colon = decoded.IndexOf(':', StringComparison.Ordinal);
            return colon > 0 &&
                   Uri.UnescapeDataString(decoded[..colon]) == ClientId &&
                   Uri.UnescapeDataString(decoded[(colon + 1)..]) == ClientSecret;
        }

        return form["client_id"] == ClientId && form["client_secret"] == ClientSecret;
    }

    private static string? Get(Dictionary<string, string> query, string name) =>
        query.TryGetValue(name, out string? value) ? value : null;

    private sealed record PendingCode(string Nonce, string Challenge, string RedirectUri);
}
