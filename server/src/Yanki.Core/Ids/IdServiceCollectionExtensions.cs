using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Yanki.Core.Ids;

/// <summary>Registration of the process's id source.</summary>
public static class IdServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="UuidV7.Shared"/> as the <see cref="UuidV7"/> singleton (the same instance static callers
    /// use, so the process keeps one monotonic source). Idempotent; modules that need ids may call it themselves.
    /// </summary>
    public static IServiceCollection AddYankiIds(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(UuidV7.Shared);
        return services;
    }
}
