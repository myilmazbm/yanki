using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;

namespace Yanki.Core.Chat;

/// <summary>
/// The WebSocket use cases (docs/protocol.md "Gönderim" steps 4–6, "Silme", "Okundu"). The caller (the
/// inbound pipeline) has done the frame, size and per-user budget checks; see <see cref="IChatCommands"/>.
/// </summary>
/// <remarks>
/// <para>The per-conversation budget follows the rule of <see cref="IChatMessageWriter"/>: a token is taken
/// before the write and given back when the write shows the request did not pass membership; without a
/// token nothing is written and the request is classified instead, so a non-member never sees
/// <c>RATE_LIMITED</c> and never spends a seq. The member count comes from the node's member cache without
/// loading it (<see cref="IConversationMembership.TryGetCached"/>): with no live entry the budget is skipped for
/// that request, and nothing goes to SQL for the member list before the write. The membership decision itself
/// is always the write batch's.</para>
/// <para>Events are published after the write returned (the transaction committed) with
/// <see cref="CancellationToken.None"/>: a request cancelled after its commit still announces what it
/// wrote.</para>
/// </remarks>
internal sealed class ChatCommands(
    IChatMessageWriter writer,
    IReadCursorWriter cursors,
    IConversationReader reader,
    IConversationMembership memberships,
    IChatEventSink events,
    ChatBudgets budgets,
    IOptions<ChatOptions> options) : IChatCommands
{
    private readonly bool _deleteAllowed = options.Value.AllowDeleteOwnMessage;

    public async ValueTask<SendOutcome> SendAsync(SendCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var request = new ChatAppendRequest(command.ConversationId, command.SenderId, command.ClientMsgId, command.Body, command.Metadata);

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
                return new SendOutcome(ChatCommandStatus.NotFound);

            default:
                throw new InvalidOperationException($"The message writer answered an append with {result.Status}.");
        }
    }

    public async ValueTask<DeleteOutcome> DeleteAsync(DeleteCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!_deleteAllowed)
        {
            return new DeleteOutcome(ChatCommandStatus.Forbidden, DeletionDisabled: true);
        }

        int budgetMembers = BudgetMemberCount(command.ConversationId);
        if (budgetMembers > 0 && !budgets.TryTakeConversation(command.ConversationId, budgetMembers, out TimeSpan retryAfter))
        {
            // Membership comes before the budget: a non-member learns nothing and spends nothing.
            return await reader.IsMemberAsync(command.ConversationId, command.ActorId, cancellationToken)
                ? new DeleteOutcome(ChatCommandStatus.RateLimited, RetryAfter: retryAfter)
                : new DeleteOutcome(ChatCommandStatus.NotFound);
        }

        DeleteResult result = await writer.DeleteAsync(command.ConversationId, command.MessageId, command.ActorId, cancellationToken);
        if (budgetMembers > 0 && result.Status == DeleteStatus.NotMember)
        {
            budgets.RefundConversation(command.ConversationId, budgetMembers);
        }

        switch (result.Status)
        {
            case DeleteStatus.Deleted:
                ChatMessageRecord deleted = Required(result.Message);
                await events.PublishAsync(new MessageChangedEvent(deleted, result.MembersRev), CancellationToken.None);
                return new DeleteOutcome(ChatCommandStatus.Ok, deleted.Id, deleted.Rev);

            case DeleteStatus.AlreadyDeleted:
                ChatMessageRecord existing = Required(result.Message);
                return new DeleteOutcome(ChatCommandStatus.Ok, existing.Id, existing.Rev);

            case DeleteStatus.NotMember:
            case DeleteStatus.MessageNotFound:
                return new DeleteOutcome(ChatCommandStatus.NotFound);

            case DeleteStatus.NotSender:
                return new DeleteOutcome(ChatCommandStatus.Forbidden);

            default:
                throw new InvalidOperationException($"The message writer answered a delete with {result.Status}.");
        }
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
    /// → RATE_LIMITED).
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

    /// <summary>Whether an append outcome passed membership and so keeps its budget token.</summary>
    private static bool SpendsBudget(AppendResult result) => result.Status switch
    {
        AppendStatus.Appended => true,
        AppendStatus.Duplicate => result.SenderIsMember,
        _ => false,
    };

    private static SendOutcome Ack(ChatMessageRecord message, bool duplicate) =>
        new(ChatCommandStatus.Ok, message.Id, message.Seq, message.CreatedAt, duplicate);

    private static ChatMessageRecord Required(ChatMessageRecord? message) =>
        message ?? throw new InvalidOperationException("The message writer reported a message outcome without the message.");
}
