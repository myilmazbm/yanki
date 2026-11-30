using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Text;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Users;

/// <summary>
/// The M3 user directory (docs/protocol.md "Kullanıcı dizini"; T7, K11 b). Ownership: routes, signatures, result unions
/// and metadata frozen by m3-contracts-seams; the bodies and <see cref="UserEndpointServices"/> are m3-users'. Both
/// routes draw from the directory bucket (<see cref="ChatRateBucket.Directory"/>), after the format checks and before
/// the read. The feature level does not gate them (P19 b: it gates only what a node announces).
/// </summary>
public static class UserEndpoints
{
    /// <summary>OpenAPI tag of the directory endpoints.</summary>
    public const string Tag = "users";

    /// <summary>Maps the directory endpoints. Every endpoint requires a session.</summary>
    public static RouteGroupBuilder MapYankiUsers(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapPost("/users/resolve", ResolveAsync)
            .WithName("UsersResolve")
            .WithSummary("M3: names of users by id (every identity source).")
            .Accepts<ResolveUsersRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Directory))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status429TooManyRequests);

        group.MapGet("/users/search", SearchAsync)
            .WithName("UsersSearch")
            .WithSummary("M3: active users whose folded name or UPN starts with the folded query.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Directory))
            .ChatProblemResponses(StatusCodes.Status400BadRequest, StatusCodes.Status429TooManyRequests);

        return group;
    }

    // The doc comments of these two handlers are the frozen OpenAPI summaries; the rules live in plain comments.
    // Resolve order (docs/protocol.md "Kullanıcı dizini"): body format, an empty list or more than 200 distinct ids ->
    // 400; the directory bucket -> 429; the read. Unknown ids are left out.

    /// <summary>Resolves ids to users.</summary>
    internal static async Task<Results<Ok<UsersResponse>, ProblemHttpResult>> ResolveAsync(
        HttpContext context,
        [FromServices] UserEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        long started = services.Time.GetTimestamp();
        HashSet<Guid> ids;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        if (request.TooLarge)
        {
            return Finish(services, ResolveType, started, ChatProblems.BodyTooLarge(), ChatProblems.Codes.LimitExceeded);
        }

        using (JsonDocument? body = request.Document)
        {
            // Duplicates count once (the 200 bound is on distinct ids, like the 250 of the member-add routes).
            if (body is null || !ChatHttp.TryGetIdList(body.RootElement, "userIds", out List<Guid> listed)
                || (ids = [.. listed]).Count is 0 or > UserDirectoryOptions.MaxResolveIds)
            {
                return Finish(services, ResolveType, started, ChatProblems.BadRequest(), ChatProblems.Codes.BadRequest);
            }
        }

        if (!services.TryTake(principal.UserId, out TimeSpan retryAfter))
        {
            return Finish(services, ResolveType, started, ChatProblems.RateLimited(context, retryAfter), ChatProblems.Codes.RateLimited);
        }

        try
        {
            IReadOnlyList<DirectoryUserRecord> users = await services.Directory.ResolveAsync(ids, cancellationToken);
            return Finish(services, ResolveType, started, TypedResults.Ok(ToResponse(users)), Ok);
        }
        catch (DataUnavailableException ex)
        {
            return Finish(services, ResolveType, started, services.Unavailable("POST /api/v1/users/resolve", ex), ChatProblems.Codes.Unavailable);
        }
    }

    // Search order: format -> 400; the directory bucket -> 429; the read (active users only, by the folded display name,
    // then id).

    /// <summary>Prefix search. Query: <c>q</c> (1–100 code points after trimming), <c>limit</c> (1–50, default 20).</summary>
    internal static async Task<Results<Ok<UsersResponse>, ProblemHttpResult>> SearchAsync(
        string? q,
        string? limit,
        HttpContext context,
        [FromServices] UserEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        long started = services.Time.GetTimestamp();
        string query = q?.Trim() ?? string.Empty;
        int length = CodePoints(query);
        if (length is < 1 or > UserDirectoryOptions.MaxQueryLength
            || !ChatHttp.TryParseLimit(limit, UserDirectoryOptions.SearchDefaultLimit, UserDirectoryOptions.SearchMaxLimit, out int pageSize))
        {
            return Finish(services, SearchType, started, ChatProblems.BadRequest(), ChatProblems.Codes.BadRequest);
        }

        if (!services.TryTake(principal.UserId, out TimeSpan retryAfter))
        {
            return Finish(services, SearchType, started, ChatProblems.RateLimited(context, retryAfter), ChatProblems.Codes.RateLimited);
        }

        try
        {
            IReadOnlyList<DirectoryUserRecord> users = await services.Directory.SearchAsync(NameFolding.Fold(query), pageSize, cancellationToken);
            return Finish(services, SearchType, started, TypedResults.Ok(ToResponse(users)), Ok);
        }
        catch (DataUnavailableException ex)
        {
            return Finish(services, SearchType, started, services.Unavailable("GET /api/v1/users/search", ex), ChatProblems.Codes.Unavailable);
        }
    }

    private const string ResolveType = "resolve";
    private const string SearchType = "search";
    private const string Ok = "ok";

    /// <summary>The wire users: exactly the protocol's four fields, nothing else of the person.</summary>
    private static UsersResponse ToResponse(IReadOnlyList<DirectoryUserRecord> users)
    {
        var dtos = new UserDto[users.Count];
        for (int i = 0; i < dtos.Length; i++)
        {
            DirectoryUserRecord user = users[i];
            dtos[i] = new UserDto(user.Id, user.DisplayName, user.Active, user.Upn);
        }

        return new UsersResponse(dtos);
    }

    /// <summary>Unicode code points of <paramref name="text"/> (a lone surrogate counts as one).</summary>
    private static int CodePoints(string text)
    {
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private static Results<Ok<UsersResponse>, ProblemHttpResult> Finish(
        UserEndpointServices services, string type, long started, Results<Ok<UsersResponse>, ProblemHttpResult> answer, string result)
    {
        services.Record(type, result, services.Time.GetElapsedTime(started));
        return answer;
    }
}
