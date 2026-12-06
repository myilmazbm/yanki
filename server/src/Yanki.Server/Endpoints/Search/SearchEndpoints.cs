using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Search;
using Yanki.Identity;
using Yanki.Realtime.Cluster;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Search;

/// <summary>
/// The M3 search endpoint (docs/protocol.md "Arama (M3, T10)"; P10, P18 f), on <c>api</c> nodes. Ownership: route,
/// signature, result union and metadata frozen by m3-contracts-seams; the body and <see cref="SearchEndpointServices"/>
/// are m3-search-query's: the authorization read through <see cref="ISearchScopeReader"/> for every request, the mesh
/// <c>SearchService</c> through <see cref="ISearchMeshClient"/> (failover and deadline inside), the search bucket
/// <see cref="ChatRateBucket.Search"/>.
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
    /// <c>Z</c> or an offset), <c>has</c> (M4: <c>file</c>, only messages with attachments), <c>limit</c> (1–50, default
    /// 20), <c>cursor</c>. Order of answers: docs/protocol.md "Arama (M3)".
    /// </summary>
    // (Not in the doc comment: the OpenAPI document is generated from it and is frozen.) The order: format (400),
    // lengths and counts (422), the search bucket (429), the authorization read (404 for `in` without membership, 422
    // above the scope limit), the search node (400 for a refused cursor, 503 when no ready node answered), the page.
    internal static async Task<Results<Ok<SearchResponse>, ProblemHttpResult>> SearchAsync(
        string? q,
        [FromQuery(Name = "from")] string[]? from,
        [FromQuery(Name = "in")] string? @in,
        string? after,
        string? before,
        string? has,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] SearchEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        long started = services.Time.GetTimestamp();
        (Results<Ok<SearchResponse>, ProblemHttpResult> answer, string result, int scopes) =
            await AnswerAsync(principal.UserId, q, from, @in, after, before, has, limit, cursor, context, services, cancellationToken);
        services.Metrics.Record(services.Time.GetElapsedTime(started), result, scopes);
        return answer;
    }

    private static async Task<(Results<Ok<SearchResponse>, ProblemHttpResult> Answer, string Result, int Scopes)> AnswerAsync(
        Guid userId,
        string? q,
        string[]? from,
        string? @in,
        string? after,
        string? before,
        string? has,
        string? limit,
        string? cursor,
        HttpContext context,
        SearchEndpointServices services,
        CancellationToken cancellationToken)
    {
        // 1. Format: every parameter is read before any count is judged, so a malformed request is 400 whatever else.
        string[] senderTexts = from ?? [];
        var senders = new List<Guid>(Math.Min(senderTexts.Length, SearchOptions.MaxSenders));
        foreach (string senderText in senderTexts)
        {
            if (!ChatHttp.TryParseId(senderText, out Guid sender))
            {
                return (ChatProblems.BadRequest(), Result.BadRequest, 0);
            }

            if (!senders.Contains(sender))
            {
                senders.Add(sender);
            }
        }

        Guid? conversationId = null;
        if (@in is not null)
        {
            if (!ChatHttp.TryParseId(@in, out Guid id))
            {
                return (ChatProblems.BadRequest(), Result.BadRequest, 0);
            }

            conversationId = id;
        }

        DateTimeOffset? afterTime = null;
        DateTimeOffset? beforeTime = null;
        if (after is not null)
        {
            if (!ChatTimestampConverter.TryParse(after, out DateTimeOffset value))
            {
                return (ChatProblems.BadRequest(), Result.BadRequest, 0);
            }

            afterTime = value;
        }

        if (before is not null)
        {
            if (!ChatTimestampConverter.TryParse(before, out DateTimeOffset value))
            {
                return (ChatProblems.BadRequest(), Result.BadRequest, 0);
            }

            beforeTime = value;
        }

        // M4: `has` names one kind of content; `file` is the only one.
        if (has is not null && !string.Equals(has, HasFile, StringComparison.Ordinal))
        {
            return (ChatProblems.BadRequest(), Result.BadRequest, 0);
        }

        if (!ChatHttp.TryParseLimit(limit, SearchOptions.DefaultLimit, SearchOptions.MaxLimit, out int pageSize))
        {
            return (ChatProblems.BadRequest(), Result.BadRequest, 0);
        }

        byte[] cursorBytes = [];
        if (!string.IsNullOrEmpty(cursor) && !SearchCursor.TryDecode(cursor, out cursorBytes))
        {
            return (ChatProblems.BadRequest(), Result.BadRequest, 0);
        }

        SearchQueryTextStatus text = SearchQueryText.TryParse(q, out _);
        bool filtered = senderTexts.Length > 0 || conversationId is not null || afterTime is not null || beforeTime is not null || has is not null;
        if (text == SearchQueryTextStatus.Empty && !filtered)
        {
            return (ChatProblems.BadRequest(), Result.BadRequest, 0);
        }

        // 2. Lengths and counts.
        if (text is SearchQueryTextStatus.TooLong or SearchQueryTextStatus.TooManyTerms || senderTexts.Length > SearchOptions.MaxSenders)
        {
            return (ChatProblems.LimitExceeded(), Result.LimitExceeded, 0);
        }

        // 3. The search bucket: spent by every well-formed request, a non-member's included (nothing leaks through it).
        if (!services.Bucket.TryTake(userId, services.Options.RequestsPerSecond, services.Options.Burst, out TimeSpan retryAfter))
        {
            return (ChatProblems.RateLimited(context, retryAfter), Result.RateLimited, 0);
        }

        // 4. The authorization read, from SQL for this request (T10: never a cached membership).
        SearchScopeRead read;
        try
        {
            read = await services.Scopes.ReadScopesAsync(userId, conversationId, SearchOptions.MaxScopes, cancellationToken);
        }
        catch (DataUnavailableException ex)
        {
            return (services.Unavailable("GET /api/v1/search", ex), Result.Unavailable, 0);
        }

        if (!read.IsMember)
        {
            return (ChatProblems.NotFound(), Result.NotFound, 0);
        }

        if (read.TooMany)
        {
            return (ChatProblems.LimitExceeded(), Result.LimitExceeded, 0);
        }

        // Nothing visible anywhere, or a time window that ends before any message: an empty page without asking.
        if (read.Scopes.Count == 0 || beforeTime is { } end && end <= DateTimeOffset.UnixEpoch)
        {
            return (TypedResults.Ok(new SearchResponse([])), Result.Ok, read.Scopes.Count);
        }

        // 5. A search node.
        var query = new SearchIndexQuery(
            q ?? string.Empty,
            read.Scopes,
            senders,
            afterTime is { } start && start > DateTimeOffset.UnixEpoch ? start.UtcDateTime : null,
            beforeTime?.UtcDateTime,
            pageSize,
            cursorBytes,
            HasFile: has is not null);
        SearchCallResult call = await services.Client.SearchAsync(query, cancellationToken);
        switch (call.Status)
        {
            case SearchCallStatus.Invalid:
                return (ChatProblems.BadRequest(), Result.BadRequest, read.Scopes.Count);
            case SearchCallStatus.Unavailable:
                return (ChatProblems.Unavailable(), Result.Unavailable, read.Scopes.Count);
        }

        return (TypedResults.Ok(services.ToResponse(read.Scopes, call)), Result.Ok, read.Scopes.Count);
    }

    /// <summary>The one value of <c>has</c> (M4).</summary>
    private const string HasFile = "file";

    /// <summary>The closed set of <c>result</c> tags (<c>YankiInstruments.TagValues.SearchResults</c>).</summary>
    private static class Result
    {
        public const string Ok = "ok";
        public const string BadRequest = "bad_request";
        public const string NotFound = "not_found";
        public const string LimitExceeded = "limit_exceeded";
        public const string RateLimited = "rate_limited";
        public const string Unavailable = "unavailable";
    }
}

/// <summary>
/// Everything the search handler body depends on (one parameter, so a new dependency never changes the frozen
/// signature). m3-search-query owns this class and adds what the body needs. Singleton.
/// </summary>
public sealed class SearchEndpointServices(
    IOptions<SearchOptions> options,
    TimeProvider time,
    ILogger<SearchEndpointServices> logger,
    ISearchScopeReader scopes,
    ISearchMeshClient client,
    IMeterFactory meters)
{
    /// <summary>The search limits.</summary>
    public SearchOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the search endpoint (never the query text).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The authorization read (T10).</summary>
    public ISearchScopeReader Scopes { get; } = scopes ?? throw new ArgumentNullException(nameof(scopes));

    /// <summary>The way to a search node (failover and deadline inside).</summary>
    public ISearchMeshClient Client { get; } = client ?? throw new ArgumentNullException(nameof(client));

    /// <summary>The search bucket, one per user on this node (<see cref="SearchOptions.RequestsPerSecond"/>, <see cref="SearchOptions.Burst"/>).</summary>
    public TokenBucketSet<Guid> Bucket { get; } = new(time);

    /// <summary>The endpoint's instruments.</summary>
    internal SearchEndpointMetrics Metrics { get; } = new(meters ?? throw new ArgumentNullException(nameof(meters)));

    /// <summary>One line per second for the 503s of the search endpoint (<see cref="DataFailureLog"/>).</summary>
    private LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>Logs why (rate-limited; never the query) and answers <c>503 unavailable</c>.</summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }

    /// <summary>
    /// The HTTP page of a search node's answer. A hit outside the scopes read for this request (another conversation,
    /// or below the frontier) is dropped and logged: the index filters, but access is never the index's to decide.
    /// </summary>
    internal SearchResponse ToResponse(IReadOnlyList<SearchScope> scopes, SearchCallResult call)
    {
        var results = new List<SearchResultDto>(call.Hits.Count);
        Dictionary<Guid, long>? frontiers = null;
        int dropped = 0;
        foreach (SearchHitRecord hit in call.Hits)
        {
            frontiers ??= Frontiers(scopes);
            if (!frontiers.TryGetValue(hit.ConversationId, out long visibleFrom) || hit.Seq < visibleFrom)
            {
                dropped++;
                continue;
            }

            var highlights = new List<HighlightDto>(hit.Highlights.Count);
            foreach (SearchHighlight highlight in hit.Highlights)
            {
                highlights.Add(new HighlightDto(highlight.Start, highlight.End));
            }

            results.Add(new SearchResultDto(
                hit.MessageId,
                hit.ConversationId,
                hit.Seq,
                hit.SenderId,
                new DateTimeOffset(DateTime.SpecifyKind(hit.CreatedAt, DateTimeKind.Utc)),
                hit.Snippet,
                highlights,
                hit.ParentId,
                Attachments(hit.Attachments)));
        }

        if (dropped > 0)
        {
            SearchEndpointLog.HitsOutsideScopes(Logger, dropped);
        }

        return new SearchResponse(results, call.NextCursor.IsEmpty ? null : SearchCursor.Encode(call.NextCursor.Span));
    }

    /// <summary>M4: a hit's files, or null (the field is omitted) when it has none.</summary>
    private static List<SearchAttachmentDto>? Attachments(IReadOnlyList<SearchAttachment>? attachments)
    {
        if (attachments is not { Count: > 0 })
        {
            return null;
        }

        var files = new List<SearchAttachmentDto>(attachments.Count);
        foreach (SearchAttachment attachment in attachments)
        {
            var highlights = new List<HighlightDto>(attachment.Highlights?.Count ?? 0);
            foreach (SearchHighlight highlight in attachment.Highlights ?? [])
            {
                highlights.Add(new HighlightDto(highlight.Start, highlight.End));
            }

            files.Add(new SearchAttachmentDto(attachment.Name, attachment.MediaType, attachment.Size, highlights));
        }

        return files;
    }

    private static Dictionary<Guid, long> Frontiers(IReadOnlyList<SearchScope> scopes)
    {
        var map = new Dictionary<Guid, long>(scopes.Count);
        foreach (SearchScope scope in scopes)
        {
            map[scope.ConversationId] = scope.VisibleFromSeq;
        }

        return map;
    }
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
