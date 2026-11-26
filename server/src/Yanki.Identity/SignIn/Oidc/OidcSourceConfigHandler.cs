using System.Text.Json;
using System.Text.Json.Nodes;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// <see cref="IIdentitySourceConfigHandler"/> of <see cref="IdentitySourceKind.Oidc"/>: validates the
/// administrator's object, protects the client secret with <see cref="ISecretProtector"/> and never gives
/// it back.
/// </summary>
/// <remarks>
/// Input fields: <c>issuer</c>, <c>metadataAddress</c> (optional), <c>clientId</c>, <c>clientSecret</c>
/// (write-only; omitted on update keeps the stored one, but only while issuer, metadata address and
/// client id stay the same),<c>scopes</c> (optional), <c>userIdClaim</c>,
/// <c>directorySourceId</c>, <c>allowedAlgorithms</c> (optional). <c>clientSecretSet</c>, which a read
/// returns, is accepted and ignored so a read object can be sent back. Any other field is an error.
/// </remarks>
internal sealed class OidcSourceConfigHandler(ISecretProtector protector) : IIdentitySourceConfigHandler
{
    private const int MaxScopes = 20;

    /// <summary>
    /// Claims that change during a user's life (mail, UPN, names) or are reassigned to another person;
    /// mapping a user from one of them would let a rename take over another account.
    /// </summary>
    private static readonly HashSet<string> MutableClaims = new(StringComparer.OrdinalIgnoreCase)
    {
        "email",
        "upn",
        "unique_name",
        "preferred_username",
        "name",
        "given_name",
        "family_name",
        "nickname",
        "winaccountname",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/windowsaccountname",
    };

    private static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
    {
        "issuer", "metadataAddress", "clientId", "clientSecret", "scopes", "userIdClaim",
        "directorySourceId", "allowedAlgorithms", "clientSecretSet",
    };

    public IdentitySourceKind Kind => IdentitySourceKind.Oidc;

    public async ValueTask<IdentitySourceConfigResult> PrepareAsync(
        JsonElement input,
        string? existingConfig,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        if (input.ValueKind != JsonValueKind.Object)
        {
            return Invalid("The OIDC config must be a JSON object.");
        }

        foreach (JsonProperty property in input.EnumerateObject())
        {
            if (!KnownFields.Contains(property.Name))
            {
                errors.Add($"Unknown field '{Truncate(property.Name)}'.");
            }
        }

        string? issuer = HttpsUrl(input, "issuer", required: true, errors);
        string? metadata = HttpsUrl(input, "metadataAddress", required: false, errors);
        string? clientId = Text(input, "clientId", required: true, maxLength: 256, errors);
        string? clientSecret = Text(input, "clientSecret", required: false, maxLength: 1024, errors);
        string? userIdClaim = Text(input, "userIdClaim", required: true, maxLength: 128, errors);
        if (userIdClaim is not null && MutableClaims.Contains(userIdClaim))
        {
            errors.Add("userIdClaim must be an immutable claim (an objectGUID-derived value), not a name, UPN or e-mail claim.");
        }

        Guid directorySourceId = Guid.Empty;
        if (Text(input, "directorySourceId", required: true, maxLength: 64, errors) is { } directoryText &&
            (!Guid.TryParse(directoryText, out directorySourceId) || directorySourceId == Guid.Empty))
        {
            errors.Add("directorySourceId must be the id of the directory source whose users this provider signs in.");
        }

        string[] scopes = Strings(input, "scopes", errors) ?? ["openid"];
        if (scopes.Any(static s => !IsScopeToken(s)) || scopes.Length > MaxScopes)
        {
            errors.Add($"scopes must be at most {MaxScopes} scope tokens without spaces or quotes.");
        }

        if (!scopes.Contains("openid", StringComparer.Ordinal))
        {
            scopes = ["openid", .. scopes];
        }

        string[] algorithms = Strings(input, "allowedAlgorithms", errors) ?? OidcSourceConfig.DefaultAlgorithms;
        if (algorithms.Length == 0 ||
            algorithms.Any(static a => !OidcSourceConfig.PermittedAlgorithms.Contains(a, StringComparer.Ordinal)))
        {
            errors.Add($"allowedAlgorithms must be a non-empty subset of {string.Join(", ", OidcSourceConfig.PermittedAlgorithms)}.");
        }

        string? effectiveMetadata = metadata ?? (issuer is null ? null : issuer.TrimEnd('/') + "/.well-known/openid-configuration");
        string? protectedSecret = null;
        if (clientSecret is null && OidcSourceConfig.TryParse(existingConfig) is { } existing)
        {
            // The stored secret stays only with the provider it was given for: otherwise an administrator
            // could point the source at another token endpoint and have the next sign-in send it there.
            if (string.Equals(issuer, existing.Issuer, StringComparison.Ordinal) &&
                string.Equals(effectiveMetadata, existing.MetadataAddress, StringComparison.Ordinal) &&
                string.Equals(clientId, existing.ClientId, StringComparison.Ordinal))
            {
                protectedSecret = existing.ClientSecretProtected;
            }
            else
            {
                errors.Add("clientSecret is required when issuer, metadataAddress or clientId changes.");
            }
        }
        else if (clientSecret is null)
        {
            errors.Add("clientSecret is required.");
        }

        if (errors.Count > 0)
        {
            return new IdentitySourceConfigResult(null, errors);
        }

        if (clientSecret is not null)
        {
            try
            {
                protectedSecret = await protector.ProtectAsync(clientSecret, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                // The protector's configuration refusal names the setting, never the secret.
                return Invalid($"The client secret cannot be stored on this node: {ex.Message}");
            }
        }

        var config = new OidcSourceConfig
        {
            Issuer = issuer!,
            MetadataAddress = effectiveMetadata!,
            ClientId = clientId!,
            ClientSecretProtected = protectedSecret!,
            Scopes = scopes.Distinct(StringComparer.Ordinal).ToArray(),
            UserIdClaim = userIdClaim!,
            DirectorySourceId = directorySourceId,
            AllowedAlgorithms = algorithms.Distinct(StringComparer.Ordinal).ToArray(),
        };

        return new IdentitySourceConfigResult(JsonSerializer.Serialize(config, OidcSourceConfig.JsonOptions), []);
    }

    public string Redact(string storedConfig)
    {
        JsonObject result;
        try
        {
            result = JsonNode.Parse(storedConfig) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            result = [];
        }

        bool secretSet = result.Remove("clientSecretProtected", out JsonNode? secret) &&
                         secret is JsonValue value && value.TryGetValue(out string? blob) && !string.IsNullOrEmpty(blob);
        result.Remove("clientSecret");
        result["clientSecretSet"] = secretSet;
        return result.ToJsonString();
    }

    private static IdentitySourceConfigResult Invalid(string error) => new(null, [error]);

    private static string? Text(JsonElement input, string name, bool required, int maxLength, List<string> errors)
    {
        if (!input.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                errors.Add($"{name} is required.");
            }

            return null;
        }

        if (element.ValueKind != JsonValueKind.String ||
            element.GetString() is not { } value ||
            string.IsNullOrWhiteSpace(value) ||
            value.Length > maxLength ||
            value.Trim().Length != value.Length)
        {
            errors.Add($"{name} must be a non-empty string of at most {maxLength} characters without surrounding spaces.");
            return null;
        }

        return value;
    }

    private static string? HttpsUrl(JsonElement input, string name, bool required, List<string> errors)
    {
        string? value = Text(input, name, required, maxLength: 2048, errors);
        if (value is null)
        {
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 ||
            uri.Fragment.Length != 0)
        {
            errors.Add($"{name} must be an absolute https URL without user info, query or fragment.");
            return null;
        }

        return value;
    }

    private static string[]? Strings(JsonElement input, string name, List<string> errors)
    {
        if (!input.TryGetProperty(name, out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array ||
            element.EnumerateArray().Any(static e => e.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(e.GetString())))
        {
            errors.Add($"{name} must be an array of non-empty strings.");
            return null;
        }

        return element.EnumerateArray().Select(static e => e.GetString()!).ToArray();
    }

    // RFC 6749 section 3.3: scope-token = 1*( %x21 / %x23-5B / %x5D-7E )
    private static bool IsScopeToken(string scope) =>
        scope.Length is > 0 and <= 128 &&
        scope.All(static c => c == 0x21 || c is >= (char)0x23 and <= (char)0x5B || c is >= (char)0x5D and <= (char)0x7E);

    private static string Truncate(string value) => value.Length <= 64 ? value : value[..64];
}
