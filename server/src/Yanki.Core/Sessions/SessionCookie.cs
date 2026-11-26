namespace Yanki.Core.Sessions;

/// <summary>
/// The browser session cookie (decision K7). Its name is part of the contract between the HTTP
/// sign-in endpoints that set it (Yanki.Identity) and the realtime handshake that reads it
/// (Yanki.Realtime), so it lives here.
/// </summary>
/// <remarks>
/// The <c>__Host-</c> prefix makes the browser enforce <c>Secure</c>, <c>Path=/</c> and no
/// <c>Domain</c> attribute. The issuer additionally sets <c>HttpOnly</c> and <c>SameSite</c>.
/// The value is the same opaque token a Bearer client holds.
/// </remarks>
public static class SessionCookie
{
    /// <summary>Cookie name.</summary>
    public const string Name = "__Host-yanki_session";
}
