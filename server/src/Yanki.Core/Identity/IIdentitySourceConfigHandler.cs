using System.Text.Json;
using Yanki.Core.Domain;

namespace Yanki.Core.Identity;

/// <summary>Result of <see cref="IIdentitySourceConfigHandler.PrepareAsync"/>.</summary>
/// <param name="Config">The JSON to store in <c>identity_sources.config</c>; null when <paramref name="Errors"/> is not empty.</param>
/// <param name="Errors">Validation errors, one per problem, safe to return to an administrator (no secrets).</param>
public sealed record IdentitySourceConfigResult(string? Config, IReadOnlyList<string> Errors)
{
    /// <summary>True when the input was valid and <see cref="Config"/> is set.</summary>
    public bool IsValid => Errors.Count == 0 && Config is not null;

    /// <summary>Never prints the config: it holds bind names, endpoints and protected secrets.</summary>
    public override string ToString() =>
        $"IdentitySourceConfigResult {{ IsValid = {IsValid}, Errors = {Errors.Count}, Config = <redacted, {Config?.Length ?? 0} chars> }}";
}

/// <summary>
/// Owns the shape of <c>identity_sources.config</c> for one <see cref="IdentitySourceKind"/>, so the
/// admin API can create and update sources without knowing any provider's schema. Implemented by
/// Yanki.Identity <c>Directory</c> (Active Directory, m1-directory) and <c>SignIn/Oidc</c> (OIDC,
/// m1-oidc), one registration per kind; called by the admin API (m1-admin), which picks the handler
/// whose <see cref="Kind"/> matches and refuses a kind without one.
/// </summary>
public interface IIdentitySourceConfigHandler
{
    /// <summary>The source kind this handler understands.</summary>
    IdentitySourceKind Kind { get; }

    /// <summary>
    /// Validates the administrator's config object and returns the JSON to store. Secret fields
    /// present in <paramref name="input"/> are stored only through <see cref="ISecretProtector"/>;
    /// secret fields absent from it are carried over from <paramref name="existingConfig"/>, so an
    /// update does not have to resend a secret the API never returns.
    /// </summary>
    /// <remarks>Asynchronous because protecting a secret can reach a domain controller (DPAPI-NG).</remarks>
    /// <param name="input">The config object from the request body.</param>
    /// <param name="existingConfig">The stored config when updating, otherwise null.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    ValueTask<IdentitySourceConfigResult> PrepareAsync(JsonElement input, string? existingConfig, CancellationToken cancellationToken);

    /// <summary>
    /// Returns <paramref name="storedConfig"/> with every secret removed (a field may say that a
    /// secret is set, never what it is), for reading through the admin API.
    /// </summary>
    string Redact(string storedConfig);
}
