using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Identity.Admin;

/// <summary>
/// Registration point of the identity administration area. Owned by work package <c>m1-admin</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class AdminRegistration
{
    /// <summary>
    /// Registers the admin API services. Binds <see cref="IdentityConfigurationSections.Admin"/>.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }

    /// <summary>
    /// Maps the admin endpoints (identity sources, sync trigger, sessions) under <c>/api/v1/admin</c>.
    /// </summary>
    public static void MapEndpoints(RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
    }
}
