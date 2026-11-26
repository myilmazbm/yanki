namespace Yanki.Core.Sessions;

/// <summary>Where a <see cref="SessionCredential"/> was found.</summary>
public enum SessionCredentialKind
{
    /// <summary>
    /// Presented explicitly: <c>Hello.token</c> on the WebSocket, or <c>Authorization: Bearer</c> on
    /// HTTP. Desktop (Tauri), mobile and scripted clients.
    /// </summary>
    Bearer = 0,

    /// <summary>
    /// The <see cref="SessionCookie.Name"/> cookie, attached by a browser. The caller has already
    /// applied the <see cref="OriginAllowList"/> rule before building such a credential (decision K7).
    /// </summary>
    Cookie = 1,
}

/// <summary>
/// The input of <see cref="ISessionAuthenticator.AuthenticateAsync"/>: the opaque session token and
/// where it came from. It deliberately carries no request context: the Origin decision for a cookie
/// is the caller's and is taken before the token is looked up at all.
/// </summary>
/// <param name="Token">The opaque session token. May be empty (nothing was presented); never logged.</param>
/// <param name="Kind">Where the token came from.</param>
public readonly record struct SessionCredential(string Token, SessionCredentialKind Kind)
{
    /// <summary>A token presented explicitly (<c>Hello.token</c> or <c>Authorization: Bearer</c>).</summary>
    public static SessionCredential Bearer(string token) => new(token ?? string.Empty, SessionCredentialKind.Bearer);

    /// <summary>A token taken from the session cookie of a request whose Origin the caller has accepted.</summary>
    public static SessionCredential Cookie(string token) => new(token ?? string.Empty, SessionCredentialKind.Cookie);

    /// <summary>Never prints the token, so a credential that ends up in a log or an assertion message leaks nothing.</summary>
    public override string ToString() =>
        $"SessionCredential {{ Kind = {Kind}, Token = <redacted, {Token?.Length ?? 0} chars> }}";
}
