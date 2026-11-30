using Yanki.Core.Configuration;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// Registration of the minute metrics listener and the Chat and Data instruments' producers (m3-ops owns this folder;
/// called once from <c>Modules.AddModules</c>, m3-contracts-seams). Binds <c>Yanki:Operations</c>.
/// </summary>
public static class MetricsRegistration
{
    /// <summary>Adds m3-ops' host-side services (none yet).</summary>
    public static IServiceCollection AddYankiOperations(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiOperationsOptions(configuration);
        return services;
    }
}
