using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Identity;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// The M2 chat HTTP API (docs/protocol.md "HTTP API (M2)"). Ownership: the routes, handler signatures,
/// result unions and endpoint metadata below are frozen by m2-contracts-seams (they produce the committed
/// OpenAPI document); the handler bodies are m2-chat's.
/// </summary>
/// <remarks>
/// <para>Parameters that the protocol answers with its own bodies are bound as strings and parsed in the
/// body: a malformed conversation id in the path answers exactly like a well-formed unknown one
/// (<c>404 not_found</c>); a malformed or negative cursor or <c>limit</c> is <c>400 bad_request</c>; the
/// request bodies are read from <see cref="HttpContext.Request"/> so that a non-object, a missing field
/// or a malformed id is <c>400 bad_request</c> with the chat problem body, not the framework's. The
/// <c>Accepts</c> metadata documents the body shapes.</para>
/// <para>Every error is <see cref="ProblemHttpResult"/> with the chat problem body
/// (<see cref="ChatProblems"/>); 429 carries <c>Retry-After</c>. Until m2-chat fills them, the bodies answer
/// <c>501 not_implemented</c>.</para>
/// <para>Dependencies of the bodies come through <see cref="ChatEndpointServices"/> (m2-chat owns its
/// contents), so adding one never changes a signature.</para>
/// </remarks>
public static class ChatEndpoints
{
    /// <summary>OpenAPI tag of every chat endpoint.</summary>
    public const string Tag = "chat";

    /// <summary>Route prefix of the chat API.</summary>
    public const string RoutePrefix = "/api/v1";

    private const string ProblemContentType = "application/problem+json";

    /// <summary>Maps the chat endpoints. Every endpoint requires a session.</summary>
    public static RouteGroupBuilder MapYankiChat(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapGet("/sync", GetSyncAsync)
            .WithName("ChatSync")
            .WithSummary("Every current membership of the caller with its counters.")
            .Problems();

        group.MapGet("/conversations/{id}/messages", GetMessagesAsync)
            .WithName("ChatGetMessages")
            .WithSummary("A history page with its authoritative seq range.")
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapGet("/conversations/{id}/changes", GetChangesAsync)
            .WithName("ChatGetChanges")
            .WithSummary("Messages changed after a rev, with the authoritative rev range.")
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapGet("/conversations/{id}/members", GetMembersAsync)
            .WithName("ChatGetMembers")
            .WithSummary("The member list and its version.")
            .Problems(StatusCodes.Status404NotFound);

        group.MapPost("/conversations/dm", CreateDmAsync)
            .WithName("ChatCreateDm")
            .WithSummary("Creates the DM with a user, or returns the existing one.")
            .Accepts<CreateDmRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.ConversationCreate))
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost("/conversations/group", CreateGroupAsync)
            .WithName("ChatCreateGroup")
            .WithSummary("Creates a group, idempotent per (creator, requestId).")
            .Accepts<CreateGroupRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.ConversationCreate))
            .Problems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapPost("/conversations/{id}/members", AddMembersAsync)
            .WithName("ChatAddMembers")
            .WithSummary("Adds users to a group.")
            .Accepts<AddMembersRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.MemberAdd))
            .Problems(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapDelete("/conversations/{id}/members/{userId}", RemoveMemberAsync)
            .WithName("ChatRemoveMember")
            .WithSummary("Removes a member, or leaves when the target is the caller.")
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound);

        return group;
    }

    /// <summary>Every current membership of the caller with its counters (unpaged).</summary>
    internal static Task<Results<Ok<SyncResponse>, ProblemHttpResult>> GetSyncAsync(
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (context, services, cancellationToken);
        return Task.FromResult<Results<Ok<SyncResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>
    /// A history page with its authoritative seq range. Query: <c>beforeSeq</c> or <c>afterSeq</c> (at
    /// most one, int64 ≥ 0) and <c>limit</c> (1–100, default 50).
    /// </summary>
    internal static Task<Results<Ok<MessagePageResponse>, ProblemHttpResult>> GetMessagesAsync(
        string id,
        string? beforeSeq,
        string? afterSeq,
        string? limit,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (id, beforeSeq, afterSeq, limit, context, services, cancellationToken);
        return Task.FromResult<Results<Ok<MessagePageResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>
    /// Messages changed after a rev, with the authoritative rev range. Query: <c>sinceRev</c> (required,
    /// int64 ≥ 0) and <c>limit</c> (1–100, default 100).
    /// </summary>
    internal static Task<Results<Ok<ChangesPageResponse>, ProblemHttpResult>> GetChangesAsync(
        string id,
        string? sinceRev,
        string? limit,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (id, sinceRev, limit, context, services, cancellationToken);
        return Task.FromResult<Results<Ok<ChangesPageResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>The member list and its version, from one statement.</summary>
    internal static Task<Results<Ok<MembersResponse>, ProblemHttpResult>> GetMembersAsync(
        string id,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (id, context, services, cancellationToken);
        return Task.FromResult<Results<Ok<MembersResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>Creates the DM with a user (<c>201</c>), or returns the existing one (<c>200</c>).</summary>
    internal static Task<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>> CreateDmAsync(
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (context, services, cancellationToken);
        return Task.FromResult<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>Creates a group (<c>201</c>), idempotent per (creator, requestId) (<c>200</c>).</summary>
    internal static Task<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>> CreateGroupAsync(
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (context, services, cancellationToken);
        return Task.FromResult<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>Adds users to a group (owner decision pending: K9).</summary>
    internal static Task<Results<Ok<AddMembersResponse>, ProblemHttpResult>> AddMembersAsync(
        string id,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (id, context, services, cancellationToken);
        return Task.FromResult<Results<Ok<AddMembersResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>Removes a member (owner only, K9), or leaves when the target is the caller.</summary>
    internal static Task<Results<Ok<RemoveMemberResponse>, ProblemHttpResult>> RemoveMemberAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        _ = (id, userId, context, services, cancellationToken);
        return Task.FromResult<Results<Ok<RemoveMemberResponse>, ProblemHttpResult>>(ChatProblems.NotImplemented());
    }

    /// <summary>
    /// Documents 401 and 503 (every endpoint) and <paramref name="statusCodes"/> as chat problem responses
    /// (<see cref="ChatProblem"/>, with its <c>code</c>).
    /// </summary>
    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder builder, params int[] statusCodes)
    {
        builder.Produces<ChatProblem>(StatusCodes.Status401Unauthorized, ProblemContentType);
        foreach (int statusCode in statusCodes)
        {
            builder.Produces<ChatProblem>(statusCode, ProblemContentType);
        }

        return builder.Produces<ChatProblem>(StatusCodes.Status503ServiceUnavailable, ProblemContentType);
    }
}
