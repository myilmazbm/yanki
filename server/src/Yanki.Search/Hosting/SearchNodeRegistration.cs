using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Search;

namespace Yanki.Search.Hosting;

/// <summary>
/// Registration of the search node (m3-search-node owns this file and <c>Yanki.Search/{Feed,Hosting,Rebuild}</c>;
/// called once from <c>Modules.AddModules</c>, m3-contracts-seams): <see cref="ISearchIndexProvider"/> (the
/// <see cref="SearchIndexHost"/>, started on <c>search</c> nodes), the change sweep (started on <c>worker</c> nodes), the
/// <c>search</c> readiness check and the <c>search-index</c>, <c>search-feed</c> and <c>search-retention</c> doctor checks.
/// </summary>
public static class SearchNodeRegistration
{
    /// <summary>Adds the search node (binds <c>Yanki:Search</c>).</summary>
    public static IServiceCollection AddYankiSearchNode(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiSearchOptions(configuration);
        services.TryAddSingleton<SearchNodeMetrics>();

        services.AddHostedServiceForRole<SearchIndexHost>(NodeRole.Search);
        services.TryAddSingleton<ISearchIndexProvider>(sp => sp.GetRequiredService<SearchIndexHost>());
        services.AddHostedServiceForRole<ChangeSweepService>(NodeRole.Worker);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, SearchIndexDoctorCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, SearchFeedDoctorCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, SearchRetentionDoctorCheck>());
        services.AddHealthChecks().AddCheck<SearchNodeHealthCheck>(SearchNodeHealthCheck.Name, HealthStatus.Unhealthy, ["ready"]);
        return services;
    }
}
