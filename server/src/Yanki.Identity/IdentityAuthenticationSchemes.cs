namespace Yanki.Identity;

/// <summary>
/// Authentication scheme names shared between the identity areas, so an area can require a scheme it
/// does not register (the admin API requires <see cref="Session"/>, which the sessions area owns).
/// </summary>
public static class IdentityAuthenticationSchemes
{
    /// <summary>
    /// Yanki's own session: Bearer header or session cookie, resolved through
    /// <c>Yanki.Core.Sessions.ISessionAuthenticator</c>. Registered by the sessions area. Never the
    /// default scheme: endpoints require it with <c>RequireSession()</c>.
    /// </summary>
    public const string Session = "YankiSession";

    /// <summary>Negotiate (Kerberos, NTLM only when allowed); challenged only by the Negotiate sign-in endpoint.</summary>
    public const string Negotiate = "Negotiate";
}
