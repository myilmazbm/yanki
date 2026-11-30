using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;

namespace Yanki.Search.Hosting;

/// <summary>
/// Registration of the search node (m3-search-node owns this file and <c>Yanki.Search/{Feed,Hosting,Rebuild}</c>;
/// called once from <c>Modules.AddModules</c>, m3-contracts-seams): <c>Yanki.Core.Search.ISearchIndexProvider</c>, the feed
/// and status hosted services (by role <c>search</c>, <c>AddHostedServiceForRole</c>), readiness and <c>doctor</c> checks.
/// </summary>
public static class SearchNodeRegistration
{
    /// <summary>Adds the search node (binds <c>Yanki:Search</c>).</summary>
    public static IServiceCollection AddYankiSearchNode(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddYankiSearchOptions(configuration);
        return services;
    }
}
