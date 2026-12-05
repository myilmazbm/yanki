using System.Text;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Teams;

namespace Yanki.Core.Chat;

/// <summary>
/// The conversation use cases behind the HTTP API (docs/protocol.md "HTTP API (M2)"; plan T10, K7, K9):
/// creating a DM or a group, adding and removing members. Each method runs the checks in the order the
/// protocol gives and stops at the first failure; the HTTP layer only parses and maps the outcome.
/// Singleton, thread-safe. Transient backend failures surface as <see cref="DataUnavailableException"/>.
/// </summary>
/// <remarks>
/// <para>Committed changes are published to <see cref="IChatEventSink"/> with
/// <see cref="CancellationToken.None"/> (a request cancelled after its commit still announces it), and the
/// node's member cache is told the new version at once, so this node's authorization checks see the change
/// without waiting for delivery to process the hint.</para>
/// </remarks>
public sealed class ConversationCommands
{
    private readonly IConversationWriter _writer;
    private readonly IConversationReader _reader;
    private readonly IConversationMembership _memberships;
    private readonly IChatEventSink _events;
    private readonly ChatBudgets _budgets;
    private readonly ChatOptions _options;
    private readonly TeamManagementBudget? _management;

    /// <param name="writer">The conversation writes.</param>
    /// <param name="reader">The member-scoped reads.</param>
    /// <param name="memberships">The node's member cache.</param>
    /// <param name="events">The change hints.</param>
    /// <param name="budgets">The M2 buckets (creation, member add).</param>
    /// <param name="options">The chat limits.</param>
    /// <param name="management">
    /// M4 (T16): the management bucket of P6, which the group rename draws from ("yönetim kovası"). Registered by the
    /// teams module (<c>AddYankiTeams</c>, every product host); a host without that module renames without a bucket.
    /// </param>
    public ConversationCommands(
        IConversationWriter writer,
        IConversationReader reader,
        IConversationMembership memberships,
        IChatEventSink events,
        ChatBudgets budgets,
        IOptions<ChatOptions> options,
        TeamManagementBudget? management = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _memberships = memberships ?? throw new ArgumentNullException(nameof(memberships));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _budgets = budgets ?? throw new ArgumentNullException(nameof(budgets));
        _options = options.Value;
        _management = management;
    }

    /// <summary>
    /// <c>POST /api/v1/conversations/dm</c> after the body was parsed: self → BadRequest; unknown or inactive
    /// peer → NotFound; existing DM → Existing (no bucket); empty bucket → RateLimited; create → Created.
    /// </summary>
    public async Task<CreateConversationOutcome> CreateDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken)
    {
        if (peerId == userId)
        {
            return CreateConversationOutcome.Failed(ConversationOutcomeStatus.BadRequest);
        }

        DmLookup lookup = await _writer.FindDmAsync(userId, peerId, cancellationToken);
        switch (lookup.Status)
        {
            case LookupStatus.Unavailable:
                return CreateConversationOutcome.Failed(ConversationOutcomeStatus.NotFound);
            case LookupStatus.Exists:
                return new CreateConversationOutcome(ConversationOutcomeStatus.Existing, Required(lookup.Conversation));
        }

        if (!_budgets.TryTakeCreate(userId, out TimeSpan retryAfter))
        {
            return CreateConversationOutcome.Limited(retryAfter);
        }

        DmCreateResult result = await _writer.CreateDmAsync(userId, peerId, cancellationToken);
        switch (result.Status)
        {
            case CreateStatus.Created:
                SyncConversationRecord created = Required(result.Conversation);
                await AnnounceCreatedAsync(created, result.MemberUserIds);
                return new CreateConversationOutcome(ConversationOutcomeStatus.Created, created);

            case CreateStatus.Existing:
                // The other side created it in the meantime: an existing DM never spends the bucket.
                _budgets.RefundCreate(userId);
                return new CreateConversationOutcome(ConversationOutcomeStatus.Existing, Required(result.Conversation));

            case CreateStatus.UnknownUser:
                return CreateConversationOutcome.Failed(ConversationOutcomeStatus.NotFound);

            default:
                throw new InvalidOperationException($"The conversation writer answered a DM creation with {result.Status}.");
        }
    }

    /// <summary>
    /// <c>POST /api/v1/conversations/group</c> after the body was parsed: existing key → Existing or NotFound
    /// (the creator left); title over <c>MaxGroupTitleLength</c> code points → LimitExceeded; empty bucket →
    /// RateLimited; <c>1 + distinct others</c> over <c>MaxGroupMembers</c> → LimitExceeded (no user looked up);
    /// unknown or inactive user → NotFound; create → Created.
    /// </summary>
    /// <param name="creatorId">The caller.</param>
    /// <param name="requestId">The client's idempotency key.</param>
    /// <param name="memberUserIds">The listed members; duplicates and the creator are dropped here.</param>
    /// <param name="title">Non-empty title, or null.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<CreateConversationOutcome> CreateGroupAsync(
        Guid creatorId,
        Guid requestId,
        IReadOnlyCollection<Guid> memberUserIds,
        string? title,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memberUserIds);

        GroupLookup lookup = await _writer.FindGroupAsync(creatorId, requestId, cancellationToken);
        switch (lookup.Status)
        {
            case LookupStatus.Unavailable:
                return CreateConversationOutcome.Failed(ConversationOutcomeStatus.NotFound);
            case LookupStatus.Exists:
                return new CreateConversationOutcome(ConversationOutcomeStatus.Existing, Required(lookup.Conversation));
        }

        if (title is not null && CodePoints(title) > _options.MaxGroupTitleLength)
        {
            return CreateConversationOutcome.Failed(ConversationOutcomeStatus.LimitExceeded);
        }

        if (!_budgets.TryTakeCreate(creatorId, out TimeSpan retryAfter))
        {
            return CreateConversationOutcome.Limited(retryAfter);
        }

        List<Guid> others = Distinct(memberUserIds, except: creatorId);
        if (1 + others.Count > _options.MaxGroupMembers)
        {
            return CreateConversationOutcome.Failed(ConversationOutcomeStatus.LimitExceeded);
        }

        GroupCreateResult result = await _writer.CreateGroupAsync(new GroupCreateRequest(creatorId, requestId, others, title), cancellationToken);
        switch (result.Status)
        {
            case CreateStatus.Created:
                SyncConversationRecord created = Required(result.Conversation);
                await AnnounceCreatedAsync(created, result.MemberUserIds);
                return new CreateConversationOutcome(ConversationOutcomeStatus.Created, created);

            case CreateStatus.Existing:
                // A concurrent request with the same key created it: the repeat never spends the bucket.
                _budgets.RefundCreate(creatorId);
                return new CreateConversationOutcome(ConversationOutcomeStatus.Existing, Required(result.Conversation));

            case CreateStatus.CreatorNotMember:
                _budgets.RefundCreate(creatorId);
                return CreateConversationOutcome.Failed(ConversationOutcomeStatus.NotFound);

            case CreateStatus.UnknownUser:
                return CreateConversationOutcome.Failed(ConversationOutcomeStatus.NotFound);

            default:
                throw new InvalidOperationException($"The conversation writer answered a group creation with {result.Status}.");
        }
    }

    /// <summary>
    /// <c>POST /api/v1/conversations/{id}/members</c>: caller not a member (or no such conversation) →
    /// NotFound; not a group → BadRequest; <paramref name="userIds"/> null (the body was malformed) →
    /// BadRequest (<paramref name="bodyTooLarge"/> → BodyTooLarge); empty bucket → RateLimited; distinct list longer than <c>MaxGroupMembers</c> →
    /// LimitExceeded (no user looked up); unknown or inactive user → NotFound; members plus new ones over the
    /// cap → LimitExceeded; add. On any failure nobody is added.
    /// </summary>
    /// <param name="conversationId">The group.</param>
    /// <param name="actorId">The caller.</param>
    /// <param name="userIds">The listed users, or null when the body was malformed.</param>
    /// <param name="includeHistory">The request's <c>includeHistory</c> (resolved against <c>AddedMemberHistory</c> here).</param>
    /// <param name="bodyTooLarge">The body was over the size the server reads (answered after membership and type).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<MemberChangeOutcome> AddMembersAsync(
        Guid conversationId,
        Guid actorId,
        IReadOnlyCollection<Guid>? userIds,
        bool includeHistory,
        bool bodyTooLarge,
        CancellationToken cancellationToken)
    {
        // Membership and type come before the body and the bucket, so a non-member learns neither the
        // conversation's type nor its size, and spends nothing. Read uncached: the authoritative answer, and
        // a member added a moment ago on another node is not refused by a stale cache.
        ConversationMembersSnapshot? snapshot = await _reader.ReadMembersAsync(conversationId, cancellationToken);
        if (snapshot is null || !snapshot.Members.Any(m => m.UserId == actorId))
        {
            return MemberChangeOutcome.Failed(ConversationOutcomeStatus.NotFound);
        }

        if (snapshot.Type != ConversationType.Group)
        {
            return MemberChangeOutcome.Failed(ConversationOutcomeStatus.BadRequest);
        }

        if (bodyTooLarge)
        {
            return MemberChangeOutcome.Failed(ConversationOutcomeStatus.BodyTooLarge);
        }

        if (userIds is null)
        {
            return MemberChangeOutcome.Failed(ConversationOutcomeStatus.BadRequest);
        }

        if (!_budgets.TryTakeMemberAdd(actorId, out TimeSpan retryAfter))
        {
            return MemberChangeOutcome.Limited(retryAfter);
        }

        List<Guid> distinct = Distinct(userIds, except: null);
        if (distinct.Count > _options.MaxGroupMembers)
        {
            return MemberChangeOutcome.Failed(ConversationOutcomeStatus.LimitExceeded);
        }

        bool history = _options.AddedMemberHistory switch
        {
            AddedMemberHistory.Always => true,
            AddedMemberHistory.Never => false,
            _ => includeHistory,
        };

        AddMembersResult result = await _writer.AddMembersAsync(conversationId, actorId, distinct, history, _options.MaxGroupMembers, cancellationToken);
        switch (result.Status)
        {
            case MemberChangeStatus.Changed:
                await AnnounceMembershipAsync(new MembershipChangedEvent(conversationId, result.MembersRev, result.AddedUserIds, []));
                return new MemberChangeOutcome(ConversationOutcomeStatus.Ok, result.MembersRev, result.AddedUserIds);

            case MemberChangeStatus.NoChange:
                return new MemberChangeOutcome(ConversationOutcomeStatus.Ok, result.MembersRev, []);

            case MemberChangeStatus.NotMember:
                // Removed between the membership read and the write: in protocol order the request never
                // reached the bucket, so the token goes back.
                _budgets.RefundMemberAdd(actorId);
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.NotFound);

            case MemberChangeStatus.UnknownUser:
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.NotFound);

            case MemberChangeStatus.NotGroup:
                _budgets.RefundMemberAdd(actorId);
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.BadRequest);

            case MemberChangeStatus.LimitExceeded:
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.LimitExceeded);

            default:
                throw new InvalidOperationException($"The conversation writer answered a member add with {result.Status}.");
        }
    }

    /// <summary>
    /// <c>DELETE /api/v1/conversations/{id}/members/{userId}</c>: caller not a member → NotFound; not a group
    /// → BadRequest; the caller leaves; another target without being the owner → Forbidden; target not a
    /// member → Ok without change. A malformed target id is passed as <see cref="Guid.Empty"/>, which no user
    /// has, and so takes the "not a member" path.
    /// </summary>
    public async Task<MemberChangeOutcome> RemoveMemberAsync(Guid conversationId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken)
    {
        RemoveMemberResult result = await _writer.RemoveMemberAsync(conversationId, actorId, targetUserId, cancellationToken);
        switch (result.Status)
        {
            case MemberChangeStatus.Changed:
                await AnnounceMembershipAsync(new MembershipChangedEvent(conversationId, result.MembersRev, [], [targetUserId]));

                // P20 (as, bs): when ownership passed, the heir alone is told on its own connections, as a channel's heir
                // is (docs/protocol.md "Sahiplik devri"); the other members learn it from the member list.
                if (result.NewOwnerId is { } heir)
                {
                    await _events.PublishAsync(new ConversationUpdatedEvent(conversationId, ConversationUpdateScope.OneMember, 0, heir), CancellationToken.None);
                }

                return new MemberChangeOutcome(ConversationOutcomeStatus.Ok, result.MembersRev, []);

            case MemberChangeStatus.NoChange:
                return new MemberChangeOutcome(ConversationOutcomeStatus.Ok, result.MembersRev, []);

            case MemberChangeStatus.NotMember:
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.NotFound);

            case MemberChangeStatus.NotGroup:
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.BadRequest);

            case MemberChangeStatus.Forbidden:
                return MemberChangeOutcome.Failed(ConversationOutcomeStatus.Forbidden);

            default:
                throw new InvalidOperationException($"The conversation writer answered a member removal with {result.Status}.");
        }
    }

    /// <summary>
    /// M4 (T16) <c>PATCH /api/v1/conversations/{id}</c>, docs/protocol.md "Grup adı (T16)": caller not a member (or no
    /// such conversation) → NotFound; not a group → BadRequest; body over the size the server reads → BodyTooLarge;
    /// <paramref name="title"/> null (the body was not an object with a non-empty string <c>title</c>) → BadRequest;
    /// over <c>MaxGroupTitleLength</c> code points → LimitExceeded; management bucket → RateLimited; write (the same title:
    /// no change, no event; otherwise <c>ConversationUpdated</c> to every member). Any member renames; group titles are
    /// not unique.
    /// </summary>
    /// <param name="conversationId">The group.</param>
    /// <param name="actorId">The caller.</param>
    /// <param name="title">The new title, or null when the body was malformed.</param>
    /// <param name="bodyTooLarge">The body was over the size the server reads (answered after membership and type).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<GroupRenameOutcome> RenameGroupAsync(Guid conversationId, Guid actorId, string? title, bool bodyTooLarge, CancellationToken cancellationToken)
    {
        // Membership and type before the body and the bucket: a non-member learns neither the type nor anything else, and
        // spends nothing. The node's member cache answers (the conversation's type never changes); a cache that does not
        // list the caller is confirmed with a one-row read, so a member added a moment ago on another node is not
        // refused. No member list is read from SQL here: a PATCH aimed at a General channel of 50k members costs one
        // cached lookup. The write batch re-checks membership and type under the conversation row lock.
        ConversationMembership? membership = await _memberships.GetAsync(conversationId, cancellationToken);
        if (membership is null
            || (!membership.IsMember(actorId) && !await _reader.IsMemberAsync(conversationId, actorId, cancellationToken)))
        {
            return GroupRenameOutcome.Failed(ConversationOutcomeStatus.NotFound);
        }

        if (membership.Type != ConversationType.Group)
        {
            return GroupRenameOutcome.Failed(ConversationOutcomeStatus.BadRequest);
        }

        if (bodyTooLarge)
        {
            return GroupRenameOutcome.Failed(ConversationOutcomeStatus.BodyTooLarge);
        }

        if (string.IsNullOrEmpty(title))
        {
            return GroupRenameOutcome.Failed(ConversationOutcomeStatus.BadRequest);
        }

        if (CodePoints(title) > _options.MaxGroupTitleLength)
        {
            return GroupRenameOutcome.Failed(ConversationOutcomeStatus.LimitExceeded);
        }

        if (_management is not null && !_management.TryTake(actorId, out TimeSpan retryAfter))
        {
            return new GroupRenameOutcome(ConversationOutcomeStatus.RateLimited, null, retryAfter);
        }

        GroupRenameResult result = await _writer.RenameGroupAsync(conversationId, actorId, title, cancellationToken);
        switch (result.Status)
        {
            case MemberChangeStatus.Changed:
                await _events.PublishAsync(new ConversationUpdatedEvent(conversationId, ConversationUpdateScope.Members, result.MembersRev, null), CancellationToken.None);
                return new GroupRenameOutcome(ConversationOutcomeStatus.Ok, Required(result.Conversation));

            case MemberChangeStatus.NoChange:
                return new GroupRenameOutcome(ConversationOutcomeStatus.Ok, Required(result.Conversation));

            case MemberChangeStatus.NotMember:
                // Removed between the membership read and the write: in protocol order the request never reached the
                // bucket, so the token goes back.
                _management?.Refund(actorId);
                return GroupRenameOutcome.Failed(ConversationOutcomeStatus.NotFound);

            case MemberChangeStatus.NotGroup:
                _management?.Refund(actorId);
                return GroupRenameOutcome.Failed(ConversationOutcomeStatus.BadRequest);

            default:
                throw new InvalidOperationException($"The conversation writer answered a group rename with {result.Status}.");
        }
    }

    /// <summary>Length of <paramref name="text"/> in Unicode code points (an unpaired surrogate counts as one).</summary>
    internal static int CodePoints(string text)
    {
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private async Task AnnounceCreatedAsync(SyncConversationRecord created, IReadOnlyList<Guid> memberUserIds)
    {
        _memberships.Invalidate(created.Id, created.MembersRev);
        await _events.PublishAsync(new ConversationCreatedEvent(created.Id, created.Type, created.MembersRev, memberUserIds), CancellationToken.None);
    }

    private async Task AnnounceMembershipAsync(MembershipChangedEvent change)
    {
        _memberships.Invalidate(change.ConversationId, change.MembersRev);
        await _events.PublishAsync(change, CancellationToken.None);
    }

    private static List<Guid> Distinct(IEnumerable<Guid> ids, Guid? except)
    {
        var seen = new HashSet<Guid>();
        var result = new List<Guid>();
        foreach (Guid id in ids)
        {
            if (id != except && seen.Add(id))
            {
                result.Add(id);
            }
        }

        return result;
    }

    private static SyncConversationRecord Required(SyncConversationRecord? conversation) =>
        conversation ?? throw new InvalidOperationException("The conversation writer reported a conversation outcome without the conversation.");
}

/// <summary>How a conversation use case ended; maps one to one onto the HTTP answer.</summary>
public enum ConversationOutcomeStatus
{
    /// <summary><c>200</c>.</summary>
    Ok = 0,

    /// <summary><c>201</c>: a new conversation.</summary>
    Created = 1,

    /// <summary><c>200</c>: the existing DM, or the group of the same request key.</summary>
    Existing = 2,

    /// <summary><c>400 bad_request</c>.</summary>
    BadRequest = 3,

    /// <summary><c>403 forbidden</c>.</summary>
    Forbidden = 4,

    /// <summary><c>404 not_found</c>: no such conversation, not a member, unknown or inactive user.</summary>
    NotFound = 5,

    /// <summary><c>422 limit_exceeded</c>: group cap or title length.</summary>
    LimitExceeded = 6,

    /// <summary><c>429 rate_limited</c>.</summary>
    RateLimited = 7,

    /// <summary><c>413 limit_exceeded</c>: the request body is over the size the server reads.</summary>
    BodyTooLarge = 8,

    /// <summary>M4 (T16): <c>409 conflict</c>: a channel title clashes with a channel the caller sees in the team.</summary>
    Conflict = 9,
}

/// <summary>Result of a creation.</summary>
/// <param name="Status">Created, Existing or a failure.</param>
/// <param name="Conversation">The caller's sync row for Created and Existing.</param>
/// <param name="RetryAfter">For RateLimited.</param>
public sealed record CreateConversationOutcome(ConversationOutcomeStatus Status, SyncConversationRecord? Conversation, TimeSpan RetryAfter = default)
{
    internal static CreateConversationOutcome Failed(ConversationOutcomeStatus status) => new(status, null);

    internal static CreateConversationOutcome Limited(TimeSpan retryAfter) => new(ConversationOutcomeStatus.RateLimited, null, retryAfter);
}

/// <summary>Result of a group rename (M4, T16).</summary>
/// <param name="Status">Ok or a failure.</param>
/// <param name="Conversation">For Ok: the caller's sync row after the request.</param>
/// <param name="RetryAfter">For RateLimited.</param>
public sealed record GroupRenameOutcome(ConversationOutcomeStatus Status, SyncConversationRecord? Conversation, TimeSpan RetryAfter = default)
{
    internal static GroupRenameOutcome Failed(ConversationOutcomeStatus status) => new(status, null);
}

/// <summary>Result of a member change.</summary>
/// <param name="Status">Ok or a failure.</param>
/// <param name="MembersRev">For Ok: the version after the request.</param>
/// <param name="AddedUserIds">For an add: the users that became members.</param>
/// <param name="RetryAfter">For RateLimited.</param>
public sealed record MemberChangeOutcome(ConversationOutcomeStatus Status, long MembersRev, IReadOnlyList<Guid> AddedUserIds, TimeSpan RetryAfter = default)
{
    internal static MemberChangeOutcome Failed(ConversationOutcomeStatus status) => new(status, 0, []);

    internal static MemberChangeOutcome Limited(TimeSpan retryAfter) => new(ConversationOutcomeStatus.RateLimited, 0, [], retryAfter);
}
