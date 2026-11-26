namespace Yanki.Identity.SignIn.Ldap;

/// <summary>Body of <c>POST /api/v1/auth/ldap</c> (<c>application/json</c> only). Any other member is ignored.</summary>
public sealed class LdapSignInRequest
{
    /// <summary>User principal name, <c>user@suffix</c>; the suffix selects the configured identity source.</summary>
    public string? UserName { get; set; }

    /// <summary>The directory password. Never logged, stored or echoed.</summary>
    public string? Password { get; set; }

    /// <summary>Never prints the password or the name.</summary>
    public override string ToString() => "LdapSignInRequest { <redacted> }";
}
