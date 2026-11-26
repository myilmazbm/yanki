using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>Why a sign-in was refused. For the server's log and audit entry; the client sees one uniform failure.</summary>
internal enum OidcFailure
{
    /// <summary>The state is missing, forged, from another purpose or another cluster.</summary>
    InvalidState,

    /// <summary>The state is older than <see cref="OidcOptions.StateLifetime"/>.</summary>
    StateExpired,

    /// <summary>The correlation cookie of the state is missing or does not match: another browser, or a replay.</summary>
    CorrelationMismatch,

    /// <summary>This state was already processed on this node.</summary>
    StateReplayed,

    /// <summary>The provider redirected back with an error, or without a code.</summary>
    ProviderError,

    /// <summary>The source is unknown, disabled, not OIDC, or its config or secret cannot be used.</summary>
    SourceUnavailable,

    /// <summary>The metadata could not be fetched, or its issuer is not the configured one.</summary>
    MetadataUnavailable,

    /// <summary>The token endpoint refused the code or answered without an id token.</summary>
    TokenEndpointError,

    /// <summary>The id token failed validation: signature, algorithm, issuer, audience or lifetime.</summary>
    InvalidIdToken,

    /// <summary>The id token's nonce is not the one this sign-in sent.</summary>
    NonceMismatch,

    /// <summary>The id token lacks the configured immutable user claim, or it is not a usable string.</summary>
    MissingUserClaim,

    /// <summary>The claim maps to no user of the directory source; nothing is created.</summary>
    UnknownUser,

    /// <summary>The user exists but is not active.</summary>
    InactiveUser,
}

/// <summary>Raised inside the sign-in with the reason; never carries a token, code or state value.</summary>
internal sealed class OidcSignInException(OidcFailure failure, string? detail = null)
    : Exception($"OIDC sign-in refused: {failure}{(detail is null ? string.Empty : " (" + detail + ")")}.")
{
    public OidcFailure Failure { get; } = failure;

    /// <summary>A short, secret-free detail for the log (an exception type, a status code).</summary>
    public string? Detail { get; } = detail;
}

/// <summary>
/// The provider leg of the sign-in: redeems the authorization code at the token endpoint as a confidential
/// client with the PKCE verifier, and validates the id token (decision K3, <c>docs/m1-plan.md</c> section 4
/// "OIDC").
/// </summary>
internal sealed class OidcTokenService(
    OidcMetadataCache metadata,
    IHttpClientFactory httpClients,
    IOptions<OidcOptions> options,
    TimeProvider timeProvider)
{
    private const int MaxClaimLength = 256;

    /// <summary>Exchanges <paramref name="code"/> and returns the value of the source's immutable user claim.</summary>
    /// <exception cref="OidcSignInException">The sign-in is refused.</exception>
    public async Task<string> RedeemAsync(
        Guid sourceId,
        OidcSourceConfig config,
        string clientSecret,
        string code,
        OidcState state,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        OpenIdConnectConfiguration provider = await GetMetadataAsync(sourceId, config, forceRefresh: false, cancellationToken);
        string idToken = await RequestIdTokenAsync(provider, config, clientSecret, code, state.CodeVerifier, redirectUri, cancellationToken);

        TokenValidationResult result = await ValidateAsync(idToken, config, provider);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException)
        {
            // The provider may have rotated its signing keys since the metadata was cached.
            OpenIdConnectConfiguration refreshed = await GetMetadataAsync(sourceId, config, forceRefresh: true, cancellationToken);
            if (!ReferenceEquals(refreshed, provider))
            {
                result = await ValidateAsync(idToken, config, refreshed);
            }
        }

        if (!result.IsValid || result.SecurityToken is not JsonWebToken token)
        {
            throw new OidcSignInException(OidcFailure.InvalidIdToken, result.Exception?.GetType().Name);
        }

        CheckAuthorizedParty(token, config.ClientId);

        if (!token.TryGetPayloadValue("nonce", out string? nonce) || !OidcStateProtector.FixedTimeEquals(nonce, state.Nonce))
        {
            throw new OidcSignInException(OidcFailure.NonceMismatch);
        }

        if (!token.TryGetPayloadValue(config.UserIdClaim, out string? externalId) ||
            string.IsNullOrWhiteSpace(externalId) ||
            externalId.Length > MaxClaimLength)
        {
            throw new OidcSignInException(OidcFailure.MissingUserClaim);
        }

        return OidcExternalId.Normalize(externalId);
    }

    internal async Task<OpenIdConnectConfiguration> GetMetadataAsync(
        Guid sourceId,
        OidcSourceConfig config,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        OpenIdConnectConfiguration provider;
        try
        {
            provider = await metadata.GetAsync(sourceId, config.MetadataAddress, forceRefresh, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or ArgumentException or TaskCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw new OidcSignInException(OidcFailure.MetadataUnavailable, ex.GetType().Name);
        }

        // The metadata must describe the configured issuer; anything else is a misconfiguration or an
        // impersonation, and its keys must not be trusted for this source.
        if (!string.Equals(provider.Issuer, config.Issuer, StringComparison.Ordinal) ||
            !IsHttps(provider.TokenEndpoint) ||
            !IsHttps(provider.AuthorizationEndpoint) ||
            provider.SigningKeys.Count == 0)
        {
            throw new OidcSignInException(OidcFailure.MetadataUnavailable, "metadata does not match the configured issuer");
        }

        return provider;
    }

    private async Task<string> RequestIdTokenAsync(
        OpenIdConnectConfiguration provider,
        OidcSourceConfig config,
        string clientSecret,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri),
            new("code_verifier", codeVerifier),
            new("client_id", config.ClientId),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, provider.TokenEndpoint);
        bool basic = provider.TokenEndpointAuthMethodsSupported.Count == 0 ||
                     provider.TokenEndpointAuthMethodsSupported.Contains("client_secret_basic");
        if (basic)
        {
            // RFC 6749 section 2.3.1: both parts form-url-encoded before base64.
            string credentials = Uri.EscapeDataString(config.ClientId) + ":" + Uri.EscapeDataString(clientSecret);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }
        else
        {
            form.Add(new("client_secret", clientSecret));
        }

        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        try
        {
            HttpClient client = httpClients.CreateClient(OidcMetadataCache.HttpClientName);
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new OidcSignInException(OidcFailure.TokenEndpointError, $"status {(int)response.StatusCode}");
            }

            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using JsonDocument json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("id_token", out JsonElement idToken) &&
                   idToken.ValueKind == JsonValueKind.String &&
                   idToken.GetString() is { Length: > 0 } value
                ? value
                : throw new OidcSignInException(OidcFailure.TokenEndpointError, "no id_token");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or TaskCanceledException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw new OidcSignInException(OidcFailure.TokenEndpointError, ex.GetType().Name);
        }
    }

    private Task<TokenValidationResult> ValidateAsync(string idToken, OidcSourceConfig config, OpenIdConnectConfiguration provider)
    {
        OidcOptions settings = options.Value;
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = config.Issuer,
            ValidateAudience = true,
            ValidAudience = config.ClientId,
            RequireAudience = true,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = settings.ClockSkew,
            LifetimeValidator = (notBefore, expires, _, _) => IsWithinLifetime(notBefore, expires, settings.ClockSkew),
            RequireSignedTokens = true,
            IssuerSigningKeys = provider.SigningKeys,
            ValidAlgorithms = config.AllowedAlgorithms,
            ValidateTokenReplay = false,
            SaveSigninToken = false,
            LogValidationExceptions = false,
        };

        return new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(idToken, parameters);
    }

    // The handler's own lifetime check reads the system clock; this one reads the node's TimeProvider.
    // exp is required, nbf optional, both with the configured skew.
    private bool IsWithinLifetime(DateTime? notBefore, DateTime? expires, TimeSpan skew)
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        return expires is { } exp && now <= exp.ToUniversalTime() + skew &&
               (notBefore is not { } nbf || nbf.ToUniversalTime() - skew <= now);
    }

    // OIDC Core 3.1.3.7 items 4 and 5: with several audiences azp is required, and azp, when present, is us.
    private static void CheckAuthorizedParty(JsonWebToken token, string clientId)
    {
        bool hasAzp = token.TryGetPayloadValue("azp", out string? azp);
        if ((token.Audiences.Count() > 1 && !hasAzp) || (hasAzp && !string.Equals(azp, clientId, StringComparison.Ordinal)))
        {
            throw new OidcSignInException(OidcFailure.InvalidIdToken, "authorized party");
        }
    }

    private static bool IsHttps(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;
}
