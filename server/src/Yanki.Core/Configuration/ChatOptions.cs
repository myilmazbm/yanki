using System.ComponentModel.DataAnnotations;

namespace Yanki.Core.Configuration;

/// <summary>
/// <c>Yanki:Chat</c> — the business limits of conversations and messages (docs/protocol.md "Sınırlar ve
/// hız", "HTTP API (M2)"). Read by the chat use cases and HTTP handlers (m2-chat) and by the realtime
/// inbound pipeline (m2-hub-inbound), which announces the message limits in <c>Welcome.limits</c> and
/// enforces them before a send reaches the use case. Every limit here is per node.
/// </summary>
/// <remarks>
/// Frozen by m2-contracts-seams: names, defaults and ranges change only through the lead. Registered by
/// <see cref="YankiOptionsRegistration.AddYankiChatOptions"/>.
/// </remarks>
public sealed class ChatOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = YankiConfiguration.ChatSection;

    /// <summary>
    /// Largest <c>SendMessage.body</c> in UTF-16 code units (<c>string.Length</c>), announced as
    /// <c>Welcome.limits.maxBodyLength</c>; longer bodies get <c>LIMIT_EXCEEDED</c>. Owner decision K10:
    /// 4,000. The storage column is <c>nvarchar(4000)</c>, so the upper
    /// bound of the range is the column size; a larger limit needs a migration first.
    /// </summary>
    [Range(1, 4_000)]
    public int MaxBodyLength { get; set; } = 4_000;

    /// <summary>Largest <c>SendMessage.metadata</c> in UTF-8 bytes, announced as <c>maxMetadataBytes</c>.</summary>
    [Range(0, 16_384)]
    public int MaxMetadataBytes { get; set; } = 4_096;

    /// <summary>
    /// Most members of a group, the creator included (<c>422 limit_exceeded</c> above it). K9: 250 by
    /// default, configurable.
    /// </summary>
    [Range(2, 10_000)]
    public int MaxGroupMembers { get; set; } = 250;

    /// <summary>Longest group title in Unicode code points (not UTF-16 units); <c>422 limit_exceeded</c> above it.</summary>
    [Range(1, 1_000)]
    public int MaxGroupTitleLength { get; set; } = 200;

    /// <summary>
    /// Member count from which a conversation has a per-conversation send budget (T7). Conversations
    /// with fewer members have none.
    /// </summary>
    [Range(2, 1_000_000)]
    public int LargeConversationMembers { get; set; } = 100;

    /// <summary>
    /// Numerator of the per-conversation send budget: a large conversation with <c>n</c> members accepts
    /// <c>LargeConversationDeliveriesPerSecond / n</c> sends per second (token bucket, burst of one
    /// second's worth, at least one). The default allows 250 msg/s in a 1k-member channel, above the
    /// 200 msg/s of exit criterion 3. The budget is checked and spent only after the membership check
    /// passed (docs/protocol.md "Gönderim" step 5); sends, deletes and duplicate re-broadcasts spend it.
    /// </summary>
    [Range(1_000, 100_000_000)]
    public int LargeConversationDeliveriesPerSecond { get; set; } = 250_000;

    /// <summary>
    /// New conversations (a new DM or a new group, answered <c>201</c>; M3: also a new team or channel) a user may
    /// create per minute (token bucket). K9. M3 (P15 c): a real number like every rate option; the burst is
    /// <see cref="ConversationCreateBurst"/>, equal to the rate unless set (M2's rule).
    /// </summary>
    [Range(0.001, 10_000d)]
    public double ConversationCreatesPerMinute { get; set; } = 10;

    /// <summary>
    /// M3: burst of the conversation creation bucket (fixture knob <c>userCreateBurst</c>). Unset (the default), the
    /// burst equals <see cref="ConversationCreatesPerMinute"/>, M2's rule; see <see cref="EffectiveConversationCreateBurst"/>.
    /// </summary>
    [Range(1, 10_000)]
    public int? ConversationCreateBurst { get; set; }

    /// <summary>The creation bucket's burst: <see cref="ConversationCreateBurst"/>, or the rate rounded up (at least 1) when unset.</summary>
    public double EffectiveConversationCreateBurst =>
        ConversationCreateBurst ?? Math.Max(1d, Math.Ceiling(ConversationCreatesPerMinute));

    /// <summary>
    /// Member-add requests (<c>POST …/members</c>) a user may make per minute (token bucket, burst equal
    /// to the rate). K9.
    /// </summary>
    [Range(1, 10_000)]
    public int MemberAddsPerMinute { get; set; } = 60;

    /// <summary>
    /// Whether a sender may delete their own message. K5: yes (the default). When false every <c>DeleteMessage</c> gets the permanent
    /// <c>Error{FORBIDDEN, "Deleting messages is not enabled."}</c>.
    /// </summary>
    public bool AllowDeleteOwnMessage { get; set; } = true;

    /// <summary>
    /// What a member added to an existing group may read. K7:
    /// <see cref="AddedMemberHistory.AdderChooses"/>: <c>includeHistory</c> of the request, default false).
    /// Channels always show full history; a removed member reads nothing whatever this says.
    /// </summary>
    public AddedMemberHistory AddedMemberHistory { get; set; } = AddedMemberHistory.AdderChooses;

    /// <summary>Default <c>limit</c> of <c>GET …/messages</c>.</summary>
    [Range(1, 100)]
    public int HistoryDefaultLimit { get; set; } = 50;

    /// <summary>Default <c>limit</c> of <c>GET …/changes</c>.</summary>
    [Range(1, 100)]
    public int ChangesDefaultLimit { get; set; } = 100;

    /// <summary>Largest <c>limit</c> of the history and change pages; larger values are <c>400 bad_request</c>.</summary>
    public const int MaxPageLimit = 100;

    /// <summary>
    /// M3 (T4): most user ids in <c>mentions.userIds</c> of a <c>SendMessage</c> or <c>EditMessage</c>, announced as
    /// <c>Welcome.limits.maxMentionsPerMessage</c>; more is <c>LIMIT_EXCEEDED</c>. The stored list (<c>messages.mentions</c>,
    /// <c>varbinary(321)</c>) holds at most 20, so 20 is also the upper bound.
    /// </summary>
    [Range(1, 20)]
    public int MaxMentionsPerMessage { get; set; } = 20;

    /// <summary>
    /// M3 (T3, P7): most distinct emojis in a message's reaction summary, announced as
    /// <c>maxReactionsPerMessage</c>; a new emoji above it is <c>LIMIT_EXCEEDED</c>. The stored summary holds at most 20.
    /// </summary>
    [Range(1, 20)]
    public int MaxReactionsPerMessage { get; set; } = 20;

    /// <summary>
    /// M3 (K5): how long after <c>createdAt</c> the sender may edit, in seconds, announced as <c>editWindowSeconds</c>;
    /// 0 = no window (the default). Past it an edit is <c>FORBIDDEN</c> ("The edit window has passed.").
    /// </summary>
    [Range(0, 31_536_000)]
    public int EditWindowSeconds { get; set; }

    /// <summary>
    /// M3 (K6): up to this many members every member may mention everyone; above it only the roles of the rule table
    /// (owner or admin; the team owner in a channel). Announced as <c>everyoneMaxMembers</c>.
    /// </summary>
    [Range(2, 1_000_000)]
    public int EveryoneMaxMembers { get; set; } = 100;

    /// <summary>
    /// M3 (T3): reaction detail requests (<c>GET …/messages/{messageId}/reactions</c>) a user may make per minute
    /// (a real number; token bucket with a burst of <see cref="ReactionDetailBurst"/>); <c>429</c> above it.
    /// </summary>
    [Range(0.1, 100_000d)]
    public double ReactionDetailRequestsPerMinute { get; set; } = 60;

    /// <summary>M3: burst of the reaction detail bucket.</summary>
    [Range(1, 100_000)]
    public int ReactionDetailBurst { get; set; } = 20;

    /// <summary>
    /// M3 (T12): loss audit digest requests (<c>GET …/audit</c>) a user may make per UTC day on a node (token bucket that
    /// refills at this many per day, full at the start); <c>429</c> above it. Per node, in memory, per user, approximate by
    /// design (docs/m3-plan.md P19 d): with N api nodes the effective limit is up to N times this, and a restart refills
    /// the bucket. The request count in <c>loss_audits</c> is for the report; it does not enforce the limit.
    /// </summary>
    [Range(1, 1_000_000)]
    public int LossAuditRequestsPerDay { get; set; } = 2_000;

    /// <summary>M3 (T1): default <c>limit</c> of the thread page (<c>GET …/threads/{rootId}</c>); the range is 1 to <see cref="MaxPageLimit"/>.</summary>
    public const int ThreadDefaultLimit = 50;

    /// <summary>M3 (T3): default <c>limit</c> of the reaction detail.</summary>
    public const int ReactionDetailDefaultLimit = 100;

    /// <summary>M3 (T3): largest <c>limit</c> of the reaction detail.</summary>
    public const int ReactionDetailMaxLimit = 200;

    /// <summary>M3 (T12): most seqs in one loss audit range (<c>toSeq − fromSeq + 1</c>).</summary>
    public const int MaxAuditRange = 1_000;

    /// <summary>M3 (P7): most user ids in one reaction summary entry (not announced).</summary>
    public const int MaxReactionUsersPerEmoji = 5;

    /// <summary>M3 (P7): most user ids over a whole reaction summary (not announced).</summary>
    public const int MaxReactionUsersPerSummary = 20;
}

/// <summary>
/// The visibility rule for members added to an existing group (K7). The added
/// member's <c>visibleFromSeq</c> is the adder's own when history is included (1 for an adder who sees everything),
/// otherwise <c>lastSeq + 1</c>.
/// </summary>
public enum AddedMemberHistory
{
    /// <summary>The adder decides per request (<c>includeHistory</c>, default false). K7 (c).</summary>
    AdderChooses = 0,

    /// <summary>Added members always see the history their adder sees; <c>includeHistory</c> is ignored. K7 (a).</summary>
    Always = 1,

    /// <summary>Added members never see earlier messages; <c>includeHistory</c> is ignored. K7 (b).</summary>
    Never = 2,
}
