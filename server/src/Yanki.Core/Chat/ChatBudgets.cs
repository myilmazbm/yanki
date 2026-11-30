using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Core.Chat;

/// <summary>
/// The chat budgets the business rules own (docs/protocol.md "Sınırlar ve hız"; plan T7, K9): the
/// per-conversation send budget of large conversations and the per-user HTTP buckets for creating
/// conversations and adding members. All per node. The per-user send budget and the request queue are the
/// inbound pipeline's (m2-hub-inbound). Singleton, thread-safe.
/// </summary>
public sealed class ChatBudgets
{
    private readonly ChatOptions _options;
    private readonly TokenBucketSet<Guid> _conversations;
    private readonly TokenBucketSet<Guid> _creates;
    private readonly TokenBucketSet<Guid> _adds;

    public ChatBudgets(IOptions<ChatOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options.Value;
        _conversations = new TokenBucketSet<Guid>(time);
        _creates = new TokenBucketSet<Guid>(time);
        _adds = new TokenBucketSet<Guid>(time);
    }

    /// <summary>
    /// Whether a conversation with <paramref name="memberCount"/> members has a send budget at all
    /// (<c>ChatOptions.LargeConversationMembers</c> or more).
    /// </summary>
    public bool HasConversationBudget(int memberCount) => memberCount >= _options.LargeConversationMembers;

    /// <summary>
    /// Takes one send (or delete, or re-broadcast) from a large conversation's budget:
    /// <c>LargeConversationDeliveriesPerSecond / memberCount</c> per second, a burst of one second's worth and
    /// at least one. Call only when <see cref="HasConversationBudget"/> is true and after the membership check
    /// passed (or is about to be made inside the write, see <c>IChatMessageWriter</c>).
    /// </summary>
    public bool TryTakeConversation(Guid conversationId, int memberCount, out TimeSpan retryAfter)
    {
        (double rate, double burst) = ConversationRate(memberCount);
        return _conversations.TryTake(conversationId, rate, burst, out retryAfter);
    }

    /// <summary>Gives back a token of <see cref="TryTakeConversation"/> that a non-member's request took.</summary>
    public void RefundConversation(Guid conversationId, int memberCount)
    {
        (double rate, double burst) = ConversationRate(memberCount);
        _conversations.Refund(conversationId, rate, burst);
    }

    /// <summary>Takes one creation (<c>201</c>) from the user's bucket (<c>ConversationCreatesPerMinute</c>, burst <c>ConversationCreateBurst</c>).</summary>
    public bool TryTakeCreate(Guid userId, out TimeSpan retryAfter) =>
        _creates.TryTake(userId, _options.ConversationCreatesPerMinute / 60d, _options.EffectiveConversationCreateBurst, out retryAfter);

    /// <summary>Gives back a creation token when the creation found an existing conversation after all (a race).</summary>
    public void RefundCreate(Guid userId) =>
        _creates.Refund(userId, _options.ConversationCreatesPerMinute / 60d, _options.EffectiveConversationCreateBurst);

    /// <summary>Takes one member-add request from the user's bucket (<c>MemberAddsPerMinute</c>).</summary>
    public bool TryTakeMemberAdd(Guid userId, out TimeSpan retryAfter) =>
        _adds.TryTake(userId, _options.MemberAddsPerMinute / 60d, _options.MemberAddsPerMinute, out retryAfter);

    /// <summary>Gives back a member-add token when the caller turned out not to be a member after all (a race).</summary>
    public void RefundMemberAdd(Guid userId) =>
        _adds.Refund(userId, _options.MemberAddsPerMinute / 60d, _options.MemberAddsPerMinute);

    private (double Rate, double Burst) ConversationRate(int memberCount)
    {
        double rate = _options.LargeConversationDeliveriesPerSecond / (double)Math.Max(1, memberCount);
        return (rate, Math.Max(1d, rate));
    }
}
