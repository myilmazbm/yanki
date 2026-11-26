using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Registration point of the sessions area. Owned by work package <c>m1-sessions</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class SessionsRegistration
{
    /// <summary>
    /// Registers the real <c>ISessionAuthenticator</c> (a plain <c>AddSingleton</c>, which wins over the
    /// realtime module's fail-closed and development fallbacks), <c>ISessionIssuer</c>, <c>ISessionRevoker</c>,
    /// the <see cref="IdentityAuthenticationSchemes.Session"/> handler (never the default scheme), <see cref="ISignInCompleter"/>, the revocation poll
    /// and the expiry sweep. Binds <see cref="IdentityConfigurationSections.Sessions"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }

    /// <summary>
    /// Maps sign-out and other session endpoints under <c>/api/v1/auth</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
    }
}
