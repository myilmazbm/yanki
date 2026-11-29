using System.Collections.Frozen;
using Yanki.Core.Domain;

namespace Yanki.Core.Conversations;

/// <summary>
/// The node's cached view of who is a member of a conversation (plan T4, T5). One source for both
/// authorization (<c>IAuthz</c>: HTTP, resume and focus checks) and delivery (which local connections get
/// an event, and from which seq on). Implemented by m2-hub-delivery in <c>Yanki.Realtime</c>; registered
/// as a singleton; every member is thread-safe.
/// </summary>
/// <remarks>
/// <para>Rules every implementation keeps:</para>
/// <list type="bullet">
/// <item>The list and its <see cref="ConversationMembership.MembersRev"/> are loaded together, from one
/// statement (<c>Yanki.Core.Data.IConversationReader.ReadMembersAsync</c>).</item>
/// <item>A cached entry is reloaded only when a newer version is known (<see cref="GetAtLeastAsync"/>,
/// <see cref="Invalidate"/>) or when it is older than <c>Yanki:Realtime:MemberCacheLifetimeMs</c>
/// (30 s by default, the documented leak window for ephemeral events and hints, docs/protocol.md
/// "Abonelik ve teslim"). A loaded value is never replaced by a lower version.</item>
/// <item>Concurrent callers for the same conversation share one load.</item>
/// <item>A failed load throws (<c>Yanki.Core.Data.DataUnavailableException</c> for transient SQL
/// failures); the previous entry, if any, stays cached and is not served past its lifetime.</item>
/// </list>
/// <para>The send path does not use this cache for its check: membership of a send is decided inside the
/// write batch (<c>IChatMessageWriter.AppendAsync</c>). It reads the member count of the per-conversation
/// budget with <see cref="TryGetCached"/>, which never loads, so a send or a delete never goes to SQL for
/// the member list before its write.</para>
/// </remarks>
public interface IConversationMembership
{
    /// <summary>
    /// The cached membership of <paramref name="conversationId"/>, loaded when absent or past its lifetime;
    /// null when the conversation does not exist.
    /// </summary>
    ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="GetAsync"/>, but a cached entry whose version is lower than
    /// <paramref name="minMembersRev"/> is reloaded first (T4: an event carrying a higher
    /// <c>members_rev</c> waits for the reload and is delivered with the reloaded list). The result can
    /// carry a higher version than asked for, never a lower one unless the conversation's row says so
    /// (null when the conversation does not exist).
    /// </summary>
    ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken);

    /// <summary>
    /// The live cached entry of <paramref name="conversationId"/> (loaded and within its lifetime; a pending hint
    /// does not hide it), or null; never loads, never blocks on a load, never throws. For estimates only: the
    /// member count of the per-conversation send budget. Never an authorization decision.
    /// </summary>
    ConversationMembership? TryGetCached(Guid conversationId);

    /// <summary>
    /// A membership hint (<c>MembershipChanged</c>, local or from the mesh): when
    /// <paramref name="membersRev"/> is higher than the cached version the entry is marked stale and the
    /// next read reloads it. Never blocks, never throws.
    /// </summary>
    void Invalidate(Guid conversationId, long membersRev);
}

/// <summary>
/// An immutable membership snapshot of one conversation at one <see cref="MembersRev"/>.
/// </summary>
public sealed class ConversationMembership
{
    private readonly FrozenDictionary<Guid, MemberRecord> _members;

    /// <summary>Builds the view of <paramref name="snapshot"/>; <paramref name="loadedAt"/> starts its lifetime.</summary>
    public ConversationMembership(ConversationMembersSnapshot snapshot, DateTimeOffset loadedAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ConversationId = snapshot.ConversationId;
        Type = snapshot.Type;
        MembersRev = snapshot.MembersRev;
        LoadedAt = loadedAt;
        Members = snapshot.Members;
        _members = snapshot.Members.ToFrozenDictionary(static m => m.UserId);
    }

    /// <summary>The conversation.</summary>
    public Guid ConversationId { get; }

    /// <summary>DM, group or channel.</summary>
    public ConversationType Type { get; }

    /// <summary>The version this member set belongs to.</summary>
    public long MembersRev { get; }

    /// <summary>When the snapshot was loaded (node clock).</summary>
    public DateTimeOffset LoadedAt { get; }

    /// <summary>Every member, in no particular order.</summary>
    public IReadOnlyList<MemberRecord> Members { get; }

    /// <summary>Number of members (the per-conversation budget divides by it).</summary>
    public int Count => _members.Count;

    /// <summary>The member record of <paramref name="userId"/>, when that user is a member.</summary>
    public bool TryGetMember(Guid userId, [NotNullWhen(true)] out MemberRecord? member) =>
        _members.TryGetValue(userId, out member);

    /// <summary>Whether <paramref name="userId"/> is a member.</summary>
    public bool IsMember(Guid userId) => _members.ContainsKey(userId);

    /// <summary>
    /// Whether the message with <paramref name="seq"/> is visible to <paramref name="userId"/>: a member
    /// whose <c>VisibleFromSeq ≤ seq</c> (K7). Applies to <c>MessageAppended</c> and to
    /// <c>MessageChanged</c> alike (the changed message's seq decides).
    /// </summary>
    public bool CanSee(Guid userId, long seq) =>
        _members.TryGetValue(userId, out MemberRecord? member) && seq >= member.VisibleFromSeq;
}
