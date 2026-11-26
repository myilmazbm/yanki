using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Identity.Admin;
using Yanki.Identity.Authorization;
using Yanki.Identity.Directory;
using Yanki.Identity.Handoff;
using Yanki.Identity.Secrets;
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
/// the node behaves as in M0: no rate limit policy exists, no endpoint requires a session, and the
/// realtime handshake keeps the fail-closed (or development) authenticator. There is never a default
/// authentication scheme: an endpoint that needs a session asks for it with
/// <see cref="IdentityEndpointConventionBuilderExtensions.RequireSession{TBuilder}"/>, so health
/// probes, ping and the <c>/ws</c> upgrade never run a session lookup.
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

        // No default scheme, ever. The sessions area adds the YankiSession scheme, the sign-in areas
        // their own (Negotiate, OIDC) to the same builder; endpoints name the scheme through a policy.
        services.AddAuthentication();
        services.AddAuthorization(static options => options.AddPolicy(
            IdentityAuthorizationPolicies.Session,
            static policy => policy
                .AddAuthenticationSchemes(IdentityAuthenticationSchemes.Session)
                .RequireAuthenticatedUser()));

        // Policies are added by the areas that need them through Configure<RateLimiterOptions>.
        services.AddRateLimiter(static options => options.RejectionStatusCode = StatusCodes.Status429TooManyRequests);

        // Owned by m1-foundation: the cluster key ring with ISecretProtector (K6), and the one-time
        // hand-over store (K3).
        SecretsRegistration.AddServices(services, configuration);
        services.TryAddSingleton<ISignInHandoffStore, SqlSignInHandoffStore>();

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
