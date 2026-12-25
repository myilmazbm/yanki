using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Operations;
using Yanki.Identity;
using Yanki.Realtime.Hub.Inbound;
using Yanki.Server.Endpoints.Calls;
using Yanki.Server.Endpoints.Files;
using Yanki.Server.Endpoints.Media;
using Yanki.Server.Endpoints.Push;
using Yanki.Server.Endpoints.Updates;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>
/// The M2 chat HTTP API (docs/protocol.md "HTTP API (M2)") and M3's chat routes (thread page, reaction detail, loss
/// audit digest). Ownership: the routes, handler signatures, result unions and endpoint metadata below are frozen by
/// m2-contracts-seams and m3-contracts-seams (they produce the committed OpenAPI document); the handler bodies are
/// m2-chat's and m3-chat's.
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
            .Problems(StatusCodes.Status429TooManyRequests);

        group.MapGet("/conversations/{id}/messages", GetMessagesAsync)
            .WithName("ChatGetMessages")
            .WithSummary("A history page with its authoritative seq range.")
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapGet("/conversations/{id}/changes", GetChangesAsync)
            .WithName("ChatGetChanges")
            .WithSummary("Messages changed after a rev, with the authoritative rev range.")
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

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

        // M3 (m3-contracts-seams): signatures frozen with the OpenAPI document; the bodies are m3-chat's.
        group.MapGet("/conversations/{id}/threads/{rootId}", GetThreadAsync)
            .WithName("ChatGetThread")
            .WithSummary("M3: a thread page: the root (when visible) and its visible replies with their authoritative range.")
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapGet("/conversations/{id}/messages/{messageId}/reactions", GetReactionUsersAsync)
            .WithName("ChatGetReactionUsers")
            .WithSummary("M3: every user who reacted to a message with one emoji, paged.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.ReactionDetail))
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapGet("/conversations/{id}/audit", GetAuditDigestAsync)
            .WithName("ChatGetAuditDigest")
            .WithSummary("M3: the loss-audit digest of a seq range the caller can see.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.LossAudit))
            .Problems(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        // M4 (m4-contracts): the group rename on this group, and the file and update routes. Mapped from here because
        // Modules.cs is the lead's; the lead may move the two endpoint calls there.
        group.MapYankiChatM4();
        endpoints.MapYankiFiles();
        endpoints.MapYankiUpdates();

        // M5 (m5-contracts): the call, meeting, device and push routes and the media webhook, mapped from here for the same
        // reason; the lead may move the three calls to Modules.cs.
        endpoints.MapYankiCalls();
        endpoints.MapYankiPush();
        endpoints.MapYankiMediaWebhook();

        return group;
    }

    /// <summary>
    /// M3 (T1): a thread page. Query: <c>beforeSeq</c> or <c>afterSeq</c> (at most one) and <c>limit</c> (1–100, default
    /// 50). Order of answers: docs/protocol.md "Okuma: thread sayfası". m3-chat fills the body.
    /// </summary>
    internal static async Task<Results<Ok<ThreadPageResponse>, ProblemHttpResult>> GetThreadAsync(
        string id,
        string rootId,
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

        // P19 (c): the query's format and range → 400 (it looks at the request only, so it leaks nothing); no budget;
        // then one statement for membership, the root's visibility and the replies → 404 or 200. A malformed path id is
        // answered like an unknown one.
        if (!ChatHttp.TryParseHistoryQuery(beforeSeq, afterSeq, limit, ChatOptions.ThreadDefaultLimit, out HistoryQuery query))
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId) || !ChatHttp.TryParseId(rootId, out Guid root))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            ThreadPage? page = await services.Reader.ReadThreadAsync(conversationId, principal.UserId, root, query, cancellationToken);
            return page is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new ThreadPageResponse(
                    ChatHttp.ToDtos(page.Replies),
                    page.RangeFrom,
                    page.RangeTo,
                    page.HasMore,
                    page.MyReactions ?? ChatHttp.NoReactions,
                    page.Root is { } visibleRoot ? ChatHttp.ToDto(visibleRoot) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/conversations/{id}/threads/{rootId}", ex);
        }
    }

    /// <summary>
    /// M3 (T3): the reaction detail. Query: <c>emoji</c> (percent-encoded, required), <c>limit</c> (1–200, default 100),
    /// <c>cursor</c>. Order of answers: docs/protocol.md "Ayrıntı ucu". m3-chat fills the body.
    /// </summary>
    internal static async Task<Results<Ok<ReactionUsersResponse>, ProblemHttpResult>> GetReactionUsersAsync(
        string id,
        string messageId,
        string? emoji,
        string? limit,
        string? cursor,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        // P19 (c): emoji missing or outside the standard set, limit out of range, an invalid cursor → 400; the detail
        // budget → 429, spent by every request that got this far (a non-member's and a malformed path id's too, so their
        // answers stay the same); then one statement for membership, visibility and the page → 404 or 200.
        ReactionUsersCursor? after = null;
        if (emoji is null
            || !Yanki.Core.Text.EmojiSet.Contains(emoji)
            || !ChatHttp.TryParseLimit(limit, ChatOptions.ReactionDetailDefaultLimit, ChatOptions.ReactionDetailMaxLimit, out int pageSize)
            || (cursor is not null && !ReactionCursor.TryDecode(cursor, messageId, emoji, out after)))
        {
            return ChatProblems.BadRequest();
        }

        if (!services.Budgets.TryTakeReactionDetail(principal.UserId, out TimeSpan retryAfter))
        {
            return ChatProblems.RateLimited(context, retryAfter);
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId) || !ChatHttp.TryParseId(messageId, out Guid message))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            ReactionUsersPage? page = await services.Reader.ReadReactionUsersAsync(conversationId, principal.UserId, message, emoji, after, pageSize, cancellationToken);
            return page is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new ReactionUsersResponse(
                    emoji,
                    page.UserIds,
                    page.Next is { } next ? ReactionCursor.Encode(next, messageId, emoji) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/conversations/{id}/messages/{messageId}/reactions", ex);
        }
    }

    /// <summary>
    /// M3 (T12): the loss-audit digest. Query: <c>fromSeq</c>, <c>toSeq</c> (<c>1 ≤ fromSeq ≤ toSeq</c>, at most 1,000
    /// seqs). Order of answers: docs/protocol.md "Kayıp denetimi özeti". The digest comes from
    /// <c>Yanki.Core.Operations.LossAuditDigest</c>; a 200 is reported to <c>ILossAuditRecorder.DigestRequested</c>
    /// when the loss audit is on. m3-chat fills the body.
    /// </summary>
    internal static async Task<Results<Ok<AuditDigestResponse>, ProblemHttpResult>> GetAuditDigestAsync(
        string id,
        string? fromSeq,
        string? toSeq,
        HttpContext context,
        [FromServices] ChatEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        // P19 (c): format and range → 400; the per-node daily budget → 429 (P19 d; spent like the reaction detail's);
        // then one statement for membership, visibility, lastSeq, lastRev and the rows → 404 or 200. The recorder is
        // called only while the loss audit is on.
        if (!ChatHttp.TryParseCursor(fromSeq, out long from)
            || !ChatHttp.TryParseCursor(toSeq, out long to)
            || from < 1
            || from > to
            || to - from + 1 > ChatOptions.MaxAuditRange)
        {
            return ChatProblems.BadRequest();
        }

        if (!services.Budgets.TryTakeLossAudit(principal.UserId, out TimeSpan retryAfter))
        {
            return ChatProblems.RateLimited(context, retryAfter);
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            AuditRange? range = await services.Reader.ReadAuditRangeAsync(conversationId, principal.UserId, from, to, cancellationToken);
            if (range is null)
            {
                return ChatProblems.NotFound();
            }

            if (services.LossAudit.Enabled)
            {
                services.LossAudit.DigestRequested(new LossAuditSighting(principal.SessionId, principal.UserId, services.Time.GetUtcNow().UtcDateTime));
            }

            return TypedResults.Ok(new AuditDigestResponse(range.FromSeq, range.ToSeq, range.LastRev, range.Rows.Count, LossAuditDigest.Compute(range.Rows)));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/conversations/{id}/audit", ex);
        }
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
            // Before the rows: a value from before a restore with rows from after it is corrected by the next /sync;
            // the other way round the client would keep rows of the old line under the new value. Before the admission
            // too: until the node's first read of it ends this waits, and an aborted wait must hold no slot.
            string? lineage = services.Lineage is { } held ? await held.GetAsync(cancellationToken) : null;

            // M3 (m3-wave): the catch-up admission; its slot covers the SQL read only, not the JSON of the answer.
            (ProblemHttpResult? refused, IDisposable? slot) = await services.AdmitCatchUpAsync(context, CatchUpKind.Sync, principal.UserId, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            IReadOnlyList<SyncConversationRecord> rows;
            using (slot)
            {
                rows = await services.Reader.ReadSyncAsync(principal.UserId, cancellationToken);
            }

            var conversations = new List<SyncConversationDto>(rows.Count);
            foreach (SyncConversationRecord row in rows)
            {
                conversations.Add(ChatHttp.ToDto(row));
            }

            DateTimeOffset now = services.Time.GetUtcNow();

            // M3 (P17 c): the loss audit's coverage row, after the answer was sent and never on its path; while the
            // feature is off (the default) nothing is registered.
            if (services.LossAudit.Enabled)
            {
                ChatEndpointServices.RecordSyncAfterResponse(context, services.LossAudit, new LossAuditSighting(principal.SessionId, principal.UserId, now.UtcDateTime));
            }

            return TypedResults.Ok(new SyncResponse(conversations, now, lineage));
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
        if (!ChatHttp.TryParseHistoryQuery(beforeSeq, afterSeq, limit, services.Options.HistoryDefaultLimit, out HistoryQuery query))
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            HistoryPage? page = await services.Reader.ReadHistoryAsync(conversationId, principal.UserId, query, cancellationToken);
            return page is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new MessagePageResponse(ChatHttp.ToDtos(page.Messages), page.RangeFrom, page.RangeTo, page.HasMore, page.MyReactions));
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
            // M3 (m3-wave): after the answers that read nothing (400, a malformed id's 404), the catch-up admission.
            (ProblemHttpResult? refused, IDisposable? slot) = await services.AdmitCatchUpAsync(context, CatchUpKind.Changes, principal.UserId, cancellationToken);
            if (refused is not null)
            {
                return refused;
            }

            ChangesPage? page;
            using (slot)
            {
                page = await services.Reader.ReadChangesAsync(conversationId, principal.UserId, since, pageSize, cancellationToken);
            }

            return page is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new ChangesPageResponse(ChatHttp.ToDtos(page.Changes), page.RangeFromRev, page.RangeToRev, page.HasMore, page.MyReactions));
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
