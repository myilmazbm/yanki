using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Files;
using Yanki.Core.Identity;

namespace Yanki.Core.Chat;

/// <summary>
/// The WebSocket use cases (docs/protocol.md "Gönderim" steps 4–6, "Silme", "Okundu"; M3: "Gönderim (M3)", "Düzenleme",
/// "Reaksiyon", "Silme (M3)"). The caller (the inbound pipeline) has done the frame, size and per-user budget checks;
/// see <see cref="IChatCommands"/>.
/// </summary>
/// <remarks>
/// <para>The per-conversation budget follows the rule of <see cref="IChatMessageWriter"/>: a token is taken
/// before the write and given back when the write shows the request did not pass membership; without a
/// token nothing is written and the request is classified instead, so a non-member never sees
/// <c>RATE_LIMITED</c> and never spends a seq or a rev. The member count comes from the node's member cache without
/// loading it (<see cref="IConversationMembership.TryGetCached"/>): with no live entry the budget is skipped for
/// that request, and nothing goes to SQL for the member list before the write. The membership decision itself
/// is always the write batch's. Every check after membership (M3: root, mention of everyone, archive, message, sender,
/// no change, edit window, limit, fit) keeps the token: the protocol spends the budget at the membership step and gives
/// nothing back after it ("Gönderim (M3)" step 8).</para>
/// <para>The rules the batches apply come in as parameters (T5): the moderator and everyone entries of
/// <see cref="IAuthz.RequiredRoles"/>, read once at construction (the table is static), and the limits of
/// <see cref="ChatOptions"/>. No SQL and no lock assumption lives here.</para>
/// <para>Events are published after the write returned (the transaction committed) with
/// <see cref="CancellationToken.None"/>: a request cancelled after its commit still announces what it
/// wrote.</para>
/// <para>A send with neither a parent nor a mention builds the M2 request and runs no M3 branch beyond two null checks
/// (docs/protocol.md "Gönderim (M3)", last sentence; plan §8 item 2).</para>
/// </remarks>
internal sealed class ChatCommands(
    IChatMessageWriter writer,
    IReadCursorWriter cursors,
    IConversationReader reader,
    IConversationMembership memberships,
    IChatEventSink events,
    ChatBudgets budgets,
    IAuthz authz,
    TimeProvider time,
    IOptions<ChatOptions> options) : IChatCommands
{
    private readonly ChatOptions _options = options.Value;

    // T5: the entries of the one rule table, as the batches take them. Pure and static, so read once.
    private readonly ConversationRoleRequirement _moderator = authz.RequiredRoles(ConversationAction.DeleteOthersMessage);
    private readonly EveryoneMentionRule _everyone = new(
        options.Value.EveryoneMaxMembers,
        authz.RequiredRoles(ConversationAction.MentionEveryone));

    public async ValueTask<SendOutcome> SendAsync(SendCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // M3 fields only when present: an empty list is no list (an M2 send), a parent or a list makes it an M3 send.
        MessageMentions? mentions = command.Mentions is { IsEmpty: false } listed ? Checked(listed) : null;

        // M4 (T10): attachments only when present; an empty list is none.
        IReadOnlyList<Guid>? attachments = command.AttachmentIds is { Count: > 0 } ids ? CheckedAttachments(ids) : null;

        ChatAppendRequest request = command.ParentId is null && mentions is null && attachments is null
            ? new ChatAppendRequest(command.ConversationId, command.SenderId, command.ClientMsgId, command.Body, command.Metadata)
            : new ChatAppendRequest(
                command.ConversationId,
                command.SenderId,
                command.ClientMsgId,
                command.Body,
                command.Metadata,
                command.ParentId,
                mentions,
                mentions is { Everyone: true } ? _everyone : null,
                attachments);

        int budgetMembers = BudgetMemberCount(command.ConversationId);
        AppendResult result;
        if (budgetMembers > 0)
        {
            if (!budgets.TryTakeConversation(command.ConversationId, budgetMembers, out TimeSpan retryAfter))
            {
                return await ClassifyWithoutBudgetAsync(request, retryAfter, cancellationToken);
            }

            result = await writer.AppendAsync(request, cancellationToken);
            if (!SpendsBudget(result))
            {
                budgets.RefundConversation(command.ConversationId, budgetMembers);
            }
        }
        else
        {
            result = await writer.AppendAsync(request, cancellationToken);
        }

        switch (result.Status)
        {
            case AppendStatus.Appended:
                ChatMessageRecord appended = Required(result.Message);
                await events.PublishAsync(new MessageAppendedEvent(appended, result.MembersRev, ChatEventOrigin.Live), CancellationToken.None);
                return Ack(appended, duplicate: false);

            case AppendStatus.Duplicate:
                ChatMessageRecord stored = Required(result.Message);
                if (result.SenderIsMember)
                {
                    // T3 (ii): a retry re-broadcasts the stored message in its current state.
                    await events.PublishAsync(new MessageAppendedEvent(stored, result.MembersRev, ChatEventOrigin.Rebroadcast), CancellationToken.None);
                }

                return Ack(stored, duplicate: true);

            case AppendStatus.Conflict:
                return new SendOutcome(ChatCommandStatus.Conflict);

            case AppendStatus.NotMember:
            case AppendStatus.RootNotFound:
                return new SendOutcome(ChatCommandStatus.NotFound);

            case AppendStatus.EveryoneNotAllowed:
                return new SendOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.EveryoneNotAllowed);

            case AppendStatus.Archived:
                return new SendOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.Archived);

            case AppendStatus.AttachmentRejected:
                return new SendOutcome(ChatCommandStatus.AttachmentRejected);

            default:
                throw new InvalidOperationException($"The message writer answered an append with {result.Status}.");
        }
    }

    public async ValueTask<DeleteOutcome> DeleteAsync(DeleteCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // "Silme (M3)": membership → per-conversation budget → message → sender or moderator (the K5 option applies to
        // non-moderators only, so it is the batch's check now, after the message) → already deleted → archive → delete.
        int budgetMembers = BudgetMemberCount(command.ConversationId);
        if (budgetMembers > 0 && !budgets.TryTakeConversation(command.ConversationId, budgetMembers, out TimeSpan retryAfter))
        {
            return await reader.IsMemberAsync(command.ConversationId, command.ActorId, cancellationToken)
                ? new DeleteOutcome(ChatCommandStatus.RateLimited, RetryAfter: retryAfter)
                : new DeleteOutcome(ChatCommandStatus.NotFound);
        }

        var request = new MessageDeleteRequest(
            command.ConversationId, command.MessageId, command.ActorId, _options.AllowDeleteOwnMessage, _moderator, ActorAddress: command.ActorAddress);
        DeleteResult result = await writer.DeleteAsync(request, cancellationToken);
        if (budgetMembers > 0 && result.Status == DeleteStatus.NotMember)
        {
            budgets.RefundConversation(command.ConversationId, budgetMembers);
        }

        return await DeleteOutcomeAsync(result, command.ActorId);
    }

    public async ValueTask<MarkReadOutcome> MarkReadAsync(MarkReadCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfNegative(command.Seq);

        MarkReadResult result = await cursors.MarkReadAsync(command.ConversationId, command.ReaderId, command.Seq, cancellationToken);
        switch (result.Status)
        {
            case MarkReadStatus.Advanced:
                await events.PublishAsync(new ReadAdvancedEvent(command.ConversationId, command.ReaderId, result.LastReadSeq), CancellationToken.None);
                return new MarkReadOutcome(ChatCommandStatus.Ok, result.LastReadSeq, Advanced: true);

            case MarkReadStatus.Unchanged:
                return new MarkReadOutcome(ChatCommandStatus.Ok, result.LastReadSeq, Advanced: false);

            case MarkReadStatus.NotMember:
                return new MarkReadOutcome(ChatCommandStatus.NotFound);

            default:
                throw new InvalidOperationException($"The read cursor writer answered {result.Status}.");
        }
    }

    public async ValueTask<EditOutcome> EditAsync(EditCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // M4: an empty body is a file message's emptied caption; the batch refuses it for any other message (step 5b).
        ArgumentNullException.ThrowIfNull(command.Body);

        // A caller that forgets MaxFrameBytes would otherwise get a fit bound of 0 and every edit would look like a
        // normal LIMIT_EXCEEDED; fail loudly instead.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.MaxFrameBytes);

        // Steps 4 to 12 of "Düzenleme": membership → per-conversation budget here; the rest in the batch, under the lock.
        int budgetMembers = BudgetMemberCount(command.ConversationId);
        if (budgetMembers > 0 && !budgets.TryTakeConversation(command.ConversationId, budgetMembers, out TimeSpan retryAfter))
        {
            return await reader.IsMemberAsync(command.ConversationId, command.EditorId, cancellationToken)
                ? new EditOutcome(ChatCommandStatus.RateLimited, RetryAfter: retryAfter)
                : new EditOutcome(ChatCommandStatus.NotFound);
        }

        var request = new MessageEditRequest(
            command.ConversationId,
            command.MessageId,
            command.EditorId,
            command.Body,
            command.Mentions is { IsEmpty: false } listed ? Checked(listed) : null,
            time.GetUtcNow().UtcDateTime,
            _options.EditWindowSeconds,
            _everyone,
            MaxTextUnits(command.MaxFrameBytes));
        MessageWriteResult result = await writer.EditAsync(request, cancellationToken);
        if (budgetMembers > 0 && result.Status == MessageWriteStatus.NotMember)
        {
            budgets.RefundConversation(command.ConversationId, budgetMembers);
        }

        switch (result.Status)
        {
            case MessageWriteStatus.Written:
                ChatMessageRecord edited = Required(result.Message);
                await events.PublishAsync(new MessageChangedEvent(edited, result.MembersRev), CancellationToken.None);
                return new EditOutcome(ChatCommandStatus.Ok, edited.Id, edited.Rev);

            case MessageWriteStatus.NoChange:
                ChatMessageRecord current = Required(result.Message);
                return new EditOutcome(ChatCommandStatus.Ok, current.Id, current.Rev);

            case MessageWriteStatus.NotMember:
            case MessageWriteStatus.MessageNotFound:
                return new EditOutcome(ChatCommandStatus.NotFound);

            case MessageWriteStatus.NotSender:
                return new EditOutcome(ChatCommandStatus.Forbidden);

            case MessageWriteStatus.Archived:
                return new EditOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.Archived);

            case MessageWriteStatus.EditWindowPassed:
                return new EditOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.EditWindowPassed);

            case MessageWriteStatus.EveryoneNotAllowed:
                return new EditOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.EveryoneNotAllowed);

            case MessageWriteStatus.TooLarge:
                return new EditOutcome(ChatCommandStatus.LimitExceeded);

            case MessageWriteStatus.BodyRequired:
                return new EditOutcome(ChatCommandStatus.InvalidFrame);

            default:
                throw new InvalidOperationException($"The message writer answered an edit with {result.Status}.");
        }
    }

    public async ValueTask<ReactionOutcome> ReactAsync(ReactionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(command.Emoji);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.MaxFrameBytes);

        // Steps 3 to 9 of "Reaksiyon": membership → per-conversation budget (shared with sends) here; the rest in the batch.
        int budgetMembers = BudgetMemberCount(command.ConversationId);
        if (budgetMembers > 0 && !budgets.TryTakeConversation(command.ConversationId, budgetMembers, out TimeSpan retryAfter))
        {
            return await reader.IsMemberAsync(command.ConversationId, command.UserId, cancellationToken)
                ? new ReactionOutcome(ChatCommandStatus.RateLimited, RetryAfter: retryAfter)
                : new ReactionOutcome(ChatCommandStatus.NotFound);
        }

        var request = new ReactionWriteRequest(
            command.ConversationId,
            command.MessageId,
            command.UserId,
            command.Emoji,
            command.Add,
            _options.MaxReactionsPerMessage,
            MaxTextUnits(command.MaxFrameBytes),
            time.GetUtcNow().UtcDateTime);
        MessageWriteResult result = await writer.ReactAsync(request, cancellationToken);
        if (budgetMembers > 0 && result.Status == MessageWriteStatus.NotMember)
        {
            budgets.RefundConversation(command.ConversationId, budgetMembers);
        }

        switch (result.Status)
        {
            case MessageWriteStatus.Written:
                ChatMessageRecord changed = Required(result.Message);
                IReadOnlyList<string> own = result.OwnEmojis
                    ?? throw new InvalidOperationException("The message writer reported a reaction write without the user's emojis.");
                await events.PublishAsync(new MessageChangedEvent(changed, result.MembersRev), CancellationToken.None);
                await events.PublishAsync(
                    new OwnReactionsUpdatedEvent(command.ConversationId, command.UserId, changed.Id, changed.Rev, own),
                    CancellationToken.None);
                return new ReactionOutcome(ChatCommandStatus.Ok, changed.Id, changed.Rev);

            case MessageWriteStatus.NoChange:
                // Step 5: the current rev, no rev, no event and no hint.
                ChatMessageRecord current = Required(result.Message);
                return new ReactionOutcome(ChatCommandStatus.Ok, current.Id, current.Rev);

            case MessageWriteStatus.NotMember:
            case MessageWriteStatus.MessageNotFound:
                return new ReactionOutcome(ChatCommandStatus.NotFound);

            case MessageWriteStatus.Archived:
                return new ReactionOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.Archived);

            case MessageWriteStatus.TooManyReactions:
            case MessageWriteStatus.TooLarge:
                return new ReactionOutcome(ChatCommandStatus.LimitExceeded);

            default:
                throw new InvalidOperationException($"The message writer answered a reaction with {result.Status}.");
        }
    }

    public async ValueTask<DeleteOutcome> RemoveAsOrgAdminAsync(ModerationActor admin, Guid conversationId, Guid messageId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admin);

        // K10: no budget (the admin API's own rules apply), no membership, and the archive does not stop it (P20 l); the
        // batch writes the audit row (message.moderator_delete, ids and the client address) in the delete's transaction.
        var request = new MessageDeleteRequest(
            conversationId, messageId, admin.UserId, _options.AllowDeleteOwnMessage, _moderator, ByOrgAdmin: true, ActorAddress: admin.IpAddress);
        DeleteResult result = await writer.DeleteAsync(request, cancellationToken);
        return await DeleteOutcomeAsync(result, admin.UserId);
    }

    /// <summary>The answer of a delete and its event (shared by the member's delete and the admin removal).</summary>
    private async ValueTask<DeleteOutcome> DeleteOutcomeAsync(DeleteResult result, Guid actorId)
    {
        switch (result.Status)
        {
            case DeleteStatus.Deleted:
                ChatMessageRecord deleted = Required(result.Message);
                await events.PublishAsync(new MessageChangedEvent(deleted, result.MembersRev), CancellationToken.None);
                return new DeleteOutcome(ChatCommandStatus.Ok, deleted.Id, deleted.Rev, DeletedByModerator: deleted.SenderId != actorId);

            case DeleteStatus.AlreadyDeleted:
                // The existing rev, no new rev and no event; whether the state carries deletedByModerator is the stored
                // state's (the ack-built state is a guess the real state overrides, "Silme (M3)").
                ChatMessageRecord existing = Required(result.Message);
                return new DeleteOutcome(ChatCommandStatus.Ok, existing.Id, existing.Rev, DeletedByModerator: existing.SenderId != actorId);

            case DeleteStatus.NotMember:
            case DeleteStatus.MessageNotFound:
                return new DeleteOutcome(ChatCommandStatus.NotFound);

            case DeleteStatus.NotSender:
                return new DeleteOutcome(ChatCommandStatus.Forbidden);

            case DeleteStatus.OwnDeletionDisabled:
                return new DeleteOutcome(ChatCommandStatus.Forbidden, DeletionDisabled: true, Refusal: ChatRefusal.DeletionDisabled);

            case DeleteStatus.Archived:
                return new DeleteOutcome(ChatCommandStatus.Forbidden, Refusal: ChatRefusal.Archived);

            default:
                throw new InvalidOperationException($"The message writer answered a delete with {result.Status}.");
        }
    }

    /// <summary>
    /// The member count the per-conversation budget divides by, or 0 when the request has no budget: too few
    /// members, or no live cache entry (decision S1: the budget is skipped for this request and the write
    /// decides membership anyway; delivery loads the entry for the fan-out of the first event).
    /// </summary>
    private int BudgetMemberCount(Guid conversationId)
    {
        ConversationMembership? membership = memberships.TryGetCached(conversationId);
        return membership is not null && budgets.HasConversationBudget(membership.Count) ? membership.Count : 0;
    }

    /// <summary>
    /// The budget is exhausted: answer as the protocol orders without writing (duplicate of a former member →
    /// Ack; conflict → CONFLICT; non-member → NOT_FOUND; anything else, a member's re-broadcast included,
    /// → RATE_LIMITED: the budget step comes before the M3 root, everyone and archive steps).
    /// </summary>
    private async ValueTask<SendOutcome> ClassifyWithoutBudgetAsync(ChatAppendRequest request, TimeSpan retryAfter, CancellationToken cancellationToken)
    {
        AppendResult result = await writer.ClassifyAppendAsync(request, cancellationToken);
        return result.Status switch
        {
            AppendStatus.Duplicate when !result.SenderIsMember => Ack(Required(result.Message), duplicate: true),
            AppendStatus.Duplicate or AppendStatus.WouldAppend => new SendOutcome(ChatCommandStatus.RateLimited, RetryAfter: retryAfter),
            AppendStatus.Conflict => new SendOutcome(ChatCommandStatus.Conflict),
            AppendStatus.NotMember => new SendOutcome(ChatCommandStatus.NotFound),
            _ => throw new InvalidOperationException($"The message writer classified an append as {result.Status}."),
        };
    }

    /// <summary>
    /// Whether an append outcome passed membership and so keeps its budget token: a write, a member's re-broadcast, and
    /// every M3 refusal after the membership step (root, mention of everyone, archive), M4's attachment refusal too.
    /// </summary>
    private static bool SpendsBudget(AppendResult result) => result.Status switch
    {
        AppendStatus.Appended or AppendStatus.RootNotFound or AppendStatus.EveryoneNotAllowed or AppendStatus.Archived
            or AppendStatus.AttachmentRejected => true,
        AppendStatus.Duplicate => result.SenderIsMember,
        _ => false,
    };

    /// <summary>The bound of the fit check (edit step 11, reaction step 8): Core's one formula.</summary>
    private int MaxTextUnits(int maxFrameBytes) =>
        MessageStateSize.MaxTextUnits(maxFrameBytes, _options.MaxMentionsPerMessage, _options.MaxReactionsPerMessage);

    /// <summary>
    /// The caller's frame and size checks hold for the list (distinct ids, within <c>MaxMentionsPerMessage</c>; steps 1
    /// and 2 answer <c>INVALID_FRAME</c> and <c>LIMIT_EXCEEDED</c> before the use case); a list that breaks them is a bug
    /// of the caller, never stored.
    /// </summary>
    private MessageMentions Checked(MessageMentions mentions)
    {
        IReadOnlyList<Guid> ids = mentions.UserIds;
        if (ids.Count > _options.MaxMentionsPerMessage)
        {
            throw new ArgumentException("The mention list is longer than MaxMentionsPerMessage; the caller checks it first.", nameof(mentions));
        }

        for (int i = 0; i < ids.Count; i++)
        {
            if (ids[i] == Guid.Empty)
            {
                throw new ArgumentException("The mention list holds an empty id; the caller checks it first.", nameof(mentions));
            }

            for (int j = 0; j < i; j++)
            {
                if (ids[i] == ids[j])
                {
                    throw new ArgumentException("The mention list holds a duplicate id; the caller checks it first.", nameof(mentions));
                }
            }
        }

        return mentions;
    }

    /// <summary>
    /// M4: the caller's frame check holds for the attachment ids (1 to <see cref="FileContract.MaxAttachmentsPerMessage"/>,
    /// distinct, non-zero; step 1 answers <c>INVALID_FRAME</c> before the use case); a list that breaks it is a caller's bug.
    /// </summary>
    private static IReadOnlyList<Guid> CheckedAttachments(IReadOnlyList<Guid> ids)
    {
        if (ids.Count > FileContract.MaxAttachmentsPerMessage)
        {
            throw new ArgumentException("The attachment list is longer than the contract allows; the caller checks it first.", nameof(ids));
        }

        for (int i = 0; i < ids.Count; i++)
        {
            if (ids[i] == Guid.Empty)
            {
                throw new ArgumentException("The attachment list holds an empty id; the caller checks it first.", nameof(ids));
            }

            for (int j = 0; j < i; j++)
            {
                if (ids[i] == ids[j])
                {
                    throw new ArgumentException("The attachment list holds a duplicate id; the caller checks it first.", nameof(ids));
                }
            }
        }

        return ids;
    }

    private static SendOutcome Ack(ChatMessageRecord message, bool duplicate) =>
        new(ChatCommandStatus.Ok, message.Id, message.Seq, message.CreatedAt, duplicate);

    private static ChatMessageRecord Required(ChatMessageRecord? message) =>
        message ?? throw new InvalidOperationException("The message writer reported a message outcome without the message.");
}
