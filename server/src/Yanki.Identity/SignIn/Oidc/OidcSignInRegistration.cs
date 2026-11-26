using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Registration point of the OIDC sign-in area. Owned by work package <c>m1-oidc</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class OidcSignInRegistration
{
    /// <summary>
    /// Adds the OIDC relying party (decision K3), the OIDC <c>IIdentitySourceConfigHandler</c> and the
    /// native-client handoff. Binds <see cref="IdentityConfigurationSections.Oidc"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }

    /// <summary>
    /// Maps the OIDC start, callback and handoff endpoints under <c>/api/v1/auth</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
    }
}
