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
    /// The <see cref="SessionCookie.Name"/> cookie, attached by a browser. On the WebSocket it is used
    /// only when <c>Hello.token</c> is empty (decision K7).
    /// </summary>
    Cookie = 1,
}

/// <summary>
/// The input of <see cref="ISessionAuthenticator.AuthenticateAsync"/>: the opaque session token plus
/// the request context an implementation needs to judge it (decision K7).
/// </summary>
/// <param name="Token">The opaque session token. May be empty (nothing was presented); never logged.</param>
/// <param name="Kind">Where the token came from.</param>
/// <param name="Origin">
/// The request's <c>Origin</c> header when it has one (browsers send it on every WebSocket upgrade
/// and on cross-origin and state-changing HTTP requests), otherwise <see langword="null"/>.
/// </param>
public readonly record struct SessionCredential(string Token, SessionCredentialKind Kind, string? Origin)
{
    /// <summary>A token presented explicitly (<c>Hello.token</c> or <c>Authorization: Bearer</c>).</summary>
    public static SessionCredential Bearer(string token, string? origin = null) =>
        new(token ?? string.Empty, SessionCredentialKind.Bearer, origin);

    /// <summary>A token taken from the session cookie.</summary>
    public static SessionCredential Cookie(string token, string? origin) =>
        new(token ?? string.Empty, SessionCredentialKind.Cookie, origin);

    /// <summary>Never prints the token, so a credential that ends up in a log or an assertion message leaks nothing.</summary>
    public override string ToString() =>
        $"SessionCredential {{ Kind = {Kind}, Origin = {Origin ?? "<none>"}, Token = <redacted, {Token?.Length ?? 0} chars> }}";
}
