namespace Yanki.Identity;

/// <summary>
/// Configuration sections of the identity module. Each area defines its own options class bound to
/// its section, with defaults in the class rather than in <c>appsettings.json</c>.
/// </summary>
public static class IdentityConfigurationSections
{
    /// <summary>Root of the module.</summary>
    public const string Root = "Yanki:Identity";

    /// <summary>Sessions, cookie and origin allow-list (m1-sessions).</summary>
    public const string Sessions = Root + ":Sessions";

    /// <summary>Directory sync and lookups (m1-directory).</summary>
    public const string Directory = Root + ":Directory";

    /// <summary>Negotiate/Kerberos sign-in, NTLM policy (m1-signin-windows).</summary>
    public const string Negotiate = Root + ":Negotiate";

    /// <summary>LDAP bind sign-in and its rate limits (m1-signin-windows).</summary>
    public const string Ldap = Root + ":Ldap";

    /// <summary>OIDC sign-in and the native-client handoff (m1-oidc).</summary>
    public const string Oidc = Root + ":Oidc";

    /// <summary>Admin API (m1-admin).</summary>
    public const string Admin = Root + ":Admin";
}
