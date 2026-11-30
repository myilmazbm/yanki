using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;

namespace Yanki.Core.Users;

/// <summary>
/// Registration of the user directory module (m3-users owns this file and the folder). Called once from
/// <c>Modules.AddModules</c> (m3-contracts-seams).
/// </summary>
public static class UsersRegistration
{
    /// <summary>Adds the user directory module (binds <c>Yanki:Users</c>).</summary>
    public static IServiceCollection AddYankiUsers(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiUserDirectoryOptions(configuration);
        return services;
    }
}
