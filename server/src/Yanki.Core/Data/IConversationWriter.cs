using Yanki.Core.Conversations;

namespace Yanki.Core.Data;

/// <summary>
/// Conversation and member writes (plan T10, K7, K9; docs/protocol.md "HTTP API (M2)"). Implemented by
/// m2-data; singleton, thread-safe, callable without a DI scope. Transient failures throw
/// <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// <para>Every write that changes the member set increments <c>members_rev</c> by exactly one in the same
/// transaction and updates the conversation row, so it serializes with sends on the row lock (T4). A write
/// that changes nothing changes no counter. Creation sets <c>members_rev = 1</c>.</para>
/// <para>The protocol orders the checks of each endpoint; checks that need no SQL (body shape, buckets,
/// list length) are the caller's (m2-chat), so the <c>Find*</c> methods exist to answer "already exists"
/// before a bucket is spent. "Unknown user" always means no such user or a user whose state is not
/// <c>Active</c>.</para>
/// <para>Visibility (K7): a member added to an existing conversation gets the adder's own
/// <c>visible_from_seq</c> when <c>includeHistory</c> (1 for an adder who sees everything: nobody passes on more
/// than they can read), else <c>last_seq + 1</c>, and <c>last_read_seq = last_seq</c> in both cases;
/// initial members and channel members get 1. The caller resolves <c>includeHistory</c> from
/// <c>ChatOptions.AddedMemberHistory</c>.</para>
/// <para>Returned <see cref="SyncConversationRecord"/>s are the caller's own row, as <c>/sync</c> would return it.</para>
/// </remarks>
public interface IConversationWriter
{
    /// <summary>Whether a DM between the two users exists, and whether the peer is a known active user.</summary>
    Task<DmLookup> FindDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the DM between the two users, or returns the existing one. Idempotent and race-free: two
    /// concurrent creations by either side yield one conversation (<c>dm_pairs</c> key); exactly one caller
    /// sees <see cref="CreateStatus.Created"/>. Self-DM is the caller's <c>400</c> and never reaches here.
    /// </summary>
    Task<DmCreateResult> CreateDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken);

    /// <summary>The group a creator made with <paramref name="requestId"/>, if any (idempotency key <c>(creator, requestId)</c>).</summary>
    Task<GroupLookup> FindGroupAsync(Guid creatorId, Guid requestId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a group, or returns the one this key already created. The creator is a member and the owner;
    /// <see cref="GroupCreateRequest.MemberUserIds"/> holds the other members, distinct, without the
    /// creator (the caller normalizes and checks the group cap on the list length). Concurrent requests
    /// with one key create one group. Unknown users fail the whole request; nothing is written.
    /// </summary>
    Task<GroupCreateResult> CreateGroupAsync(GroupCreateRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Adds users to a group. Checks, in order and in one transaction: the actor is a member (else
    /// <see cref="MemberChangeStatus.NotMember"/>); the conversation is a group
    /// (<see cref="MemberChangeStatus.NotGroup"/>); every user is known and active
    /// (<see cref="MemberChangeStatus.UnknownUser"/>); current members plus the new ones stay within
    /// <paramref name="maxMembers"/> (<see cref="MemberChangeStatus.LimitExceeded"/>). Users who are already
    /// members are ignored; when none is new the result is <see cref="MemberChangeStatus.NoChange"/>.
    /// </summary>
    Task<AddMembersResult> AddMembersAsync(
        Guid conversationId,
        Guid actorId,
        IReadOnlyCollection<Guid> userIds,
        bool includeHistory,
        int maxMembers,
        CancellationToken cancellationToken);

    /// <summary>
    /// Removes <paramref name="targetUserId"/> (leaving when it is the actor). Checks, in order: the actor
    /// is a member (<see cref="MemberChangeStatus.NotMember"/>); a group
    /// (<see cref="MemberChangeStatus.NotGroup"/>); for another user, the actor is the owner
    /// (<see cref="MemberChangeStatus.Forbidden"/>; K9); the target is a member (else
    /// <see cref="MemberChangeStatus.NoChange"/>). When the owner leaves and members remain, ownership passes
    /// to the member with the oldest <c>joined_at</c>, ties broken by the smallest canonical (lower-case
    /// <c>8-4-4-4-12</c>) user id string, not by SQL Server's <c>uniqueidentifier</c> order. The last member
    /// leaving leaves the group memberless. The removed member's row is deleted (K7).
    /// </summary>
    Task<RemoveMemberResult> RemoveMemberAsync(Guid conversationId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken);

    /// <summary>
    /// M4 (T16, docs/protocol.md "Grup adı (T16)"): sets a group's title. Checks, in order and in one transaction under the
    /// conversation row lock: the actor is a member (else <see cref="MemberChangeStatus.NotMember"/>); a group (else
    /// <see cref="MemberChangeStatus.NotGroup"/>); a title equal to the stored one (ordinal) is
    /// <see cref="MemberChangeStatus.NoChange"/> and writes nothing; otherwise <see cref="MemberChangeStatus.Changed"/>.
    /// No counter moves. The title is already non-empty and within <c>ChatOptions.MaxGroupTitleLength</c> (the caller's).
    /// The default body refuses, so a test double of the M2 writer compiles without it.
    /// </summary>
    Task<GroupRenameResult> RenameGroupAsync(Guid conversationId, Guid actorId, string title, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This conversation writer does not rename groups.");
}

/// <summary>Result of <see cref="IConversationWriter.RenameGroupAsync"/>.</summary>
/// <param name="Status">Changed, NoChange, NotMember or NotGroup.</param>
/// <param name="MembersRev">The group's member version (unchanged by a rename), for Changed and NoChange.</param>
/// <param name="Conversation">The actor's sync row after the request, for Changed and NoChange.</param>
public sealed record GroupRenameResult(MemberChangeStatus Status, long MembersRev, SyncConversationRecord? Conversation);

/// <summary>Outcome of a lookup before creation.</summary>
public enum LookupStatus
{
    /// <summary>Nothing exists for this key yet.</summary>
    NotFound = 0,

    /// <summary>It exists and the caller is a member: <c>Conversation</c> is set.</summary>
    Exists = 1,

    /// <summary>DM: the peer is unknown or not active. Group: the key exists but the creator is no longer a member.</summary>
    Unavailable = 2,
}

/// <summary>Result of <see cref="IConversationWriter.FindDmAsync"/> (<see cref="LookupStatus.Unavailable"/>: unknown or inactive peer, checked first).</summary>
public sealed record DmLookup(LookupStatus Status, SyncConversationRecord? Conversation);

/// <summary>Result of <see cref="IConversationWriter.FindGroupAsync"/> (<see cref="LookupStatus.Unavailable"/>: the creator left or was removed).</summary>
public sealed record GroupLookup(LookupStatus Status, SyncConversationRecord? Conversation);

/// <summary>Outcome of a creation.</summary>
public enum CreateStatus
{
    /// <summary>Created now (<c>201</c>; <c>members_rev = 1</c>; the caller publishes <see cref="ConversationCreatedEvent"/>).</summary>
    Created = 0,

    /// <summary>It already existed, possibly created by a concurrent request (<c>200</c>, no event).</summary>
    Existing = 1,

    /// <summary>DM: the peer is unknown or inactive. Group: a listed user is unknown or inactive (<c>404</c>).</summary>
    UnknownUser = 2,

    /// <summary>Group only: the key exists but the creator is no longer a member of that group (<c>404</c>).</summary>
    CreatorNotMember = 3,
}

/// <summary>Result of <see cref="IConversationWriter.CreateDmAsync"/>.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="Conversation">The caller's sync row, for Created and Existing.</param>
/// <param name="MemberUserIds">Both members, for Created.</param>
public sealed record DmCreateResult(CreateStatus Status, SyncConversationRecord? Conversation, IReadOnlyList<Guid> MemberUserIds);

/// <summary>What <see cref="IConversationWriter.CreateGroupAsync"/> writes.</summary>
/// <param name="CreatorId">Creator, member and owner.</param>
/// <param name="RequestId">The client-chosen idempotency key.</param>
/// <param name="MemberUserIds">Other initial members: distinct, without the creator.</param>
/// <param name="Title">Optional title, already within <c>ChatOptions.MaxGroupTitleLength</c>.</param>
public sealed record GroupCreateRequest(Guid CreatorId, Guid RequestId, IReadOnlyList<Guid> MemberUserIds, string? Title)
{
    /// <summary>Never the title.</summary>
    public override string ToString() => $"GroupCreateRequest {{ RequestId = {RequestId}, Members = {MemberUserIds.Count} }}";
}

/// <summary>Result of <see cref="IConversationWriter.CreateGroupAsync"/>.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="Conversation">The creator's sync row, for Created and Existing.</param>
/// <param name="MemberUserIds">Every initial member including the creator, for Created.</param>
public sealed record GroupCreateResult(CreateStatus Status, SyncConversationRecord? Conversation, IReadOnlyList<Guid> MemberUserIds);

/// <summary>Outcome of a member change.</summary>
public enum MemberChangeStatus
{
    /// <summary>The member set changed; <c>MembersRev</c> is the new version.</summary>
    Changed = 0,

    /// <summary>Nothing changed (all already members / target not a member); <c>MembersRev</c> is the current version.</summary>
    NoChange = 1,

    /// <summary>The actor is not a member, or the conversation does not exist (<c>404</c>).</summary>
    NotMember = 2,

    /// <summary>The conversation is a DM or a channel (<c>400</c>).</summary>
    NotGroup = 3,

    /// <summary>A user to add is unknown or inactive (<c>404</c>).</summary>
    UnknownUser = 4,

    /// <summary>The group cap would be exceeded (<c>422</c>).</summary>
    LimitExceeded = 5,

    /// <summary>Removing another user without being the owner (<c>403</c>).</summary>
    Forbidden = 6,
}

/// <summary>Result of <see cref="IConversationWriter.AddMembersAsync"/>.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="MembersRev">For Changed and NoChange.</param>
/// <param name="AddedUserIds">For Changed: the users that became members.</param>
public sealed record AddMembersResult(MemberChangeStatus Status, long MembersRev, IReadOnlyList<Guid> AddedUserIds);

/// <summary>Result of <see cref="IConversationWriter.RemoveMemberAsync"/>.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="MembersRev">For Changed and NoChange.</param>
/// <param name="NewOwnerId">For Changed when the owner left and ownership moved.</param>
public sealed record RemoveMemberResult(MemberChangeStatus Status, long MembersRev, Guid? NewOwnerId);
