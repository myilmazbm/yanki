using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Yanki.Core.Chat;
using Yanki.Core.Data;
using Yanki.Identity;

namespace Yanki.Server.Endpoints.Chat;

/// <summary>M4 (T16): body of <c>PATCH /api/v1/conversations/{id}</c>, a group's rename.</summary>
/// <param name="Title">The new title: a string, not empty, at most <c>Yanki:Chat:MaxGroupTitleLength</c> code points.</param>
public sealed record RenameGroupRequest(string Title)
{
    /// <summary>Never the title.</summary>
    public override string ToString() => "RenameGroupRequest";
}

/// <summary>
/// M4's chat route (docs/protocol.md "Grup adı (T16)"): a group's rename. Mapped on the chat group by
/// <see cref="ChatEndpoints.MapYankiChat"/>. Ownership: the route, signature and metadata frozen by m4-contracts with the
/// OpenAPI document; the body is m4-contract-list's.
/// </summary>
public static class ChatM4Endpoints
{
    /// <summary>Maps the M4 chat routes on the chat group (session required by the group).</summary>
    internal static RouteGroupBuilder MapYankiChatM4(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapPatch("/conversations/{id}", RenameGroupAsync)
            .WithName("ChatRenameGroup")
            .WithSummary("M4: renames a group (any member); a change notifies every member with ConversationUpdated.")
            .Accepts<RenameGroupRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.Management))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        return group;
    }

    /// <summary>Renames a group.</summary>
    // M4 (T16): 200 with the caller's sync row; the body is m4-contract-list's.
    internal static async Task<Results<Ok<ConversationResponse>, ProblemHttpResult>> RenameGroupAsync(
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

        // A malformed or oversized body is answered only after membership and type (docs/protocol.md "Grup adı (T16)"),
        // so it is passed on as "no title" / "too large" rather than refused here.
        string? title = null;
        ChatHttp.RequestBody request = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (JsonDocument? body = request.Document)
        {
            if (body is not null
                && body.RootElement.TryGetProperty("title", out JsonElement value)
                && value.ValueKind == JsonValueKind.String)
            {
                title = value.GetString();
            }
        }

        try
        {
            GroupRenameOutcome outcome = await services.Commands.RenameGroupAsync(conversationId, principal.UserId, title, request.TooLarge, cancellationToken);
            return outcome.Status switch
            {
                ConversationOutcomeStatus.Ok => TypedResults.Ok(new ConversationResponse(ChatHttp.ToDto(outcome.Conversation!))),
                ConversationOutcomeStatus.BadRequest => ChatProblems.BadRequest(),
                ConversationOutcomeStatus.NotFound => ChatProblems.NotFound(),
                ConversationOutcomeStatus.LimitExceeded => ChatProblems.LimitExceeded(),
                ConversationOutcomeStatus.RateLimited => ChatProblems.RateLimited(context, outcome.RetryAfter),
                ConversationOutcomeStatus.BodyTooLarge => ChatProblems.BodyTooLarge(),
                _ => throw new InvalidOperationException($"No answer for a group rename that ended {outcome.Status}."),
            };
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PATCH /api/v1/conversations/{id}", ex);
        }
    }
}
