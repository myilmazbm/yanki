namespace Yanki.Core.Domain;

/// <summary>
/// A directory (or local store) that users are provisioned from. Table <c>identity_sources</c>.
/// </summary>
public sealed class IdentitySource
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    public IdentitySourceKind Kind { get; set; }

    /// <summary>Stable operator-facing name, unique across the deployment (e.g. <c>corp.local</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Federation domain the users of this source belong to.</summary>
    public string HomeDomain { get; set; } = string.Empty;

    /// <summary>
    /// Provider specific settings as JSON (bind DN, filters, endpoints, admin group). A secret the
    /// source cannot do without (bind password of an untrusted forest, OIDC client secret) is stored
    /// here only as a DPAPI-NG blob protected to the nodes' security group (decision K6, see
    /// <c>Yanki.Core.Identity.ISecretProtector</c>); never in clear text.
    /// </summary>
    public string? Config { get; set; }

    public bool Enabled { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// A person (or bot) that can sign in and be addressed. Table <c>users</c>.
/// </summary>
public sealed class User
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    public Guid IdentitySourceId { get; set; }

    /// <summary>Identifier in the source directory (objectGUID, sub, uid). Null for local accounts.</summary>
    public string? ExternalId { get; set; }

    /// <summary>Federation domain this user belongs to. Local users carry the deployment's own domain.</summary>
    public string HomeDomain { get; set; } = string.Empty;

    /// <summary>
    /// Login name, unique per <see cref="HomeDomain"/>. For directory users this is the lower-cased
    /// UPN (decision K8); a collision between two sources is reported, never merged.
    /// </summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>
    /// Windows security identifier in string form (<c>S-1-5-21-...</c>), from <c>objectSid</c>.
    /// Negotiate/Kerberos resolves the signed-in user by this value. Unique when present; null for
    /// local accounts and for sources that are not Active Directory.
    /// </summary>
    public string? Sid { get; set; }

    /// <summary>User principal name as the directory spells it (case preserved). Informational; lookups use <see cref="UserName"/>.</summary>
    public string? Upn { get; set; }

    public string DisplayName { get; set; } = string.Empty;

    public string? Email { get; set; }

    /// <summary>Object key of the avatar blob in the file store.</summary>
    public string? AvatarKey { get; set; }

    public string? JobTitle { get; set; }

    public string? Department { get; set; }

    public UserState State { get; set; }

    /// <summary>
    /// org_admin derived from the identity source's admin group (decision K9). Recomputed by every
    /// directory sync and sign-in refresh.
    /// </summary>
    public bool IsOrgAdmin { get; set; }

    /// <summary>
    /// org_admin granted explicitly by the emergency CLI (<c>yanki admin grant</c>, decision K9).
    /// Directory sync never changes it, so a grant survives a sync that finds no group membership.
    /// The effective role is <c>IsOrgAdmin || IsOrgAdminGranted</c>.
    /// </summary>
    public bool IsOrgAdminGranted { get; set; }

    public bool IsBot { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>Last time any session of this user was seen. Coarse (updated by the presence job).</summary>
    public DateTime? LastSeenAt { get; set; }
}

/// <summary>
/// One client installation of one user. Push tokens hang off this row. Table <c>devices</c>.
/// </summary>
public sealed class Device
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public DevicePlatform Platform { get; set; }

    /// <summary>Human readable device name shown in "your devices".</summary>
    public string Name { get; set; } = string.Empty;

    public PushKind PushKind { get; set; }

    /// <summary>Transport token; unique when present so a token is never fanned out twice.</summary>
    public string? PushToken { get; set; }

    public string? AppVersion { get; set; }

    public DateTime? LastSeenAt { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// An authenticated session. The opaque token is never stored, only its hash. Table <c>sessions</c>.
/// </summary>
public sealed class Session
{
    /// <summary>Clustered primary key, sequential GUID. Surfaces as <c>SessionPrincipal.SessionId</c>.</summary>
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public Guid? DeviceId { get; set; }

    /// <summary>Base64 of SHA-256 over the bearer token. Unique.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTime IssuedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime LastSeenAt { get; set; }

    /// <summary>Client address at issue time (IPv4 or IPv6 text form).</summary>
    public string? IpAddress { get; set; }

    public string? UserAgent { get; set; }

    /// <summary>How the user proved their identity when this session was issued.</summary>
    public SessionAuthMethod AuthMethod { get; set; }

    /// <summary>
    /// Set when the session is revoked (sign-out, admin action, disabled user). Every node polls
    /// this column (filtered index) to close the session's open connections (decision K4).
    /// </summary>
    public DateTime? RevokedAt { get; set; }
}

/// <summary>
/// How a <see cref="Session"/> was authenticated. Stored as <c>tinyint</c>; values are permanent and
/// only ever appended.
/// </summary>
public enum SessionAuthMethod
{
    /// <summary>Not recorded (sessions issued before the column existed).</summary>
    Unknown = 0,

    /// <summary>Negotiate, completed with Kerberos.</summary>
    Kerberos = 1,

    /// <summary>Negotiate, completed with NTLM (only when configuration allows it, decision K5).</summary>
    Ntlm = 2,

    /// <summary>User name and password verified by an LDAP bind against the user's identity source.</summary>
    LdapBind = 3,

    /// <summary>OpenID Connect (ADFS), the server acting as relying party (decision K3).</summary>
    Oidc = 4,
}

/// <summary>
/// One-time hand-over of a completed sign-in to a native client (decision K3): the OIDC callback runs
/// in the system browser, the native app redeems the code for a session on any node. Table
/// <c>sign_in_handoffs</c>.
/// </summary>
public sealed class SignInHandoff
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    /// <summary>Base64 of SHA-256 over the one-time code. Unique; the code itself is never stored.</summary>
    public string CodeHash { get; set; } = string.Empty;

    /// <summary>The user the code signs in.</summary>
    public Guid UserId { get; set; }

    /// <summary>How the identity behind the code was proven; becomes the session's method.</summary>
    public SessionAuthMethod AuthMethod { get; set; }

    /// <summary>
    /// What binds the code to the client that started the sign-in (for OIDC the PKCE S256 challenge
    /// the native client sent); redemption must present a matching value.
    /// </summary>
    public string ClientBinding { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    /// <summary>Codes live seconds, not minutes; expired rows are purged along this column.</summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>Set by the first redemption attempt, successful or not. A consumed code never works again.</summary>
    public DateTime? ConsumedAt { get; set; }
}

/// <summary>
/// One key of the ASP.NET Data Protection key ring shared by every node (decision K6). The XML is
/// encrypted with DPAPI-NG to the configured protection descriptor. Rows are never updated or deleted:
/// a retired key is still needed to unprotect what it protected. Table <c>data_protection_keys</c>.
/// </summary>
public sealed class DataProtectionKey
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    /// <summary>Name the key manager gives the element (<c>key-&lt;guid&gt;</c>).</summary>
    public string? FriendlyName { get; set; }

    /// <summary>The key element as XML (encrypted payload inside).</summary>
    public string Xml { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}
