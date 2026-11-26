using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Identity;

namespace Yanki.Identity.Authorization;

/// <summary>
/// Registration point of the authorization area. Owned by work package <c>m1-admin</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class AuthorizationRegistration
{
    /// <summary>
    /// Registers <c>IAuthz</c>, the single authorization decision point, and one authorization policy
    /// per <see cref="AuthzAction"/> (see <see cref="AuthzEndpointConventionBuilderExtensions.RequireAuthz{TBuilder}"/>).
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddSingleton<IOrgAdminLookup, SqlOrgAdminLookup>();
        services.AddSingleton<IAuthz, Authz>();
        services.AddSingleton<IAuthorizationHandler, AuthzRequirementHandler>();

        services.Configure<AuthorizationOptions>(static options =>
        {
            // The policies name no scheme: RequireAuthz combines each with the session policy,
            // which authenticates with the YankiSession scheme only.
            foreach (AuthzAction action in Enum.GetValues<AuthzAction>())
            {
                options.AddPolicy(
                    AuthzEndpointConventionBuilderExtensions.PolicyName(action),
                    policy => policy.AddRequirements(new AuthzRequirement(action)));
            }
        });
    }
}
