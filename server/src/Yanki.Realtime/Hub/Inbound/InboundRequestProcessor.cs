using Microsoft.Extensions.Logging;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Identity;
using Yanki.Core.Text;
using Yanki.Protocol.V1;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Diagnostics;
using Yanki.Realtime.Protocol;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The worker side of the request queue: one request at a time per connection, in arrival order, so replies
/// keep the order of the requests (docs/protocol.md "İstek/yanıt korelasyonu"). Each request runs the
/// protocol's evaluation order up to the use case: frame (<c>INVALID_FRAME</c>), size
/// (<c>LIMIT_EXCEEDED</c>), per-user budget (<c>RATE_LIMITED</c>), then the command, whose outcome maps one
/// to one onto the reply.
/// </summary>
/// <remarks>
/// M3 (docs/protocol.md "Gönderim (M3)", "Düzenleme", "Reaksiyon"): the same three steps for <c>EditMessage</c>
/// (the send budget), <c>AddReaction</c> and <c>RemoveReaction</c> (their own reaction budget), and the M3 fields of
/// <c>SendMessage</c>; every later step is the use case's (<see cref="IChatCommands"/>). The ack of an edit or a
/// reaction is <c>Ack{rid, id, rev}</c> with the rev the use case returns (the new one, or the current one for a
/// repeat that changed nothing); it is not a source of the rev rule. Nothing here depends on the announced feature
/// level (P19 b).
/// </remarks>
internal sealed class InboundRequestProcessor(
    RealtimeOptions options,
    ChatOptions chat,
    InboundServices services,
    TimeProvider time,
    InboundMetrics metrics,
    RealtimeMetrics realtimeMetrics,
    ILogger logger)
{
    /// <summary>The one <c>NOT_FOUND</c> text: the same for a missing conversation and for a non-member (T4).</summary>
    internal const string NotFoundMessage = "Not found.";

    internal const string DeletionDisabledMessage = "Deleting messages is not enabled.";

    internal const string ArchivedMessage = "The conversation is archived.";

    internal const string EditWindowPassedMessage = "The edit window has passed.";

    internal const string EveryoneNotAllowedMessage = "Mentioning everyone is not allowed here.";

    private const string MentionsInvalidMessage = "mentions.userIds holds an invalid or repeated id.";

    private const string MentionsTooManyMessage = "mentions.userIds is longer than maxMentionsPerMessage.";

    private const string AttachmentIdsInvalidMessage = "attachmentIds holds an invalid or repeated id, or more than 10.";

    /// <summary>M4: the one text of <c>ATTACHMENT_REJECTED</c>: the reason is the uploader's to read (GET /api/v1/uploads/{id}).</summary>
    internal const string AttachmentRejectedMessage = "An attachment cannot be sent with this message.";

    // One line per second for every UNAVAILABLE answer of this node's requests (the reason, docs/realtime.md).
    private readonly LogRateGate _unavailableLog = new(DataFailureLog.Interval, time);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The worker outlives any one request; an unexpected failure is answered INTERNAL and logged, the connection stays up.")]
    public async Task RunAsync(InboundConnection state)
    {
        CancellationToken closed = state.Closed;
        try
        {
            while (await state.Requests.Reader.WaitToReadAsync(closed))
            {
                while (state.Requests.Reader.TryRead(out InboundRequest request))
                {
                    await ProcessAsync(state, request, closed);
                }
            }
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
            // The connection closed; requests still queued get no reply.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "See RunAsync: one failing request must not end the worker.")]
    private async ValueTask ProcessAsync(InboundConnection state, InboundRequest request, CancellationToken cancellationToken)
    {
        ClientFrame frame = request.Frame;
        string type = ServerFrames.TypeTag(frame);
        ErrorCode? code;
        try
        {
            code = frame.BodyCase switch
            {
                ClientFrame.BodyOneofCase.SendMessage => await SendAsync(state, frame.Rid, frame.SendMessage, cancellationToken),
                ClientFrame.BodyOneofCase.DeleteMessage => await DeleteAsync(state, frame.Rid, frame.DeleteMessage, cancellationToken),
                ClientFrame.BodyOneofCase.MarkRead => await MarkReadAsync(state, frame.Rid, frame.MarkRead, cancellationToken),
                ClientFrame.BodyOneofCase.Focus => await FocusAsync(state, frame.Rid, frame.Focus, cancellationToken),
                ClientFrame.BodyOneofCase.PresenceSubscribe => PresenceSubscribe(state, frame.Rid, frame.PresenceSubscribe),
                ClientFrame.BodyOneofCase.EditMessage => await EditAsync(state, frame.Rid, frame.EditMessage, cancellationToken),
                ClientFrame.BodyOneofCase.AddReaction => await ReactAsync(state, frame.Rid, frame.AddReaction.ConversationId,
                    frame.AddReaction.MessageId, frame.AddReaction.Emoji, add: true, cancellationToken),
                ClientFrame.BodyOneofCase.RemoveReaction => await ReactAsync(state, frame.Rid, frame.RemoveReaction.ConversationId,
                    frame.RemoveReaction.MessageId, frame.RemoveReaction.Emoji, add: false, cancellationToken),
                _ => Error(state, frame.Rid, ErrorCode.InvalidFrame, FrameCodec.UnknownBodyMessage),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DataUnavailableException ex)
        {
            DataFailureLog.Unavailable(logger, _unavailableLog, "ws " + type, ex, "answered UNAVAILABLE");
            code = Error(state, frame.Rid, ErrorCode.Unavailable, "The service is temporarily unavailable.");
        }
        catch (Exception ex)
        {
            InboundLog.RequestFailed(logger, state.Connection.ConnectionId, type, ex);
            code = Error(state, frame.Rid, ErrorCode.Internal, "The request failed.");
        }

        metrics.RequestAnswered(type, code, request.ReceivedTimestamp);
    }

    private async ValueTask<ErrorCode?> SendAsync(InboundConnection state, string rid, SendMessage message, CancellationToken cancellationToken)
    {
        // 1. Frame (M2, then the M3 fields).
        if (!RequestRules.TryParseId(message.ConversationId, out Guid conversationId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "conversationId is not a valid id.");
        }

        if (!RequestRules.TryParseId(message.ClientMsgId, out Guid clientMsgId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "clientMsgId is not a valid id.");
        }

        // M4 ("Gönderim (M4)" step 1): the ids, then the body, which may be empty only with attachments.
        if (!RequestRules.TryParseAttachmentIds(message.AttachmentIds, out IReadOnlyList<Guid>? attachments))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, AttachmentIdsInvalidMessage);
        }

        if (message.Body.Length == 0 && attachments is null)
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "body is empty.");
        }

        if (!RequestRules.IsMetadataWellFormed(message.Metadata))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "metadata is not a JSON object.");
        }

        Guid? parentId = null;
        if (message.ParentId.Length > 0)
        {
            if (!RequestRules.TryParseId(message.ParentId, out Guid parent))
            {
                return Error(state, rid, ErrorCode.InvalidFrame, "parentId is not a valid id.");
            }

            parentId = parent;
        }

        if (!RequestRules.TryParseMentions(message.Mentions, out MessageMentions? mentions))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, MentionsInvalidMessage);
        }

        // 2. Size.
        if (message.Body.Length > chat.MaxBodyLength)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, "body is longer than maxBodyLength.");
        }

        if (RequestRules.MetadataBytes(message.Metadata) > chat.MaxMetadataBytes)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, "metadata is larger than maxMetadataBytes.");
        }

        int mentionCount = mentions?.UserIds.Count ?? 0;
        if (mentionCount > chat.MaxMentionsPerMessage)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, MentionsTooManyMessage);
        }

        if (!RequestRules.FitsInOneFrame(
                message.Body, message.Metadata, mentionCount, mentions?.Everyone == true, parentId is not null, options.MaxFrameBytes, attachments?.Count ?? 0))
        {
            return Error(state, rid, ErrorCode.LimitExceeded, "The message does not fit in one frame.");
        }

        // 3. Per-user budget and the queue (the queue was checked on the read loop).
        if (!state.Budgets.TryTake(UserBudget.Send, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "user_send");
        }

        // 4 to 9 are the use case's.
        SendOutcome outcome = await services.Commands.SendAsync(
            new SendCommand(
                state.UserId,
                conversationId,
                clientMsgId,
                message.Body,
                message.Metadata.Length == 0 ? null : message.Metadata,
                parentId,
                mentions,
                attachments),
            cancellationToken);

        if (outcome.Status == ChatCommandStatus.Ok)
        {
            state.Connection.Enqueue(ServerFrames.Ack(
                rid,
                outcome.MessageId.ToString("D"),
                outcome.Seq,
                createdAt: ChatFrames.ToTimestamp(outcome.CreatedAt)));
            return null;
        }

        return outcome.Status == ChatCommandStatus.Forbidden
            ? Forbidden(state, rid, outcome.Refusal, "The action is not allowed.")
            : Outcome(state, rid, outcome.Status, outcome.RetryAfter);
    }

    /// <summary>
    /// M3 <c>EditMessage</c> (docs/protocol.md "Düzenleme"): frame, size, the per-user send budget; then steps 4 to 12
    /// are the use case's, which receives <c>MaxFrameBytes</c> for the fit check of step 11.
    /// </summary>
    private async ValueTask<ErrorCode?> EditAsync(InboundConnection state, string rid, EditMessage message, CancellationToken cancellationToken)
    {
        if (!RequestRules.TryParseId(message.ConversationId, out Guid conversationId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "conversationId is not a valid id.");
        }

        if (!RequestRules.TryParseId(message.MessageId, out Guid messageId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "messageId is not a valid id.");
        }

        // M4 ("Düzenleme (M4)"): on a node announcing level 4 an empty body passes step 1 (a file message's caption may be
        // emptied); the batch refuses it for any other message at step 5b. A level-3 node refuses it here, as in M3.
        if (message.Body.Length == 0 && !services.FeatureLevel.AnnouncesM4)
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "body is empty.");
        }

        if (!RequestRules.TryParseMentions(message.Mentions, out MessageMentions? mentions))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, MentionsInvalidMessage);
        }

        if (message.Body.Length > chat.MaxBodyLength)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, "body is longer than maxBodyLength.");
        }

        if ((mentions?.UserIds.Count ?? 0) > chat.MaxMentionsPerMessage)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, MentionsTooManyMessage);
        }

        if (!state.Budgets.TryTake(UserBudget.Send, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "user_send");
        }

        EditOutcome outcome = await services.Commands.EditAsync(
            new EditCommand(state.UserId, conversationId, messageId, message.Body, mentions, options.MaxFrameBytes),
            cancellationToken);
        switch (outcome.Status)
        {
            case ChatCommandStatus.Ok:
                state.Connection.Enqueue(ServerFrames.Ack(rid, messageId.ToString("D"), rev: outcome.Rev));
                return null;
            case ChatCommandStatus.Forbidden:
                return Forbidden(state, rid, outcome.Refusal, "Only the sender may edit a message.");
            case ChatCommandStatus.LimitExceeded:
                return Error(state, rid, ErrorCode.LimitExceeded, "The edited message does not fit in one frame.");
            case ChatCommandStatus.InvalidFrame:
                return Error(state, rid, ErrorCode.InvalidFrame, "body is empty.");
            default:
                return Outcome(state, rid, outcome.Status, outcome.RetryAfter);
        }
    }

    /// <summary>
    /// M3 <c>AddReaction</c> / <c>RemoveReaction</c> (docs/protocol.md "Reaksiyon"): frame (the emoji is one member of
    /// the standard set, compared ordinally), the per-user reaction budget (not the send budget); then steps 3 to 9 are
    /// the use case's.
    /// </summary>
    private async ValueTask<ErrorCode?> ReactAsync(
        InboundConnection state,
        string rid,
        string conversation,
        string messageText,
        string emoji,
        bool add,
        CancellationToken cancellationToken)
    {
        if (!RequestRules.TryParseId(conversation, out Guid conversationId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "conversationId is not a valid id.");
        }

        if (!RequestRules.TryParseId(messageText, out Guid messageId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "messageId is not a valid id.");
        }

        if (!EmojiSet.Contains(emoji))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "emoji is not a standard emoji.");
        }

        if (!state.Budgets.TryTake(UserBudget.Reaction, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "user_reaction");
        }

        ReactionOutcome outcome = await services.Commands.ReactAsync(
            new ReactionCommand(state.UserId, conversationId, messageId, emoji, add, options.MaxFrameBytes),
            cancellationToken);
        switch (outcome.Status)
        {
            case ChatCommandStatus.Ok:
                state.Connection.Enqueue(ServerFrames.Ack(rid, messageId.ToString("D"), rev: outcome.Rev));
                return null;
            case ChatCommandStatus.Forbidden:
                return Forbidden(state, rid, outcome.Refusal, "The action is not allowed.");
            case ChatCommandStatus.LimitExceeded:
                return Error(state, rid, ErrorCode.LimitExceeded, "The reaction exceeds a limit of the message.");
            default:
                return Outcome(state, rid, outcome.Status, outcome.RetryAfter);
        }
    }

    private async ValueTask<ErrorCode?> DeleteAsync(InboundConnection state, string rid, DeleteMessage message, CancellationToken cancellationToken)
    {
        if (!RequestRules.TryParseId(message.ConversationId, out Guid conversationId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "conversationId is not a valid id.");
        }

        if (!RequestRules.TryParseId(message.MessageId, out Guid messageId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "messageId is not a valid id.");
        }

        if (!state.Budgets.TryTake(UserBudget.Send, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "user_send");
        }

        DeleteOutcome outcome = await services.Commands.DeleteAsync(new DeleteCommand(state.UserId, conversationId, messageId, state.Connection.RemoteAddress), cancellationToken);
        switch (outcome.Status)
        {
            case ChatCommandStatus.Ok:
                state.Connection.Enqueue(ServerFrames.Ack(rid, outcome.MessageId.ToString("D"), rev: outcome.Rev));
                return null;
            case ChatCommandStatus.Forbidden:
                return Forbidden(
                    state,
                    rid,
                    outcome.DeletionDisabled ? ChatRefusal.DeletionDisabled : outcome.Refusal,
                    "Only the sender may delete a message.");
            default:
                return Outcome(state, rid, outcome.Status, outcome.RetryAfter);
        }
    }

    private async ValueTask<ErrorCode?> MarkReadAsync(InboundConnection state, string rid, MarkRead message, CancellationToken cancellationToken)
    {
        if (!RequestRules.TryParseId(message.ConversationId, out Guid conversationId))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "conversationId is not a valid id.");
        }

        if (message.Seq < 0)
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "seq is negative.");
        }

        if (!state.Budgets.TryTake(UserBudget.MarkRead, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "mark_read");
        }

        MarkReadOutcome outcome = await services.Commands.MarkReadAsync(new MarkReadCommand(state.UserId, conversationId, message.Seq), cancellationToken);
        if (outcome.Status == ChatCommandStatus.Ok)
        {
            state.Connection.Enqueue(ServerFrames.Ack(rid));
            return null;
        }

        return Outcome(state, rid, outcome.Status, TimeSpan.Zero);
    }

    private async ValueTask<ErrorCode?> FocusAsync(InboundConnection state, string rid, Focus message, CancellationToken cancellationToken)
    {
        if (!RequestRules.TryParseIds(message.ConversationIds, out List<Guid> conversations))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "conversationIds holds an invalid id.");
        }

        if (conversations.Count > options.MaxFocus)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, "conversationIds is longer than maxFocus.");
        }

        if (!state.Budgets.TryTake(UserBudget.Focus, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "focus");
        }

        IHubDelivery delivery = services.Delivery
            ?? throw new DataUnavailableException("Live delivery is not available on this node.");
        IAuthz authz = services.Authz;
        foreach (Guid conversationId in conversations)
        {
            if (!await authz.IsAllowedAsync(state.Principal, ConversationAction.Read, conversationId, cancellationToken))
            {
                return Error(state, rid, ErrorCode.NotFound, NotFoundMessage);
            }
        }

        delivery.SetFocus(state.Connection, conversations);
        state.Connection.Enqueue(ServerFrames.Ack(rid));
        return null;
    }

    private ErrorCode? PresenceSubscribe(InboundConnection state, string rid, PresenceSubscribe message)
    {
        if (!RequestRules.TryParseIds(message.UserIds, out List<Guid> users))
        {
            return Error(state, rid, ErrorCode.InvalidFrame, "userIds holds an invalid id.");
        }

        if (users.Count > options.MaxPresenceSubscriptions)
        {
            return Error(state, rid, ErrorCode.LimitExceeded, "userIds is longer than maxPresenceSubscriptions.");
        }

        if (!state.Budgets.TryTake(UserBudget.Presence, time, out TimeSpan retryAfter))
        {
            return RateLimited(state, rid, retryAfter, "presence");
        }

        IRealtimeConnection connection = state.Connection;
        PresenceSubscribeResult result = services.Presence.ReplaceSubscriptions(connection, users, entries =>
        {
            connection.Enqueue(ServerFrames.Ack(rid));
            connection.Enqueue(ServerFrames.PresenceUpdate(entries));
        });

        return result == PresenceSubscribeResult.Accepted
            ? null
            : Error(state, rid, ErrorCode.LimitExceeded, "Too many presence subscriptions on this node.");
    }

    /// <summary>
    /// <c>FORBIDDEN</c> with the fixed text the protocol gives the refusal (docs/protocol.md "Gönderim (M3)",
    /// "Düzenleme", "Silme", "Mention ve sayaçlar"), or <paramref name="plain"/> when it gives none.
    /// </summary>
    private ErrorCode Forbidden(InboundConnection state, string rid, ChatRefusal refusal, string plain) =>
        Error(state, rid, ErrorCode.Forbidden, refusal switch
        {
            ChatRefusal.DeletionDisabled => DeletionDisabledMessage,
            ChatRefusal.Archived => ArchivedMessage,
            ChatRefusal.EditWindowPassed => EditWindowPassedMessage,
            ChatRefusal.EveryoneNotAllowed => EveryoneNotAllowedMessage,
            _ => plain,
        });

    private ErrorCode? Outcome(InboundConnection state, string rid, ChatCommandStatus status, TimeSpan retryAfter) => status switch
    {
        ChatCommandStatus.NotFound => Error(state, rid, ErrorCode.NotFound, NotFoundMessage),
        ChatCommandStatus.Conflict => Error(state, rid, ErrorCode.Conflict, "clientMsgId was used in another conversation."),
        ChatCommandStatus.Forbidden => Error(state, rid, ErrorCode.Forbidden, "The action is not allowed."),
        ChatCommandStatus.RateLimited => RateLimited(state, rid, retryAfter, "conversation_send"),
        ChatCommandStatus.LimitExceeded => Error(state, rid, ErrorCode.LimitExceeded, "A limit of the message was exceeded."),
        ChatCommandStatus.AttachmentRejected => Error(state, rid, ErrorCode.AttachmentRejected, AttachmentRejectedMessage),
        _ => Error(state, rid, ErrorCode.Internal, "The request failed."),
    };

    private ErrorCode RateLimited(InboundConnection state, string rid, TimeSpan retryAfter, string budget)
    {
        metrics.RateLimited(budget);
        return Error(state, rid, ErrorCode.RateLimited, "Rate limit exceeded; retry later.", RequestRules.RetryAfterMs(retryAfter));
    }

    private ErrorCode Error(InboundConnection state, string rid, ErrorCode code, string message, uint retryAfterMs = 0)
    {
        realtimeMetrics.ErrorRaised(code);
        state.Connection.Enqueue(ServerFrames.Error(code, message, rid, retryAfterMs));
        return code;
    }
}
