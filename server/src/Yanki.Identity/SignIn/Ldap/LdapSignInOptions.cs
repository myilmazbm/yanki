namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// The LDAP bind sign-in form, section <see cref="IdentityConfigurationSections.Ldap"/>. Identity sources,
/// servers and suffixes are not configured here: they belong to the directory area
/// (<see cref="IdentityConfigurationSections.Directory"/> and <c>identity_sources</c>).
/// </summary>
public sealed class LdapSignInOptions
{
    /// <summary>Largest <see cref="MaxFailuresPerUser"/> the node accepts.</summary>
    public const int MaxFailuresPerUserLimit = 10;

    /// <summary>Whether <c>/api/v1/auth/ldap</c> answers at all (404 when off).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Failed attempts one sign-in name may make inside <see cref="FailureWindow"/>, cluster-wide (they are
    /// counted from <c>audit_logs</c>), before the form stops asking the directory. A success resets the
    /// count. Must stay below the domain's account lockout threshold minus the number of nodes (two
    /// nodes can race one attempt each past the count); the default 3 is below the CIS recommendation
    /// of 5 and the Windows default of 10.
    /// </summary>
    public int MaxFailuresPerUser { get; set; } = 3;

    /// <summary>Sliding window of <see cref="MaxFailuresPerUser"/>; at least the domain's lockout observation window.</summary>
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Attempts one client address may make inside <see cref="ClientAddressWindow"/>, on one node.</summary>
    public int MaxAttemptsPerClientAddress { get; set; } = 20;

    /// <summary>Sliding window of <see cref="MaxAttemptsPerClientAddress"/>.</summary>
    public TimeSpan ClientAddressWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Plain HTTP is accepted only on an explicit insecure lab node: copied from
    /// <c>Yanki:Server:AllowInsecureHttp</c> at registration, not configurable here.
    /// </summary>
    internal bool AllowInsecureHttp { get; set; }
}
