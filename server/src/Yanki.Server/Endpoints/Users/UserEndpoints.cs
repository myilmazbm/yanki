using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Users;

/// <summary>
/// The M3 user directory (docs/protocol.md "Kullanıcı dizini"; T7, K11 b). Ownership: routes, signatures, result unions
/// and metadata frozen by m3-contracts-seams; the bodies and <see cref="UserEndpointServices"/> are m3-users'. Both
/// routes draw from the directory bucket (<see cref="ChatRateBucket.Directory"/>). Every body answers
/// <c>501 not_implemented</c> until m3-users fills it.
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

    /// <summary>Resolves ids to users.</summary>
    internal static Task<Results<Ok<UsersResponse>, ProblemHttpResult>> ResolveAsync(
        HttpContext context,
        [FromServices] UserEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<UsersResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());

    /// <summary>Prefix search. Query: <c>q</c> (1–100 code points after trimming), <c>limit</c> (1–50, default 20).</summary>
    internal static Task<Results<Ok<UsersResponse>, ProblemHttpResult>> SearchAsync(
        string? q,
        string? limit,
        HttpContext context,
        [FromServices] UserEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<UsersResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
}
