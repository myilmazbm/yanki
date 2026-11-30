using System.Text.Json.Serialization;

namespace Yanki.Server.Endpoints.Users;

// The wire shapes of the M3 user directory (docs/protocol.md "Kullanıcı dizini", T7, K11 b). Frozen by
// m3-contracts-seams with the OpenAPI document.

/// <summary>A user as the directory shows it.</summary>
/// <param name="Id">The user.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="Active">Whether the user is active; always written.</param>
/// <param name="Upn">The user principal name; omitted when the source has none.</param>
public sealed record UserDto(
    Guid Id,
    string DisplayName,
    bool Active,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Upn = null)
{
    /// <summary>Never the name or the UPN.</summary>
    public override string ToString() => $"UserDto {{ Id = {Id}, Active = {Active} }}";
}

/// <summary>Body of <c>POST /api/v1/users/resolve</c>.</summary>
/// <param name="UserIds">1 to 200 ids; duplicates count once.</param>
public sealed record ResolveUsersRequest(IReadOnlyList<Guid> UserIds);

/// <summary>Response of <c>POST /api/v1/users/resolve</c> and <c>GET /api/v1/users/search</c>.</summary>
/// <param name="Users">Resolve: every known id, order undefined. Search: by folded display name, then id.</param>
public sealed record UsersResponse(IReadOnlyList<UserDto> Users);
