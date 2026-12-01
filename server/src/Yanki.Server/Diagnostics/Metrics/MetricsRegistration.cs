using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// Registration of m3-ops' host-side services (this folder; called once from <c>Modules.AddModules</c>,
/// m3-contracts-seams): binds <c>Yanki:Operations</c>, the minute metrics listener and its writer (every node, every
/// role), and the exit code monitor with the host fault flag it reads (T11). The SQL side (client errors, loss audit,
/// retention, the admin reads) is registered by <c>Yanki.Data.Operations.OperationsDataRegistration</c>.
/// </summary>
/// <remarks>
/// The Chat and Data instruments the seams name (<c>yanki.chat.command_duration</c>, <c>yanki.data.call_duration</c>) are
/// not produced (P20, the m3-ops entry): the series of <see cref="MinuteSeriesCatalog"/> read the instruments the hot
/// paths already record (the inbound request duration per frame type, the append's connection wait and statement time,
/// the web host's request duration per route), so no decorator is put on a hot path for a duplicate number.
/// </remarks>
public static class MetricsRegistration
{
    /// <summary>Adds m3-ops' host-side services.</summary>
    public static IServiceCollection AddYankiOperations(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiOperationsOptions(configuration);

        services.TryAddSingleton(static _ => new MinuteMetricsCollector(MinuteSeriesCatalog.All));
        services.AddHostedService<MinuteMetricsService>();

        services.TryAddSingleton<HostFault>();
        services.TryAddSingleton<HostExitMonitor>();
        services.AddHostedService(static sp => sp.GetRequiredService<HostExitMonitor>());

        // The fault drill exists only on a node whose configuration asks for it (never in normal operation).
        if (FaultDrillService.IsArmed(configuration))
        {
            services.AddHostedService<FaultDrillService>();
        }

        return services;
    }
}
