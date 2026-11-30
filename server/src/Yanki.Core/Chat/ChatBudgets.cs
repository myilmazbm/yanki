using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Core.Chat;

/// <summary>
/// The chat budgets the business rules own (docs/protocol.md "Sınırlar ve hız"; plan T7, K9): the
/// per-conversation send budget of large conversations and the per-user HTTP buckets for creating
/// conversations and adding members; M3 ("Sınırlar ve hız (M3)"): the per-user reaction detail bucket and the per-user
/// daily loss-audit bucket (P19 d). All per node. The per-user send and reaction budgets and the request queue are the
/// inbound pipeline's. Singleton, thread-safe.
/// </summary>
/// <remarks>
/// Rates are real numbers (P15 c): a bucket refills at the configured rate however small, and a burst below one token
/// is raised to one. Nothing here is announced in <c>Welcome.limits</c>.
/// </remarks>
public sealed class ChatBudgets
{
    private readonly ChatOptions _options;
    private readonly TokenBucketSet<Guid> _conversations;
    private readonly TokenBucketSet<Guid> _creates;
    private readonly TokenBucketSet<Guid> _adds;
    private readonly TokenBucketSet<Guid> _reactionDetails;
    private readonly TokenBucketSet<Guid> _lossAudits;

    public ChatBudgets(IOptions<ChatOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options.Value;
        _conversations = new TokenBucketSet<Guid>(time);
        _creates = new TokenBucketSet<Guid>(time);
        _adds = new TokenBucketSet<Guid>(time);
        _reactionDetails = new TokenBucketSet<Guid>(time);
        _lossAudits = new TokenBucketSet<Guid>(time);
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

    /// <summary>
    /// M3 (T3): takes one reaction detail read from the user's bucket (<c>ReactionDetailRequestsPerMinute</c>, a real
    /// number, burst <c>ReactionDetailBurst</c>). Every request that passed the format checks spends it, a non-member's
    /// too (docs/m3-plan.md P19 c: the answer is the same, nothing leaks), and nothing gives it back.
    /// </summary>
    public bool TryTakeReactionDetail(Guid userId, out TimeSpan retryAfter) =>
        _reactionDetails.TryTake(userId, _options.ReactionDetailRequestsPerMinute / 60d, _options.ReactionDetailBurst, out retryAfter);

    /// <summary>
    /// M3 (T12, P19 d): takes one loss-audit digest from the user's bucket on this node: <c>LossAuditRequestsPerDay</c>
    /// tokens, full at the start, refilled evenly over a day. Approximate by design (with N nodes the effective limit is up
    /// to N times the option; a restart refills it). Spent like <see cref="TryTakeReactionDetail"/>.
    /// </summary>
    public bool TryTakeLossAudit(Guid userId, out TimeSpan retryAfter) =>
        _lossAudits.TryTake(userId, _options.LossAuditRequestsPerDay / SecondsPerDay, _options.LossAuditRequestsPerDay, out retryAfter);

    private const double SecondsPerDay = 86_400d;

    private (double Rate, double Burst) ConversationRate(int memberCount)
    {
        double rate = _options.LargeConversationDeliveriesPerSecond / (double)Math.Max(1, memberCount);
        return (rate, Math.Max(1d, rate));
    }
}
