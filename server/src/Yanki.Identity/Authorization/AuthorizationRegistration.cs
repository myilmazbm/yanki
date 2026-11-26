using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Identity.Authorization;

/// <summary>
/// Registration point of the authorization area. Owned by work package <c>m1-admin</c>
/// (<c>docs/m1-plan.md</c> section 3): only that package edits this file and the folder it is in.
/// </summary>
internal static class AuthorizationRegistration
{
    /// <summary>
    /// Registers <c>IAuthz</c>, the single authorization decision point.
    /// </summary>
    public static void AddServices(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
    }
}
