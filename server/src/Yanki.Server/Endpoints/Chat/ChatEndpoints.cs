using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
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
/// (<see cref="ChatProblems"/>); 429 carries <c>Retry-After</c>. A transient backend failure
/// (<see cref="DataUnavailableException"/>) is <c>503 unavailable</c>; any other exception reaches the host's
/// exception handler (<c>500 internal</c>).</para>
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
    internal static async Task<Results<Ok<SyncResponse>, ProblemHttpResult>> GetSyncAsync(
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        try
        {
            IReadOnlyList<SyncConversationRecord> rows = await services.Reader.ReadSyncAsync(principal.UserId, cancellationToken);
            var conversations = new List<SyncConversationDto>(rows.Count);
            foreach (SyncConversationRecord row in rows)
            {
                conversations.Add(ChatHttp.ToDto(row));
            }

            return TypedResults.Ok(new SyncResponse(conversations, services.Time.GetUtcNow()));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/sync", ex);
        }
    }

    /// <summary>
    /// A history page with its authoritative seq range. Query: <c>beforeSeq</c> or <c>afterSeq</c> (at
    /// most one, int64 ≥ 0) and <c>limit</c> (1–100, default 50).
    /// </summary>
    internal static async Task<Results<Ok<MessagePageResponse>, ProblemHttpResult>> GetMessagesAsync(
        string id,
        string? beforeSeq,
        string? afterSeq,
        string? limit,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        // The query is checked before the conversation, so its answer is the same for any path id.
        HistoryDirection direction = HistoryDirection.Latest;
        long cursor = 0;
        if (beforeSeq is not null && afterSeq is not null)
        {
            return ChatProblems.BadRequest();
        }

        if (beforeSeq is not null || afterSeq is not null)
        {
            direction = beforeSeq is not null ? HistoryDirection.Before : HistoryDirection.After;
            if (!ChatHttp.TryParseCursor(beforeSeq ?? afterSeq, out cursor))
            {
                return ChatProblems.BadRequest();
            }
        }

        if (!ChatHttp.TryParseLimit(limit, services.Options.HistoryDefaultLimit, ChatOptions.MaxPageLimit, out int pageSize))
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            HistoryPage? page = await services.Reader.ReadHistoryAsync(
                conversationId,
                principal.UserId,
                new HistoryQuery(direction, cursor, pageSize),
                cancellationToken);
            return page is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new MessagePageResponse(ChatHttp.ToDtos(page.Messages), page.RangeFrom, page.RangeTo, page.HasMore));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/conversations/{id}/messages", ex);
        }
    }

    /// <summary>
    /// Messages changed after a rev, with the authoritative rev range. Query: <c>sinceRev</c> (required,
    /// int64 ≥ 0) and <c>limit</c> (1–100, default 100).
    /// </summary>
    internal static async Task<Results<Ok<ChangesPageResponse>, ProblemHttpResult>> GetChangesAsync(
        string id,
        string? sinceRev,
        string? limit,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseCursor(sinceRev, out long since)
            || !ChatHttp.TryParseLimit(limit, services.Options.ChangesDefaultLimit, ChatOptions.MaxPageLimit, out int pageSize))
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            ChangesPage? page = await services.Reader.ReadChangesAsync(conversationId, principal.UserId, since, pageSize, cancellationToken);
            return page is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new ChangesPageResponse(ChatHttp.ToDtos(page.Changes), page.RangeFromRev, page.RangeToRev, page.HasMore));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/conversations/{id}/changes", ex);
        }
    }

    /// <summary>The member list and its version, from one statement.</summary>
    internal static async Task<Results<Ok<MembersResponse>, ProblemHttpResult>> GetMembersAsync(
        string id,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            // The caller's membership is decided on the list this statement returned (T4).
            ConversationMembersSnapshot? snapshot = await services.Reader.ReadMembersAsync(conversationId, cancellationToken);
            if (snapshot is null || !snapshot.Members.Any(m => m.UserId == principal.UserId))
            {
                return ChatProblems.NotFound();
            }

            var members = new List<MemberDto>(snapshot.Members.Count);
            foreach (MemberRecord member in snapshot.Members)
            {
                members.Add(new MemberDto(member.UserId, member.Role));
            }

            return TypedResults.Ok(new MembersResponse(snapshot.MembersRev, members));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/conversations/{id}/members", ex);
        }
    }

    /// <summary>Creates the DM with a user (<c>201</c>), or returns the existing one (<c>200</c>).</summary>
    internal static async Task<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>> CreateDmAsync(
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid peerId;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        if (request.TooLarge)
        {
            return ChatProblems.BodyTooLarge();
        }

        using (JsonDocument? body = request.Document)
        {
            if (body is null || !ChatHttp.TryGetId(body.RootElement, "userId", out peerId))
            {
                return ChatProblems.BadRequest();
            }
        }

        try
        {
            CreateConversationOutcome outcome = await services.Commands.CreateDmAsync(principal.UserId, peerId, cancellationToken);
            return MapCreation(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/conversations/dm", ex);
        }
    }

    /// <summary>Creates a group (<c>201</c>), idempotent per (creator, requestId) (<c>200</c>).</summary>
    internal static async Task<Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult>> CreateGroupAsync(
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        Guid requestId;
        List<Guid> memberUserIds;
        string? title = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        if (request.TooLarge)
        {
            return ChatProblems.BodyTooLarge();
        }

        using (JsonDocument? body = request.Document)
        {
            if (body is null
                || !ChatHttp.TryGetId(body.RootElement, "requestId", out requestId)
                || !ChatHttp.TryGetIdList(body.RootElement, "memberUserIds", out memberUserIds))
            {
                return ChatProblems.BadRequest();
            }

            // title: optional; null means absent; otherwise a non-empty string.
            if (body.RootElement.TryGetProperty("title", out JsonElement titleElement) && titleElement.ValueKind != JsonValueKind.Null)
            {
                if (titleElement.ValueKind != JsonValueKind.String || titleElement.GetString() is not { Length: > 0 } text)
                {
                    return ChatProblems.BadRequest();
                }

                title = text;
            }
        }

        try
        {
            CreateConversationOutcome outcome = await services.Commands.CreateGroupAsync(principal.UserId, requestId, memberUserIds, title, cancellationToken);
            return MapCreation(context, outcome);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/conversations/group", ex);
        }
    }

    /// <summary>Adds users to a group (K9).</summary>
    internal static async Task<Results<Ok<AddMembersResponse>, ProblemHttpResult>> AddMembersAsync(
        string id,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        // A malformed or oversized body is answered only after membership and type (docs/protocol.md order),
        // so it is passed on as "no list" / "too large" rather than refused here.
        List<Guid>? userIds = null;
        bool includeHistory = false;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null && ChatHttp.TryGetIdList(body.RootElement, "userIds", out List<Guid> listed))
            {
                userIds = listed;
                if (body.RootElement.TryGetProperty("includeHistory", out JsonElement history))
                {
                    switch (history.ValueKind)
                    {
                        case JsonValueKind.True:
                            includeHistory = true;
                            break;
                        case JsonValueKind.False:
                            break;
                        default:
                            userIds = null;
                            break;
                    }
                }
            }
        }

        try
        {
            MemberChangeOutcome outcome = await services.Commands.AddMembersAsync(conversationId, principal.UserId, userIds, includeHistory, request.TooLarge, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new AddMembersResponse(outcome.MembersRev, outcome.AddedUserIds))
                : Problem(context, outcome.Status, outcome.RetryAfter);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("POST /api/v1/conversations/{id}/members", ex);
        }
    }

    /// <summary>Removes a member (owner only, K9), or leaves when the target is the caller.</summary>
    internal static async Task<Results<Ok<RemoveMemberResponse>, ProblemHttpResult>> RemoveMemberAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        // A malformed target is a user that does not exist (docs/protocol.md "Kimlikler ve sayılar").
        Guid targetUserId = ChatHttp.TryParseId(userId, out Guid parsed) ? parsed : Guid.Empty;

        try
        {
            MemberChangeOutcome outcome = await services.Commands.RemoveMemberAsync(conversationId, principal.UserId, targetUserId, cancellationToken);
            return outcome.Status == ConversationOutcomeStatus.Ok
                ? TypedResults.Ok(new RemoveMemberResponse(outcome.MembersRev))
                : Problem(context, outcome.Status, outcome.RetryAfter);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("DELETE /api/v1/conversations/{id}/members/{userId}", ex);
        }
    }

    private static Results<Created<ConversationResponse>, Ok<ConversationResponse>, ProblemHttpResult> MapCreation(
        HttpContext context,
        CreateConversationOutcome outcome) => outcome.Status switch
        {
            ConversationOutcomeStatus.Created => TypedResults.Created((string?)null, new ConversationResponse(ChatHttp.ToDto(outcome.Conversation!))),
            ConversationOutcomeStatus.Existing => TypedResults.Ok(new ConversationResponse(ChatHttp.ToDto(outcome.Conversation!))),
            _ => Problem(context, outcome.Status, outcome.RetryAfter),
        };

    /// <summary>The problem answer of a failed use case.</summary>
    private static ProblemHttpResult Problem(HttpContext context, ConversationOutcomeStatus status, TimeSpan retryAfter) => status switch
    {
        ConversationOutcomeStatus.BadRequest => ChatProblems.BadRequest(),
        ConversationOutcomeStatus.Forbidden => ChatProblems.Forbidden(),
        ConversationOutcomeStatus.NotFound => ChatProblems.NotFound(),
        ConversationOutcomeStatus.LimitExceeded => ChatProblems.LimitExceeded(),
        ConversationOutcomeStatus.RateLimited => ChatProblems.RateLimited(context, retryAfter),
        ConversationOutcomeStatus.BodyTooLarge => ChatProblems.BodyTooLarge(),
        _ => throw new InvalidOperationException($"No problem answer for {status}."),
    };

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
