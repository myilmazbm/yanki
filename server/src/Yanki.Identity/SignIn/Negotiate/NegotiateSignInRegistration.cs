using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Identity.SignIn.Negotiate;

/// <summary>
/// Registration point of the Negotiate sign-in area. Owned by work package <c>m1-signin-windows</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class NegotiateSignInRegistration
{
    /// <summary>
    /// Adds the <see cref="IdentityAuthenticationSchemes.Negotiate"/> scheme (never the default: the challenge
    /// belongs to the sign-in endpoint only). Binds <see cref="IdentityConfigurationSections.Negotiate"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }

    /// <summary>
    /// Maps <c>/api/v1/auth/negotiate</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
    }
}
