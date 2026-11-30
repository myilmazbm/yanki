namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Why a browser's OIDC return failed, as the web application's sign-in page shows it (plan M3 P17 (i)). A closed
/// set: the page has one message per value, and nothing else ever travels in the redirect.
/// </summary>
internal enum OidcReturnError
{
    /// <summary><c>oidc_expired</c>: the attempt is stale, was already used, or was started in another browser; start again.</summary>
    Expired,

    /// <summary><c>oidc_provider</c>: the identity provider did not complete the sign-in (cancelled or refused there).</summary>
    Provider,

    /// <summary><c>oidc_account</c>: the provider signed the user in, but the account is unknown here or not active.</summary>
    Account,

    /// <summary><c>oidc_unavailable</c>: OIDC sign-in cannot run on this node now (configuration, provider or a transient failure).</summary>
    Unavailable,

    /// <summary><c>oidc_failed</c>: any other refusal (token validation, missing claim, no session issued).</summary>
    Failed,
}

/// <summary>
/// The web application's sign-in page, where the OIDC callback sends a browser whose sign-in failed instead of leaving
/// it on a JSON answer (plan M3 P17 (i); <c>docs/identity-oidc.md</c>). Off until the host enables it, which it does
/// only on a node that serves the web application under <c>Yanki:Server:PublicUrl</c>; while off, the callback keeps
/// its problem answers. A native client whose state was read is never sent here: it returns to its own redirect URI with
/// error=access_denied as before. A return the callback cannot attribute (OIDC off, an invalid or missing state) comes here
/// whoever made it, a native client's system browser included.
/// </summary>
/// <remarks>
/// Every location is built once, from the public origin and a fixed code, when the page is enabled: nothing from the
/// identity provider's answer or from the request is ever part of it, so it cannot be turned into an open redirect.
/// </remarks>
public sealed class OidcWebSignInPage
{
    /// <summary>The application's sign-in route.</summary>
    public const string Path = "/signin";

    /// <summary>Query parameter that carries the code.</summary>
    public const string ErrorParameter = "error";

    private static readonly OidcReturnError[] AllErrors = Enum.GetValues<OidcReturnError>();

    private volatile string[]? _locations;

    /// <summary>Whether failed browser returns are redirected to the sign-in page.</summary>
    public bool IsEnabled => _locations is not null;

    /// <summary>
    /// Turns the redirect on. Called once at startup by the host that serves the web application.
    /// </summary>
    /// <param name="publicOrigin">The origin of <c>Yanki:Server:PublicUrl</c> (absolute http or https; path ignored).</param>
    public void Enable(Uri publicOrigin)
    {
        ArgumentNullException.ThrowIfNull(publicOrigin);
        if (!publicOrigin.IsAbsoluteUri ||
            (publicOrigin.Scheme != Uri.UriSchemeHttps && publicOrigin.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("The public origin must be an absolute http or https URI.", nameof(publicOrigin));
        }

        string origin = publicOrigin.GetLeftPart(UriPartial.Authority);
        var locations = new string[AllErrors.Length];
        foreach (OidcReturnError error in AllErrors)
        {
            locations[(int)error] = $"{origin}{Path}?{ErrorParameter}={CodeOf(error)}";
        }

        _locations = locations;
    }

    /// <summary>The wire code of <paramref name="error"/> (<c>docs/identity-oidc.md</c>).</summary>
    internal static string CodeOf(OidcReturnError error) => error switch
    {
        OidcReturnError.Expired => "oidc_expired",
        OidcReturnError.Provider => "oidc_provider",
        OidcReturnError.Account => "oidc_account",
        OidcReturnError.Unavailable => "oidc_unavailable",
        _ => "oidc_failed",
    };

    /// <summary>The code the browser is shown for a refusal reason.</summary>
    internal static OidcReturnError Classify(OidcFailure failure) => failure switch
    {
        OidcFailure.InvalidState or OidcFailure.StateExpired or OidcFailure.CorrelationMismatch or OidcFailure.StateReplayed
            => OidcReturnError.Expired,
        OidcFailure.ProviderError => OidcReturnError.Provider,
        OidcFailure.UnknownUser or OidcFailure.InactiveUser => OidcReturnError.Account,
        OidcFailure.SourceUnavailable or OidcFailure.MetadataUnavailable or OidcFailure.TokenEndpointError
            => OidcReturnError.Unavailable,
        _ => OidcReturnError.Failed,
    };

    /// <summary>The absolute location for <paramref name="error"/>, or null while the page is off.</summary>
    internal string? LocationOf(OidcReturnError error) => _locations?[(int)error];
}
