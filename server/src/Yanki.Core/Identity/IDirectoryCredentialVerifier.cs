namespace Yanki.Core.Identity;

/// <summary>Outcome of <see cref="IDirectoryCredentialVerifier.VerifyAsync"/>.</summary>
/// <remarks>
/// The distinctions are for the server's own log and audit entry. The sign-in endpoint answers the
/// client with one uniform failure for every non-<see cref="Verified"/> value, so a caller cannot
/// tell an unknown user from a wrong password.
/// </remarks>
public enum DirectoryCredentialStatus
{
    /// <summary>The bind succeeded and the user resolved to a Yanki user.</summary>
    Verified = 0,

    /// <summary>Unknown user, wrong password, or an empty password (never bound: an empty password is an anonymous bind).</summary>
    InvalidCredentials = 1,

    /// <summary>The account is disabled in the directory.</summary>
    AccountDisabled = 2,

    /// <summary>The account is locked out in the directory.</summary>
    AccountLocked = 3,

    /// <summary>The password has expired or must be changed before first use.</summary>
    PasswordExpired = 4,

    /// <summary>The UPN suffix belongs to no enabled, configured identity source; nothing was contacted.</summary>
    UnknownSource = 5,

    /// <summary>The source's directory could not be reached in time.</summary>
    SourceUnavailable = 6,
}

/// <summary>Result of <see cref="IDirectoryCredentialVerifier.VerifyAsync"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="User">The resolved user when <paramref name="Status"/> is <see cref="DirectoryCredentialStatus.Verified"/>, otherwise null.</param>
/// <param name="IdentitySourceId">The source the UPN suffix routed to, when one matched (for the audit entry).</param>
public sealed record DirectoryCredentialResult(
    DirectoryCredentialStatus Status,
    DirectoryUser? User,
    Guid? IdentitySourceId);

/// <summary>
/// Verifies a user name and password with an LDAP bind against the identity source the UPN suffix
/// selects. Implemented by Yanki.Identity <c>Directory</c> (m1-directory), which owns the source
/// configuration and the LDAP connection factory; called by the LDAP sign-in endpoint
/// (m1-signin-windows), which owns rate limiting, the uniform response and the session.
/// </summary>
/// <remarks>
/// Contract for implementations: route only to configured, enabled sources (never to a server named
/// by user input); refuse an empty password without binding; no plain-text simple bind (LDAPS or a
/// signed and sealed Negotiate bind); do not follow referrals; bound every call with a timeout. The
/// password is never logged, stored or put into an exception message.
/// </remarks>
public interface IDirectoryCredentialVerifier
{
    /// <summary>Verifies <paramref name="password"/> for <paramref name="userPrincipalName"/> (<c>user@suffix</c>).</summary>
    ValueTask<DirectoryCredentialResult> VerifyAsync(string userPrincipalName, string password, CancellationToken cancellationToken);
}
