using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Search;

/// <summary>
/// Registration of the search index (m3-search-index owns this file; called once from <c>Modules.AddModules</c>,
/// m3-contracts-seams). m3-search-index registers its <c>Yanki.Core.Search.ISearchIndexEngine</c> here.
/// </summary>
public static class SearchIndexRegistration
{
    /// <summary>Adds the search index (none yet).</summary>
    public static IServiceCollection AddYankiSearchIndex(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        return services;
    }
}
