using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Yanki.Identity.Admin;
using Yanki.Identity.Sessions;
using Yanki.Identity.SignIn.Ldap;
using Yanki.Identity.SignIn.Negotiate;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.Identity;

/// <summary>Maps the identity module's HTTP endpoints.</summary>
public static class IdentityEndpointRouteBuilderExtensions
{
    /// <summary>Route prefix of the sign-in and session endpoints.</summary>
    public const string AuthRoutePrefix = "/api/v1/auth";

    /// <summary>Route prefix of the administration endpoints.</summary>
    public const string AdminRoutePrefix = "/api/v1/admin";

    /// <summary>
    /// Maps every identity endpoint under <see cref="AuthRoutePrefix"/> and
    /// <see cref="AdminRoutePrefix"/>. Each area adds its routes to the group it is handed; with every
    /// area empty nothing is mapped.
    /// </summary>
    public static IEndpointRouteBuilder MapYankiIdentity(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder auth = endpoints.MapGroup(AuthRoutePrefix);
        SessionsRegistration.MapEndpoints(auth);
        NegotiateSignInRegistration.MapEndpoints(auth);
        LdapSignInRegistration.MapEndpoints(auth);
        OidcSignInRegistration.MapEndpoints(auth);

        RouteGroupBuilder admin = endpoints.MapGroup(AdminRoutePrefix);
        AdminRegistration.MapEndpoints(admin);

        return endpoints;
    }
}
