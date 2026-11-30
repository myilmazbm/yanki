using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Search;

namespace Yanki.Data.SearchScopes;

/// <summary>
/// Registration hook of m3-search-query's SQL (this folder is m3-search-query's; called once from <c>AddYankiData</c>,
/// m3-contracts-seams): the search authorization read, <c>Yanki.Core.Search.ISearchScopeReader</c>.
/// </summary>
public static class SearchScopeDataRegistration
{
    /// <summary>Adds m3-search-query's data services: <see cref="SqlSearchScopeReader"/>.</summary>
    public static IServiceCollection AddSearchScopeData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ISearchScopeReader, SqlSearchScopeReader>();
        return services;
    }
}
