using Yanki.Core.Domain;

namespace Yanki.Core.Conversations;

/// <summary>
/// A committed domain event (plan T14). The business rules (m2-chat) hand every event to
/// <see cref="IChatEventSink"/> after the transaction that produced it has committed; the hub
/// (m2-hub-delivery) encodes it once, delivers it to local connections and publishes it to the mesh.
/// Events from HTTP requests take the same path. Core does not know the wire format: the one mapping to
/// <c>yanki.v1.ServerFrame</c> is the frozen <c>Yanki.Realtime.Contracts.ChatFrames</c>, used by live
/// delivery and the replay alike, and each event names the frame it becomes.
/// </summary>
/// <param name="ConversationId">The conversation the event belongs to.</param>
public abstract record ChatEvent(Guid ConversationId);

/// <summary>Why a message event is being delivered (becomes <c>DeliveryPath</c> on the frame).</summary>
public enum ChatEventOrigin
{
    /// <summary>A new message, just committed (live path; the frame carries no <c>path</c>).</summary>
    Live = 0,

    /// <summary>
    /// A duplicate <c>SendMessage</c> re-broadcasts the stored message in its current state (T3 ii,
    /// <c>DELIVERY_PATH_REBROADCAST</c>); the frame gets a new event id.
    /// </summary>
    Rebroadcast = 1,
}

/// <summary>
/// A message with a new seq, or a re-broadcast of a stored one. Becomes <c>MessageAppended</c>, delivered
/// to every connection of every member that can see <c>Message.Seq</c> (K7), the sender's own included.
/// </summary>
/// <param name="Message">The message in its current state (a live append has <c>Rev = 0</c>).</param>
/// <param name="MembersRev"><c>members_rev</c> read in the same statement as the write (T4); the hub reloads its member cache first when its copy is older.</param>
/// <param name="Origin">Live append or re-broadcast.</param>
public sealed record MessageAppendedEvent(ChatMessageRecord Message, long MembersRev, ChatEventOrigin Origin)
    : ChatEvent(Message.ConversationId)
{
    /// <inheritdoc />
    public override string ToString() => $"MessageAppendedEvent {{ {Message}, MembersRev = {MembersRev}, Origin = {Origin} }}";
}

/// <summary>
/// An existing message changed (M2: it was deleted, K5; M3: also edited, reacted to, deleted by a moderator). Becomes
/// <c>MessageChanged</c> with the current state, delivered to every member that can see the message's seq.
/// </summary>
/// <param name="Message">Current state; <c>Message.Rev</c> is the new rev.</param>
/// <param name="MembersRev"><c>members_rev</c> read in the same statement as the write (T4).</param>
public sealed record MessageChangedEvent(ChatMessageRecord Message, long MembersRev)
    : ChatEvent(Message.ConversationId)
{
    /// <inheritdoc />
    public override string ToString() => $"MessageChangedEvent {{ {Message}, MembersRev = {MembersRev} }}";
}

/// <summary>
/// Members were added or removed (leaving included). Becomes <c>MembershipChanged</c>, delivered to every
/// member after the change and to every removed user. Emitted only when something changed.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="MembersRev">The version after the change.</param>
/// <param name="AddedUserIds">Users that became members.</param>
/// <param name="RemovedUserIds">Users that stopped being members.</param>
public sealed record MembershipChangedEvent(
    Guid ConversationId,
    long MembersRev,
    IReadOnlyList<Guid> AddedUserIds,
    IReadOnlyList<Guid> RemovedUserIds) : ChatEvent(ConversationId);

/// <summary>
/// A conversation was created (a new DM or group, answered <c>201</c>). Becomes
/// <c>MembershipChanged{membersRev: 1, addedUserIds: every initial member}</c>, delivered to every initial
/// member.
/// </summary>
/// <param name="ConversationId">The new conversation.</param>
/// <param name="Type">DM or group; M3: also a channel (created by <c>POST /api/v1/teams</c> for General, or
/// <c>POST /api/v1/teams/{teamId}/channels</c>).</param>
/// <param name="MembersRev">Always 1.</param>
/// <param name="MemberUserIds">Every initial member, the creator included.</param>
public sealed record ConversationCreatedEvent(
    Guid ConversationId,
    ConversationType Type,
    long MembersRev,
    IReadOnlyList<Guid> MemberUserIds) : ChatEvent(ConversationId);

/// <summary>
/// A user's read cursor moved forward through <c>MarkRead</c>. Becomes <c>ReadUpdated</c>, delivered to
/// every connection of that user only. Not emitted for the sender's implicit cursor move on send.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="UserId">The reader.</param>
/// <param name="LastReadSeq">The new cursor.</param>
public sealed record ReadAdvancedEvent(Guid ConversationId, Guid UserId, long LastReadSeq) : ChatEvent(ConversationId);

/// <summary>
/// M3 (T3): a user's own reactions on a message changed. Becomes the hint <c>OwnReactionsUpdated</c>, delivered to every
/// connection of <paramref name="UserId"/> only (the requesting one included; no order against the <c>Ack</c>);
/// mesh kind <c>EVENT_KIND_USER_HINT</c>, persistent. Published after the reaction write committed, only when it
/// changed something (a new rev).
/// </summary>
/// <param name="ConversationId">The message's conversation.</param>
/// <param name="UserId">The reacting user, the only recipient.</param>
/// <param name="MessageId">The message.</param>
/// <param name="Rev">The rev the write took; the set is valid at it.</param>
/// <param name="Emojis">The user's complete set of emojis on the message as of <paramref name="Rev"/>.</param>
public sealed record OwnReactionsUpdatedEvent(Guid ConversationId, Guid UserId, Guid MessageId, long Rev, IReadOnlyList<string> Emojis)
    : ChatEvent(ConversationId);

/// <summary>
/// M3 (T6, P5): a conversation changed in a way the <c>/sync</c> row shows. Becomes the hint <c>ConversationUpdated</c>
/// (persistent; overflow scoped to the conversation). Two forms, one per <see cref="ConversationUpdateScope"/>:
/// the conversation itself changed (title, topic, archive: every member, mesh kind <c>EVENT_KIND_CONVERSATION_HINT</c>
/// with <paramref name="MembersRev"/>), or one member's own row changed (muted, notify level, or the role of an heir when
/// ownership passed, P20 as: that member's connections only, <c>EVENT_KIND_USER_HINT</c>). Published only when something
/// changed.
/// </summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="Scope">Who receives it.</param>
/// <param name="MembersRev">For <see cref="ConversationUpdateScope.Members"/>: <c>members_rev</c> read with the write (T4); 0 otherwise.</param>
/// <param name="UserId">For <see cref="ConversationUpdateScope.OneMember"/>: the member whose own row changed.</param>
public sealed record ConversationUpdatedEvent(Guid ConversationId, ConversationUpdateScope Scope, long MembersRev, Guid? UserId)
    : ChatEvent(ConversationId);

/// <summary>Recipients of a <see cref="ConversationUpdatedEvent"/>.</summary>
public enum ConversationUpdateScope
{
    /// <summary>Every member of the conversation (title, topic or archive changed).</summary>
    Members = 0,

    /// <summary>One member's connections (their own <c>muted</c> or <c>notifyLevel</c> changed, or they inherited a channel's ownership: P20 as).</summary>
    OneMember = 1,
}

/// <summary>
/// M3 (T6, P5): a hint that a client's view of a team changed. Becomes <c>TeamUpdated</c>, an ephemeral frame (dropped
/// first under backpressure, no <c>ResyncRequired</c>). The delivery side coalesces per team on each node (at most one
/// broadcast per <c>Yanki:Realtime:TeamUpdatedWindowMs</c>, recipients merged; the first change of a window goes at
/// once). Two forms: the team itself changed (name, description: every member of the team, routed through the
/// General channel's members, mesh kind <c>EVENT_KIND_CONVERSATION_HINT</c>), or the recipients' own membership or
/// role changed (<c>EVENT_KIND_USER_HINT</c> to <paramref name="UserIds"/> only).
/// </summary>
/// <param name="ConversationId">The team's General channel: the routing conversation of <see cref="TeamUpdateScope.Team"/>, informational otherwise.</param>
/// <param name="TeamId">The team.</param>
/// <param name="Scope">Who receives it.</param>
/// <param name="MembersRev">For <see cref="TeamUpdateScope.Team"/>: the General channel's <c>members_rev</c> read with the write; 0 otherwise.</param>
/// <param name="UserIds">For <see cref="TeamUpdateScope.Users"/>: the users whose membership or role changed; empty otherwise.</param>
public sealed record TeamUpdatedEvent(Guid ConversationId, Guid TeamId, TeamUpdateScope Scope, long MembersRev, IReadOnlyList<Guid> UserIds)
    : ChatEvent(ConversationId);

/// <summary>Recipients of a <see cref="TeamUpdatedEvent"/>.</summary>
public enum TeamUpdateScope
{
    /// <summary>Every member of the team, through the General channel's members after the change.</summary>
    Team = 0,

    /// <summary>The listed users only (created the team, added, removed, left, role changed, inherited ownership).</summary>
    Users = 1,
}

/// <summary>
/// Where committed domain events go (plan T14). Implemented by m2-hub-delivery; called by m2-chat.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Call only after the producing transaction committed, once per event, in commit order per
/// conversation where the caller knows it.</item>
/// <item>The call only enqueues: it never awaits I/O (no socket, no peer, no SQL) and in practice completes
/// synchronously, so it adds nothing to the send→ack hot path. A member-cache reload the event needs (T4:
/// its <c>MembersRev</c> is newer than the cached copy, or the entry is missing or expired) happens on the
/// delivery side after the call returned; delivery holds the conversation's later events behind it, so
/// per-conversation commit order is kept. The caller must still not hold locks across the call.</item>
/// <item>It never throws for a delivery problem (the recovery paths T2/T3 repair a lost live event); it
/// throws only <see cref="OperationCanceledException"/> when its cancellation token is cancelled.</item>
/// <item>A send's <c>Ack</c> does not wait for this call to finish being delivered: the protocol gives no
/// order between the <c>Ack</c> and the sender's own <c>MessageAppended</c>.</item>
/// </list>
/// </remarks>
public interface IChatEventSink
{
    /// <summary>Accepts one committed event for local delivery and the mesh.</summary>
    ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken);
}
