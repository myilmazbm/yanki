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
    /// <c>Welcome.limits.maxBodyLength</c>; longer bodies get <c>LIMIT_EXCEEDED</c>. Owner decision
    /// pending: K10 (provisional answer 4,000). The storage column is <c>nvarchar(4000)</c>, so the upper
    /// bound of the range is the column size; a larger limit needs a migration first.
    /// </summary>
    [Range(1, 4_000)]
    public int MaxBodyLength { get; set; } = 4_000;

    /// <summary>Largest <c>SendMessage.metadata</c> in UTF-8 bytes, announced as <c>maxMetadataBytes</c>.</summary>
    [Range(0, 16_384)]
    public int MaxMetadataBytes { get; set; } = 4_096;

    /// <summary>
    /// Most members of a group, the creator included (<c>422 limit_exceeded</c> above it). Owner decision
    /// pending: K9 (provisional answer 250, configurable).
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
    /// New conversations (a new DM or a new group, answered <c>201</c>) a user may create per minute
    /// (token bucket, burst equal to the rate). Owner decision pending: K9.
    /// </summary>
    [Range(1, 10_000)]
    public int ConversationCreatesPerMinute { get; set; } = 10;

    /// <summary>
    /// Member-add requests (<c>POST …/members</c>) a user may make per minute (token bucket, burst equal
    /// to the rate). Owner decision pending: K9.
    /// </summary>
    [Range(1, 10_000)]
    public int MemberAddsPerMinute { get; set; } = 60;

    /// <summary>
    /// Whether a sender may delete their own message. Owner decision pending: K5 (provisional answer
    /// yes). When false every <c>DeleteMessage</c> gets the permanent
    /// <c>Error{FORBIDDEN, "Deleting messages is not enabled."}</c>.
    /// </summary>
    public bool AllowDeleteOwnMessage { get; set; } = true;

    /// <summary>
    /// What a member added to an existing group may read. Owner decision pending: K7 (provisional answer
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
}

/// <summary>
/// The visibility rule for members added to an existing group (owner decision pending: K7). The added
/// member's <c>visibleFromSeq</c> is 1 when history is included, otherwise <c>lastSeq + 1</c>.
/// </summary>
public enum AddedMemberHistory
{
    /// <summary>The adder decides per request (<c>includeHistory</c>, default false). K7 (c).</summary>
    AdderChooses = 0,

    /// <summary>Added members always see the full history; <c>includeHistory</c> is ignored. K7 (a).</summary>
    Always = 1,

    /// <summary>Added members never see earlier messages; <c>includeHistory</c> is ignored. K7 (b).</summary>
    Never = 2,
}
