using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Data;

namespace Yanki.Data.Users;

/// <summary>
/// Registration hook of m3-users' SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams): the
/// directory, one instance per node, reachable as <see cref="IUserDirectory"/> and as <see cref="SqlUserDirectory"/> (its
/// <see cref="SqlUserDirectory.Invalidate"/>).
/// </summary>
public static class UserDataRegistration
{
    /// <summary>Adds <see cref="SqlUserDirectory"/> as the <see cref="IUserDirectory"/>.</summary>
    public static IServiceCollection AddUserData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<SqlUserDirectory>();
        services.TryAddSingleton<IUserDirectory>(static sp => sp.GetRequiredService<SqlUserDirectory>());
        return services;
    }
}
