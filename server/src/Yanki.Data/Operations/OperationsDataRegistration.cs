using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Data.Operations;

/// <summary>
/// Registration hook of m3-ops' SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams): the
/// <c>metrics_1m</c> writer, <c>Yanki.Core.Operations.IClientErrorSink</c>, <c>ILossAuditRecorder</c> (registered here
/// replaces the disabled default), <c>IOperationsReader</c> and the retention sweeper.
/// </summary>
public static class OperationsDataRegistration
{
    /// <summary>Adds m3-ops' data services (none yet).</summary>
    public static IServiceCollection AddOperationsData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }
}
