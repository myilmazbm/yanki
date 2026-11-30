using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Hosting;
using Yanki.Core.Operations;

namespace Yanki.Data.Operations;

/// <summary>
/// Registration hook of m3-ops' SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams): the
/// <c>metrics_1m</c> writer (<see cref="SqlOperationsStore"/>, used by the host's minute writer),
/// <see cref="IClientErrorSink"/> and its writer, <see cref="ILossAuditRecorder"/> and its writer, <see cref="IOperationsReader"/>
/// and the retention sweeper.
/// </summary>
/// <remarks>
/// Roles: the client error writer and the loss audit writer run where the intake and <c>/sync</c> run (api); the
/// retention sweeper runs on worker nodes. The loss audit recorder registered here replaces the disabled default that
/// <c>Modules</c> adds afterwards with <c>TryAdd</c>; with <c>Yanki:Operations:LossAuditEnabled</c> off it reports
/// <c>Enabled = false</c> and its writer returns at once.
/// </remarks>
public static class OperationsDataRegistration
{
    /// <summary>Adds m3-ops' data services.</summary>
    public static IServiceCollection AddOperationsData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<SqlOperationsStore>();
        services.TryAddSingleton<IOperationsReader, SqlOperationsReader>();

        services.TryAddSingleton<ClientErrorSink>();
        services.TryAddSingleton<IClientErrorSink>(static sp => sp.GetRequiredService<ClientErrorSink>());
        services.AddHostedServiceForRole<ClientErrorWriter>(NodeRole.Api);

        services.TryAddSingleton<LossAuditRecorder>();
        services.TryAddSingleton<ILossAuditRecorder>(static sp => sp.GetRequiredService<LossAuditRecorder>());
        services.AddHostedServiceForRole<LossAuditWriter>(NodeRole.Api);

        services.AddHostedServiceForRole<RetentionSweeper>(NodeRole.Worker);
        return services;
    }
}
