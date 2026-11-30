using Microsoft.Extensions.DependencyInjection;

namespace Yanki.Data.Search;

/// <summary>
/// Registration hook of m3-search-node's SQL (its folder; called once from <c>AddYankiData</c>, m3-contracts-seams):
/// <c>Yanki.Core.Search.ISearchFeedReader</c>, <c>ISearchNodeStatusStore</c> and the change-table sweep.
/// </summary>
public static class SearchDataRegistration
{
    /// <summary>Adds m3-search-node's data services (none yet).</summary>
    public static IServiceCollection AddSearchData(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }
}
