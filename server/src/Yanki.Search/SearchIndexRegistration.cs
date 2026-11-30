using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Search;
using Yanki.Search.Index;

namespace Yanki.Search;

/// <summary>
/// Registration of the search index (m3-search-index owns this file; called once from <c>Modules.AddModules</c>,
/// m3-contracts-seams): the Lucene.NET <see cref="ISearchIndexEngine"/>. Nothing runs until a search node opens an
/// index; the engine checks the Turkish culture then (P18 (d)).
/// </summary>
public static class SearchIndexRegistration
{
    /// <summary>Adds the search index engine.</summary>
    public static IServiceCollection AddYankiSearchIndex(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISearchIndexEngine, LuceneSearchIndexEngine>();
        return services;
    }
}
