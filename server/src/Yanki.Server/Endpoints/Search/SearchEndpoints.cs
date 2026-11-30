using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Search;

/// <summary>
/// The M3 search endpoint (docs/protocol.md "Arama (M3, T10)"; P10, P18 f), on <c>api</c> nodes. Ownership: route,
/// signature, result union and metadata frozen by m3-contracts-seams; the body and <see cref="SearchEndpointServices"/>
/// are m3-search-query's (authorization read through <c>ISearchScopeReader</c>, the mesh <c>SearchService</c> with
/// failover, the search bucket <see cref="ChatRateBucket.Search"/>). The body answers <c>501 not_implemented</c> until then.
/// </summary>
public static class SearchEndpoints
{
    /// <summary>OpenAPI tag of the search endpoint.</summary>
    public const string Tag = "search";

    /// <summary>Maps the search endpoint. It requires a session.</summary>
    public static RouteGroupBuilder MapYankiSearch(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapGet("/search", SearchAsync)
            .WithName("Search")
            .WithSummary("M3: messages of the caller's conversations matching a query, newest first, paged.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Search))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        return group;
    }

    /// <summary>
    /// Query: <c>q</c>, <c>from</c> (repeatable, at most 20), <c>in</c>, <c>after</c>, <c>before</c> (RFC 3339 with
    /// <c>Z</c> or an offset), <c>limit</c> (1–50, default 20), <c>cursor</c>. Order of answers: docs/protocol.md
    /// "Arama (M3)".
    /// </summary>
    internal static Task<Results<Ok<SearchResponse>, ProblemHttpResult>> SearchAsync(
        string? q,
        [FromQuery(Name = "from")] string[]? from,
        [FromQuery(Name = "in")] string? @in,
        string? after,
        string? before,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] SearchEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<SearchResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
}

/// <summary>
/// Everything the search handler body depends on (one parameter, so a new dependency never changes the frozen
/// signature). m3-search-query owns this class and adds what the body needs. Singleton.
/// </summary>
public sealed class SearchEndpointServices(IOptions<SearchOptions> options, TimeProvider time, ILogger<SearchEndpointServices> logger)
{
    /// <summary>The search limits.</summary>
    public SearchOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the search endpoint (never the query text).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}

/// <summary>Services of the search endpoint; called once from <c>Modules.AddModules</c>. m3-search-query owns the body.</summary>
public static class SearchEndpointsRegistration
{
    /// <summary>Registers <see cref="SearchEndpointServices"/>.</summary>
    public static IServiceCollection AddYankiSearchEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<SearchEndpointServices>(sp));
        return services;
    }
}
