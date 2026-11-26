using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// The stored <c>identity_sources.config</c> of an OIDC source, as <see cref="OidcSourceConfigHandler"/>
/// writes it. The client secret is only ever present as a blob of <c>ISecretProtector</c>.
/// </summary>
/// <remarks>
/// The users an OIDC source signs in are not provisioned by it: they are the users of the directory
/// source <see cref="DirectorySourceId"/> (an Active Directory source, synced by the directory area),
/// found through <c>IDirectoryUserResolver.FindByExternalIdAsync</c> with the value of the immutable claim
/// <see cref="UserIdClaim"/>. A user that does not resolve is refused, never created.
/// </remarks>
internal sealed record OidcSourceConfig
{
    /// <summary>Signature algorithms accepted when the source does not name its own: what ADFS signs with.</summary>
    internal static readonly string[] DefaultAlgorithms = ["RS256"];

    /// <summary>Asymmetric algorithms a source may allow. Never <c>none</c>, never a symmetric (<c>HS*</c>) one.</summary>
    internal static readonly string[] PermittedAlgorithms =
        ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"];

    /// <summary>Issuer (<c>iss</c>) exactly as the provider's metadata states it, e.g. <c>https://adfs.corp.example/adfs</c>.</summary>
    [JsonPropertyName("issuer")]
    public required string Issuer { get; init; }

    /// <summary>Discovery document address; https only.</summary>
    [JsonPropertyName("metadataAddress")]
    public required string MetadataAddress { get; init; }

    /// <summary>Client id of Yanki's confidential client registration at the provider; the expected <c>aud</c>.</summary>
    [JsonPropertyName("clientId")]
    public required string ClientId { get; init; }

    /// <summary>The client secret, protected with <c>ISecretProtector</c> (<c>dp1:</c> blob). Never returned by the admin API.</summary>
    [JsonPropertyName("clientSecretProtected")]
    public required string ClientSecretProtected { get; init; }

    /// <summary>Scopes requested; always contains <c>openid</c>.</summary>
    [JsonPropertyName("scopes")]
    public required string[] Scopes { get; init; }

    /// <summary>Name of the immutable claim that carries the user's <c>users.external_id</c> (an <c>objectGUID</c>-derived value).</summary>
    [JsonPropertyName("userIdClaim")]
    public required string UserIdClaim { get; init; }

    /// <summary>The directory source whose users this provider signs in.</summary>
    [JsonPropertyName("directorySourceId")]
    public required Guid DirectorySourceId { get; init; }

    /// <summary>Signature algorithms accepted on the id token.</summary>
    [JsonPropertyName("allowedAlgorithms")]
    public required string[] AllowedAlgorithms { get; init; }

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Reads a stored config; null when it is not a complete OIDC config (refused at sign-in).</summary>
    internal static OidcSourceConfig? TryParse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        try
        {
            OidcSourceConfig? config = JsonSerializer.Deserialize<OidcSourceConfig>(stored, JsonOptions);
            return config is not null &&
                   config.Scopes is { Length: > 0 } &&
                   config.AllowedAlgorithms is { Length: > 0 } &&
                   config.AllowedAlgorithms.All(static a => PermittedAlgorithms.Contains(a, StringComparer.Ordinal)) &&
                   !string.IsNullOrEmpty(config.ClientSecretProtected) &&
                   config.DirectorySourceId != Guid.Empty
                ? config
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Never prints endpoints, client id or the protected secret.</summary>
    public override string ToString() => $"OidcSourceConfig {{ DirectorySourceId = {DirectorySourceId}, Config = <redacted> }}";
}
