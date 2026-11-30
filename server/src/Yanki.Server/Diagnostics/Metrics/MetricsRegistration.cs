using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// Registration of m3-ops' host-side services (this folder; called once from <c>Modules.AddModules</c>,
/// m3-contracts-seams): binds <c>Yanki:Operations</c>, the minute metrics listener and its writer (every node, every
/// role), and the exit code monitor (T11). The SQL side (client errors, loss audit, retention, the admin reads) is
/// registered by <c>Yanki.Data.Operations.OperationsDataRegistration</c>.
/// </summary>
/// <remarks>
/// The Chat and Data instruments the seams name but nobody produces yet (<c>yanki.chat.command_duration</c>,
/// <c>yanki.data.call_duration</c>) are not produced here: the series of <see cref="MinuteSeriesCatalog"/> read the
/// instruments the hot paths already record (the inbound request duration per frame type, the append's connection wait
/// and statement time), so no decorator is put on the send path for a duplicate number.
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

        services.TryAddSingleton<HostExitMonitor>();
        services.AddHostedService(static sp => sp.GetRequiredService<HostExitMonitor>());
        return services;
    }
}
