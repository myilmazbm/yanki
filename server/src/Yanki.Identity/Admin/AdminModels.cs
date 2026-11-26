using System.Text.Json;
using System.Text.Json.Serialization;
using Yanki.Core.Domain;

namespace Yanki.Identity.Admin;

/// <summary>An identity source as the admin API shows it. Secrets are never included.</summary>
/// <param name="Id">Row id.</param>
/// <param name="Kind">Source kind.</param>
/// <param name="Name">Operator-facing name, unique.</param>
/// <param name="HomeDomain">Federation domain of the source's users; fixed at creation.</param>
/// <param name="Enabled">Whether sign-in and sync use the source.</param>
/// <param name="Config">
/// The kind-specific configuration with every secret removed by the kind's handler (a field may say
/// that a secret is set, never what it is); null when the source has no configuration or no handler
/// for its kind is installed.
/// </param>
/// <param name="CreatedAt">Creation time.</param>
/// <param name="UpdatedAt">Time of the last change.</param>
public sealed record IdentitySourceResponse(
    Guid Id,
    [property: JsonConverter(typeof(KebabCaseEnumConverter<IdentitySourceKind>))] IdentitySourceKind Kind,
    string Name,
    string HomeDomain,
    bool Enabled,
    JsonElement? Config,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Body of <c>POST /api/v1/admin/identity-sources</c>.</summary>
/// <param name="Kind">Source kind; one with an installed configuration handler.</param>
/// <param name="Name">Operator-facing name, unique, at most 128 characters.</param>
/// <param name="HomeDomain">Federation domain of the source's users, at most 255 characters.</param>
/// <param name="Enabled">Whether sign-in and sync use the source.</param>
/// <param name="Config">The kind-specific configuration object; secrets may be included and are stored protected.</param>
public sealed record CreateIdentitySourceRequest(
    [property: JsonConverter(typeof(KebabCaseEnumConverter<IdentitySourceKind>))] IdentitySourceKind Kind,
    string Name,
    string HomeDomain,
    bool Enabled,
    JsonElement Config);

/// <summary>Body of <c>PUT /api/v1/admin/identity-sources/{id}</c>. Kind and home domain cannot change.</summary>
/// <param name="Name">Operator-facing name, unique, at most 128 characters.</param>
/// <param name="Enabled">Whether sign-in and sync use the source.</param>
/// <param name="Config">
/// The complete kind-specific configuration (as read, edited). A secret left out keeps its stored
/// value; a secret included replaces it.
/// </param>
public sealed record UpdateIdentitySourceRequest(
    string Name,
    bool Enabled,
    JsonElement Config);

/// <summary>Response of <c>POST /api/v1/admin/identity-sources/{id}/sync</c>.</summary>
/// <param name="JobId">The job that will run the sync; the same id while one is already pending or running.</param>
public sealed record SyncRequestedResponse(Guid JobId);

/// <summary>An active session as the admin API lists it. The token is never stored, so never shown.</summary>
/// <param name="Id">Session id.</param>
/// <param name="UserId">The session's user.</param>
/// <param name="DeviceId">Device the session belongs to, when the client named one.</param>
/// <param name="AuthMethod">How the user proved their identity.</param>
/// <param name="IssuedAt">Issue time.</param>
/// <param name="ExpiresAt">Current expiry.</param>
/// <param name="LastSeenAt">Last recorded use (coarse).</param>
/// <param name="IpAddress">Client address at issue time.</param>
/// <param name="UserAgent">Client user agent at issue time.</param>
public sealed record SessionResponse(
    Guid Id,
    Guid UserId,
    Guid? DeviceId,
    [property: JsonConverter(typeof(KebabCaseEnumConverter<SessionAuthMethod>))] SessionAuthMethod AuthMethod,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset LastSeenAt,
    string? IpAddress,
    string? UserAgent);

/// <summary>Response of <c>DELETE /api/v1/admin/users/{userId}/sessions</c>.</summary>
/// <param name="Revoked">Number of sessions this call revoked.</param>
public sealed record SessionsRevokedResponse(int Revoked);

/// <summary>Enum values as kebab-case strings (<c>active-directory</c>); integers are refused.</summary>
/// <typeparam name="TEnum">The enum.</typeparam>
internal sealed class KebabCaseEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false)
    where TEnum : struct, Enum;
