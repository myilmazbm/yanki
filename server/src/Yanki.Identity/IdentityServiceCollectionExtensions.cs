using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Identity.Admin;
using Yanki.Identity.Authorization;
using Yanki.Identity.Directory;
using Yanki.Identity.Sessions;
using Yanki.Identity.SignIn.Ldap;
using Yanki.Identity.SignIn.Negotiate;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.Identity;

/// <summary>
/// Registers the identity module. Pair with
/// <see cref="IdentityEndpointRouteBuilderExtensions.MapYankiIdentity"/>; the host wires both in
/// <c>Modules</c> and places <c>UseAuthentication</c>, <c>UseAuthorization</c> and
/// <c>UseRateLimiter</c> in its pipeline, which is why the services those middlewares need are
/// registered here unconditionally.
/// </summary>
/// <remarks>
/// Each sub-area owns exactly one registration class in its own folder (<c>docs/identity.md</c>
/// "Kayıt noktaları") and is called from here in a fixed order. With every registration class empty
/// the node behaves as in M0: no authentication scheme is the default, no rate limit policy exists,
/// and the realtime handshake keeps the fail-closed (or development) authenticator.
/// </remarks>
public static class IdentityServiceCollectionExtensions
{
    /// <summary>Adds the identity module.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The assembled configuration; sub-areas bind their own <c>Yanki:Identity:*</c> section.</param>
    public static IServiceCollection AddYankiIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // No default scheme here: the sessions area sets it together with the handler it registers,
        // and the sign-in areas add their own schemes (Negotiate, OIDC) to the same builder.
        services.AddAuthentication();
        services.AddAuthorization();

        // Policies are added by the areas that need them through Configure<RateLimiterOptions>.
        services.AddRateLimiter(static options => options.RejectionStatusCode = StatusCodes.Status429TooManyRequests);

        SessionsRegistration.AddServices(services, configuration);
        DirectoryRegistration.AddServices(services, configuration);
        NegotiateSignInRegistration.AddServices(services, configuration);
        LdapSignInRegistration.AddServices(services, configuration);
        OidcSignInRegistration.AddServices(services, configuration);
        AuthorizationRegistration.AddServices(services, configuration);
        AdminRegistration.AddServices(services, configuration);

        return services;
    }
}
