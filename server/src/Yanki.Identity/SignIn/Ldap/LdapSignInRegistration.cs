using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Identity.SignIn.Ldap;

/// <summary>
/// Registration point of the LDAP bind sign-in area. Owned by work package <c>m1-signin-windows</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class LdapSignInRegistration
{
    /// <summary>
    /// Adds the LDAP sign-in services and its rate limit policies (<c>Configure&lt;RateLimiterOptions&gt;</c>).
    /// Binds <see cref="IdentityConfigurationSections.Ldap"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }

    /// <summary>
    /// Maps <c>/api/v1/auth/ldap</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
    }
}
