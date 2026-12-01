using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Search;

namespace Yanki.Data.Search;

/// <summary>
/// Registration hook of m3-search-node's SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams):
/// <see cref="ISearchFeedReader"/>, <see cref="ISearchNodeStatusStore"/> and <see cref="ISearchNodeSql"/> (the settle and
/// repair reads, the retention state and the change-table sweep). Stateless singletons; nothing is constructed on a node
/// that does not use them.
/// </summary>
public static class SearchDataRegistration
{
    /// <summary>Adds m3-search-node's data services.</summary>
    public static IServiceCollection AddSearchData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ISearchFeedReader, SqlSearchFeedReader>();
        services.TryAddSingleton<ISearchNodeStatusStore, SqlSearchNodeStatusStore>();
        services.TryAddSingleton<ISearchNodeSql, SqlSearchNodeSql>();
        return services;
    }
}
