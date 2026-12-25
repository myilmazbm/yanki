using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Core.Media;
using Yanki.Core.Push;
using Yanki.Data.Chat;
using Yanki.Data.Cluster;
using Yanki.Data.Diagnostics;
using Yanki.Data.Jobs;
using Yanki.Data.Lineage;
using Yanki.Data.Operations;
using Yanki.Data.Push;
using Yanki.Data.Search;
using Yanki.Data.SearchScopes;
using Yanki.Data.Secrets;
using Yanki.Data.Teams;
using Yanki.Data.Users;

namespace Yanki.Data;

/// <summary>
/// Composition root of the data layer.
/// </summary>
public static class YankiDataServiceCollectionExtensions
{
    /// <summary>Name of the readiness health check registered for SQL Server.</summary>
    public const string HealthCheckName = "sql";

    /// <summary>
    /// Registers <see cref="YankiDbContext"/> (pooled, no-tracking, retry on transient failures) and
    /// every data-layer service: the migration runner, the M2 chat paths (message writer, read cursor,
    /// conversation reader and writer, delivery reader), the job queue, the cluster node registry, the
    /// <c>sql</c> readiness health check and the <c>sql</c> doctor check. Binds and validates
    /// <c>Yanki:Database</c>.
    /// </summary>
    public static IServiceCollection AddYankiData(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<DatabaseOptions>, ValidateDatabaseOptions>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddYankiIds();
        services.TryAddSingleton<SqlConnectionSource>();

        // Pooled: a message send costs one context rent instead of one context construction, which
        // matters because the model is large and the requests are tiny.
        services.AddDbContextPool<YankiDbContext>((serviceProvider, builder) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<DatabaseOptions>>().Value;

            builder.UseSqlServer(options.ConnectionString, sqlServer =>
            {
                if (options.MaxRetryCount > 0)
                {
                    sqlServer.EnableRetryOnFailure(options.MaxRetryCount);
                }

                sqlServer.CommandTimeout(options.CommandTimeoutSeconds);
            });

            // Nothing in Yanki reads an entity in order to mutate it through the change tracker;
            // writes go through explicit SQL or through short-lived tracked units of work that opt
            // back in with AsTracking().
            builder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        });

        services.TryAddScoped<IMigrationRunner, EfMigrationRunner>();

        // Stateless and connection-string only: no reason to build one per request. The M2 chat paths are raw
        // ADO.NET batches, callable without a DI scope (the hub and the mesh call them from singletons).
        services.TryAddSingleton<IChatMessageWriter, SqlChatMessageWriter>();
        services.TryAddSingleton<IReadCursorWriter, SqlReadCursorWriter>();
        services.TryAddSingleton<IConversationReader, SqlConversationReader>();
        services.TryAddSingleton<IConversationWriter, SqlConversationWriter>();
        services.TryAddSingleton<IDeliveryReader, SqlDeliveryReader>();
        services.TryAddSingleton<IJobQueue, SqlJobQueue>();
        services.TryAddSingleton<IClusterNodeRegistry, SqlClusterNodeRegistry>();

        // M3 (m3-contracts-seams): one hook per wave-1 package that writes SQL, each in its own folder. No registration
        // above names an M3 interface, so each package's TryAdd is the one that counts; the M3 members of the M2
        // interfaces live on the M2 classes registered above (m3-message-data).
        services.AddMessageData();
        services.AddTeamData();
        services.AddUserData();
        services.AddSearchData();
        services.AddSearchScopeData();
        services.AddOperationsData();

        // M5 (m5-schema): the device and subscription stores and the cluster's secrets (the secret store needs the key
        // ring's ISecretProtector, which the identity module registers). The call store is m5-calls' (Yanki.Data/Calls).
        // The M5 settings (Yanki:Media, Yanki:Push) are bound where the modules are registered (Modules.AddModules,
        // m5-integration), not here.
        services.TryAddSingleton<IDeviceRegistry, SqlDeviceRegistry>();
        services.TryAddSingleton<IPushSubscriptionStore, SqlPushSubscriptionStore>();
        services.TryAddSingleton<SqlClusterSecretStore>();
        services.TryAddSingleton<IMediaNodeKeyStore>(static provider => provider.GetRequiredService<SqlClusterSecretStore>());
        services.TryAddSingleton<IWebPushKeyStore>(static provider => provider.GetRequiredService<SqlClusterSecretStore>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, SqlDoctorCheck>());

        services.AddHealthChecks()
            .AddCheck<SqlHealthCheck>(HealthCheckName, HealthStatus.Unhealthy, ["ready"]);

        // No-op unless Yanki:Database:MigrateOnStartup is true; must be registered before the web
        // host appends Kestrel so the schema is current before the node starts listening.
        services.AddHostedService<MigrateOnStartupHostedService>();

        // The lineage of /sync, after the migration that may create its table. Read by the api nodes only.
        services.TryAddSingleton<IHistoryLineageStore, SqlHistoryLineageStore>();
        services.AddHostedServiceForRole<HistoryLineage>(NodeRole.Api);
        services.TryAddSingleton<IHistoryLineage>(static provider => provider.GetRequiredService<HistoryLineage>());

        return services;
    }
}
