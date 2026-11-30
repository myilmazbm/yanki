using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Data.Users;

/// <summary>
/// Registration hook of m3-users' SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams). m3-users
/// registers its <c>Yanki.Core.Data.IUserDirectory</c> implementation here with <c>TryAddSingleton</c>.
/// </summary>
public static class UserDataRegistration
{
    /// <summary>Adds m3-users' data services (none yet).</summary>
    public static IServiceCollection AddUserData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }
}
