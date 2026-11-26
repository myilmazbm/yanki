using Microsoft.AspNetCore.Builder;

namespace Yanki.Identity;

/// <summary>Authorization policies of the identity module.</summary>
public static class IdentityAuthorizationPolicies
{
    /// <summary>
    /// The request must carry a valid Yanki session (Bearer header or session cookie), authenticated
    /// by the <see cref="IdentityAuthenticationSchemes.Session"/> scheme for this endpoint only.
    /// </summary>
    public const string Session = "YankiSession";
}

/// <summary>How an endpoint asks for a session.</summary>
public static class IdentityEndpointConventionBuilderExtensions
{
    /// <summary>
    /// Requires a valid session on this endpoint or group (policy <see cref="IdentityAuthorizationPolicies.Session"/>).
    /// The session handler runs for these endpoints only; there is no default scheme. Role checks
    /// (<c>IAuthz</c>) come on top, inside the endpoint, with <c>HttpContext.GetSessionPrincipal()</c>.
    /// </summary>
    public static TBuilder RequireSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.RequireAuthorization(IdentityAuthorizationPolicies.Session);
    }
}
