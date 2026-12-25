using System.Collections.Concurrent;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Ids;

namespace Yanki.IntegrationTests.Chat;

/// <summary>
/// The data layer and the hub seams of the chat module as one in-memory model, written from the frozen
/// contracts (the real ones are Yanki.Data and the hub; they meet in the M2 flows and Integration/ tests). One lock;
/// every read applies membership and visibility the way the contracts say the statements do. Published
/// events are recorded.
/// </summary>
internal sealed class InMemoryChatStore :
    IConversationReader,
    IConversationWriter,
    IChatMessageWriter,
    IReadCursorWriter,
    IConversationMembership,
    IChatEventSink
{
    private readonly Lock _lock = new();
    private readonly HashSet<Guid> _activeUsers = [];
    private readonly Dictionary<Guid, Conversation> _conversations = [];
    private readonly Dictionary<(Guid, Guid), Guid> _dmPairs = [];
    private readonly Dictionary<(Guid Creator, Guid RequestId), Guid> _groupKeys = [];
    private readonly Dictionary<(Guid Sender, Guid ClientMsgId), (Guid ConversationId, long Seq)> _clientMsgIds = [];
    private DateTime _clock = new(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc);

    public ConcurrentQueue<ChatEvent> Events { get; } = new();

    public ConcurrentQueue<(Guid ConversationId, long MembersRev)> Invalidations { get; } = new();

    /// <summary>When set, every data call throws <see cref="DataUnavailableException"/>.</summary>
    public bool Unavailable { get; set; }

    public Guid AddUser(bool active = true)
    {
        Guid id = UuidV7.Shared.Next();
        if (active)
        {
            lock (_lock)
            {
                _activeUsers.Add(id);
            }
        }

        return id;
    }

    /// <summary>Seeds a conversation; the first member of a group is the owner. <c>membersRev</c> is 1.</summary>
    public Guid AddConversation(ConversationType type, string? title, params Guid[] members)
    {
        Guid id = UuidV7.Shared.Next();
        lock (_lock)
        {
            var conversation = new Conversation(id, type, title) { MembersRev = 1 };
            for (int i = 0; i < members.Length; i++)
            {
                conversation.Members[members[i]] = new Member(
                    type == ConversationType.Group && i == 0 ? ConversationRole.Owner : ConversationRole.Member,
                    VisibleFromSeq: 1,
                    LastReadSeq: 0,
                    JoinedAt: Tick());
            }

            _conversations[id] = conversation;
            if (type == ConversationType.Dm)
            {
                _dmPairs[Pair(members[0], members[1])] = id;
            }
        }

        return id;
    }

    public void SetVisibleFrom(Guid conversationId, Guid userId, long visibleFromSeq)
    {
        lock (_lock)
        {
            Member member = _conversations[conversationId].Members[userId];
            _conversations[conversationId].Members[userId] = member with { VisibleFromSeq = visibleFromSeq };
        }
    }

    // ---- IConversationReader ----

    public Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            IReadOnlyList<SyncConversationRecord> rows = _conversations.Values
                .Where(c => c.Members.ContainsKey(userId))
                .Select(c => SyncRow(c, userId))
                .ToList();
            return Task.FromResult(rows);
        }
    }

    public Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(conversationId, userId, out Conversation? c, out Member? member))
            {
                return Task.FromResult<HistoryPage?>(null);
            }

            long v = member.VisibleFromSeq;
            List<ChatMessageRecord> visible = c.Messages.Where(m => m.Seq >= v).ToList();
            List<ChatMessageRecord> page;
            long from;
            long to;
            bool hasMore;
            if (query.Direction == HistoryDirection.After)
            {
                long lower = Math.Max(query.Cursor, v - 1);
                List<ChatMessageRecord> above = visible.Where(m => m.Seq > lower).ToList();
                page = above.Take(query.Limit).ToList();
                hasMore = above.Count > page.Count;
                from = Math.Max(query.Cursor + 1, v);
                to = hasMore ? page[^1].Seq : c.LastSeq;
            }
            else
            {
                long upper = query.Direction == HistoryDirection.Before ? query.Cursor - 1 : c.LastSeq;
                List<ChatMessageRecord> below = visible.Where(m => m.Seq <= upper).ToList();
                page = below.Skip(Math.Max(0, below.Count - query.Limit)).ToList();
                hasMore = below.Count > page.Count;
                to = Math.Min(upper, c.LastSeq);
                from = hasMore ? page[0].Seq : v;
            }

            return Task.FromResult<HistoryPage?>(new HistoryPage(page, from, to, hasMore));
        }
    }

    public Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(conversationId, userId, out Conversation? c, out Member? member))
            {
                return Task.FromResult<ChangesPage?>(null);
            }

            List<ChatMessageRecord> changed = c.Messages
                .Where(m => m.Rev > sinceRev && m.Seq >= member.VisibleFromSeq)
                .OrderBy(m => m.Rev)
                .ToList();
            List<ChatMessageRecord> page = changed.Take(limit).ToList();
            bool hasMore = changed.Count > page.Count;
            return Task.FromResult<ChangesPage?>(new ChangesPage(page, sinceRev + 1, hasMore ? page[^1].Rev : c.LastRev, hasMore));
        }
    }

    public Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            return Task.FromResult(_conversations.TryGetValue(conversationId, out Conversation? c) ? Snapshot(c) : null);
        }
    }

    public Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            return Task.FromResult(TryMember(conversationId, userId, out _, out _));
        }
    }

    // ---- IConversationWriter ----

    public Task<DmLookup> FindDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!_activeUsers.Contains(peerId))
            {
                return Task.FromResult(new DmLookup(LookupStatus.Unavailable, null));
            }

            return Task.FromResult(_dmPairs.TryGetValue(Pair(userId, peerId), out Guid id)
                ? new DmLookup(LookupStatus.Exists, SyncRow(_conversations[id], userId))
                : new DmLookup(LookupStatus.NotFound, null));
        }
    }

    public Task<DmCreateResult> CreateDmAsync(Guid userId, Guid peerId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!_activeUsers.Contains(peerId))
            {
                return Task.FromResult(new DmCreateResult(CreateStatus.UnknownUser, null, []));
            }

            if (_dmPairs.TryGetValue(Pair(userId, peerId), out Guid existing))
            {
                return Task.FromResult(new DmCreateResult(CreateStatus.Existing, SyncRow(_conversations[existing], userId), []));
            }

            var c = new Conversation(UuidV7.Shared.Next(), ConversationType.Dm, null) { MembersRev = 1 };
            c.Members[userId] = new Member(ConversationRole.Member, 1, 0, Tick());
            c.Members[peerId] = new Member(ConversationRole.Member, 1, 0, Tick());
            _conversations[c.Id] = c;
            _dmPairs[Pair(userId, peerId)] = c.Id;
            return Task.FromResult(new DmCreateResult(CreateStatus.Created, SyncRow(c, userId), [userId, peerId]));
        }
    }

    public Task<GroupLookup> FindGroupAsync(Guid creatorId, Guid requestId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!_groupKeys.TryGetValue((creatorId, requestId), out Guid id))
            {
                return Task.FromResult(new GroupLookup(LookupStatus.NotFound, null));
            }

            Conversation c = _conversations[id];
            return Task.FromResult(c.Members.ContainsKey(creatorId)
                ? new GroupLookup(LookupStatus.Exists, SyncRow(c, creatorId))
                : new GroupLookup(LookupStatus.Unavailable, null));
        }
    }

    public Task<GroupCreateResult> CreateGroupAsync(GroupCreateRequest request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (_groupKeys.TryGetValue((request.CreatorId, request.RequestId), out Guid existing))
            {
                Conversation e = _conversations[existing];
                return Task.FromResult(e.Members.ContainsKey(request.CreatorId)
                    ? new GroupCreateResult(CreateStatus.Existing, SyncRow(e, request.CreatorId), [])
                    : new GroupCreateResult(CreateStatus.CreatorNotMember, null, []));
            }

            if (request.MemberUserIds.Any(u => !_activeUsers.Contains(u)))
            {
                return Task.FromResult(new GroupCreateResult(CreateStatus.UnknownUser, null, []));
            }

            var c = new Conversation(UuidV7.Shared.Next(), ConversationType.Group, request.Title) { MembersRev = 1 };
            c.Members[request.CreatorId] = new Member(ConversationRole.Owner, 1, 0, Tick());
            foreach (Guid member in request.MemberUserIds)
            {
                c.Members[member] = new Member(ConversationRole.Member, 1, 0, Tick());
            }

            _conversations[c.Id] = c;
            _groupKeys[(request.CreatorId, request.RequestId)] = c.Id;
            return Task.FromResult(new GroupCreateResult(CreateStatus.Created, SyncRow(c, request.CreatorId), [request.CreatorId, .. request.MemberUserIds]));
        }
    }

    public Task<AddMembersResult> AddMembersAsync(
        Guid conversationId,
        Guid actorId,
        IReadOnlyCollection<Guid> userIds,
        bool includeHistory,
        int maxMembers,
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(conversationId, actorId, out Conversation? c, out Member? actor))
            {
                return Task.FromResult(new AddMembersResult(MemberChangeStatus.NotMember, 0, []));
            }

            if (c.Type != ConversationType.Group)
            {
                return Task.FromResult(new AddMembersResult(MemberChangeStatus.NotGroup, 0, []));
            }

            if (userIds.Any(u => !_activeUsers.Contains(u)))
            {
                return Task.FromResult(new AddMembersResult(MemberChangeStatus.UnknownUser, 0, []));
            }

            List<Guid> added = userIds.Where(u => !c.Members.ContainsKey(u)).ToList();
            if (c.Members.Count + added.Count > maxMembers)
            {
                return Task.FromResult(new AddMembersResult(MemberChangeStatus.LimitExceeded, 0, []));
            }

            if (added.Count == 0)
            {
                return Task.FromResult(new AddMembersResult(MemberChangeStatus.NoChange, c.MembersRev, []));
            }

            foreach (Guid user in added)
            {
                c.Members[user] = new Member(ConversationRole.Member, includeHistory ? actor.VisibleFromSeq : c.LastSeq + 1, c.LastSeq, Tick());
            }

            c.MembersRev++;
            return Task.FromResult(new AddMembersResult(MemberChangeStatus.Changed, c.MembersRev, added));
        }
    }

    public Task<RemoveMemberResult> RemoveMemberAsync(Guid conversationId, Guid actorId, Guid targetUserId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(conversationId, actorId, out Conversation? c, out Member? actor))
            {
                return Task.FromResult(new RemoveMemberResult(MemberChangeStatus.NotMember, 0, null));
            }

            if (c.Type != ConversationType.Group)
            {
                return Task.FromResult(new RemoveMemberResult(MemberChangeStatus.NotGroup, 0, null));
            }

            if (targetUserId != actorId && actor.Role != ConversationRole.Owner)
            {
                return Task.FromResult(new RemoveMemberResult(MemberChangeStatus.Forbidden, 0, null));
            }

            if (!c.Members.Remove(targetUserId, out Member? removed))
            {
                return Task.FromResult(new RemoveMemberResult(MemberChangeStatus.NoChange, c.MembersRev, null));
            }

            Guid? newOwner = null;
            if (removed.Role == ConversationRole.Owner && c.Members.Count > 0)
            {
                KeyValuePair<Guid, Member> heir = c.Members
                    .OrderBy(m => m.Value.JoinedAt)
                    .ThenBy(m => m.Key.ToString("D"), StringComparer.Ordinal)
                    .First();
                c.Members[heir.Key] = heir.Value with { Role = ConversationRole.Owner };
                newOwner = heir.Key;
            }

            c.MembersRev++;
            return Task.FromResult(new RemoveMemberResult(MemberChangeStatus.Changed, c.MembersRev, newOwner));
        }
    }

    // ---- IChatMessageWriter ----

    public Task<AppendResult> AppendAsync(ChatAppendRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Append(request, write: true));

    public Task<AppendResult> ClassifyAppendAsync(ChatAppendRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Append(request, write: false));

    public Task<DeleteResult> DeleteAsync(Guid conversationId, Guid messageId, Guid actorId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(conversationId, actorId, out Conversation? c, out Member? member))
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.NotMember, null, 0));
            }

            int index = c.Messages.FindIndex(m => m.Id == messageId);
            if (index < 0 || c.Messages[index].Seq < member.VisibleFromSeq)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.MessageNotFound, null, 0));
            }

            ChatMessageRecord message = c.Messages[index];
            if (message.SenderId != actorId)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.NotSender, null, 0));
            }

            if (message.IsDeleted)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.AlreadyDeleted, message, 0));
            }

            c.LastRev++;
            ChatMessageRecord deleted = message with { Rev = c.LastRev, Body = null, Metadata = null, DeletedAt = Tick() };
            c.Messages[index] = deleted;
            return Task.FromResult(new DeleteResult(DeleteStatus.Deleted, deleted, c.MembersRev));
        }
    }

    /// <summary>
    /// M3 ("Silme (M3)"): the M2 delete plus the moderator rule of the request (the stored role against the entry of the
    /// conversation's type; this store knows no teams and no archive) and the K5 option for non-moderators.
    /// </summary>
    public Task<DeleteResult> DeleteAsync(MessageDeleteRequest request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(request.ConversationId, request.ActorId, out Conversation? c, out Member? member))
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.NotMember, null, 0));
            }

            int index = c.Messages.FindIndex(m => m.Id == request.MessageId);
            if (index < 0 || c.Messages[index].Seq < member.VisibleFromSeq)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.MessageNotFound, null, 0));
            }

            ChatMessageRecord message = c.Messages[index];
            bool moderator = request.Moderator.For(c.Type) is { } least && member.Role >= least;
            if (message.SenderId != request.ActorId && !moderator)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.NotSender, null, 0));
            }

            if (message.SenderId == request.ActorId && !request.AllowOwn && !moderator)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.OwnDeletionDisabled, null, 0));
            }

            if (message.IsDeleted)
            {
                return Task.FromResult(new DeleteResult(DeleteStatus.AlreadyDeleted, message, 0));
            }

            c.LastRev++;
            ChatMessageRecord deleted = message with
            {
                Rev = c.LastRev,
                Body = null,
                Metadata = null,
                DeletedAt = Tick(),
                DeletedByModerator = message.SenderId != request.ActorId,
            };
            c.Messages[index] = deleted;
            return Task.FromResult(new DeleteResult(DeleteStatus.Deleted, deleted, c.MembersRev));
        }
    }

    // ---- IReadCursorWriter ----

    public Task<MarkReadResult> MarkReadAsync(Guid conversationId, Guid userId, long seq, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (!TryMember(conversationId, userId, out Conversation? c, out Member? member))
            {
                return Task.FromResult(new MarkReadResult(MarkReadStatus.NotMember, 0));
            }

            long target = Math.Min(seq, c.LastSeq);
            if (target <= member.LastReadSeq)
            {
                return Task.FromResult(new MarkReadResult(MarkReadStatus.Unchanged, member.LastReadSeq));
            }

            c.Members[userId] = member with { LastReadSeq = target };
            return Task.FromResult(new MarkReadResult(MarkReadStatus.Advanced, target));
        }
    }

    // ---- IConversationMembership (always fresh) ----

    public ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            return ValueTask.FromResult(_conversations.TryGetValue(conversationId, out Conversation? c)
                ? new ConversationMembership(Snapshot(c), DateTimeOffset.UtcNow)
                : null);
        }
    }

    public ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken) =>
        GetAsync(conversationId, cancellationToken);

    public ConversationMembership? TryGetCached(Guid conversationId)
    {
        lock (_lock)
        {
            return _conversations.TryGetValue(conversationId, out Conversation? c)
                ? new ConversationMembership(Snapshot(c), DateTimeOffset.UtcNow)
                : null;
        }
    }

    public void Invalidate(Guid conversationId, long membersRev) => Invalidations.Enqueue((conversationId, membersRev));

    // ---- IChatEventSink ----

    public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken)
    {
        Events.Enqueue(chatEvent);
        return ValueTask.CompletedTask;
    }

    private AppendResult Append(ChatAppendRequest request, bool write)
    {
        lock (_lock)
        {
            ThrowIfUnavailable();
            if (_clientMsgIds.TryGetValue((request.SenderId, request.ClientMsgId), out (Guid ConversationId, long Seq) stored))
            {
                if (stored.ConversationId != request.ConversationId)
                {
                    return new AppendResult(AppendStatus.Conflict, null, 0, false);
                }

                Conversation sc = _conversations[stored.ConversationId];
                return new AppendResult(AppendStatus.Duplicate, sc.Messages[(int)stored.Seq - 1], sc.MembersRev, sc.Members.ContainsKey(request.SenderId));
            }

            if (!TryMember(request.ConversationId, request.SenderId, out Conversation? c, out Member? sender))
            {
                return new AppendResult(AppendStatus.NotMember, null, 0, false);
            }

            if (!write)
            {
                return new AppendResult(AppendStatus.WouldAppend, null, 0, true);
            }

            c.LastSeq++;
            var message = new ChatMessageRecord(
                UuidV7.Shared.Next(), c.Id, c.LastSeq, 0, request.SenderId, request.ClientMsgId, request.Body, request.Metadata, Tick(), null);
            c.Messages.Add(message);
            c.Members[request.SenderId] = sender with { LastReadSeq = c.LastSeq };
            _clientMsgIds[(request.SenderId, request.ClientMsgId)] = (c.Id, c.LastSeq);
            return new AppendResult(AppendStatus.Appended, message, c.MembersRev, true);
        }
    }

    private bool TryMember(
        Guid conversationId,
        Guid userId,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Conversation? conversation,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Member? member)
    {
        member = null;
        return _conversations.TryGetValue(conversationId, out conversation) && conversation.Members.TryGetValue(userId, out member);
    }

    private static SyncConversationRecord SyncRow(Conversation c, Guid userId)
    {
        Member m = c.Members[userId];
        return new SyncConversationRecord(
            c.Id,
            c.Type,
            c.Type == ConversationType.Dm ? null : c.Title,
            c.Type == ConversationType.Dm ? c.Members.Keys.Single(k => k != userId) : null,
            c.LastSeq,
            c.LastRev,
            m.LastReadSeq,
            m.VisibleFromSeq,
            c.MembersRev,
            m.Role,
            c.Messages.Count > 0 ? c.Messages[^1].CreatedAt : null);
    }

    private static ConversationMembersSnapshot Snapshot(Conversation c) => new(
        c.Id,
        c.Type,
        c.MembersRev,
        c.Members.Select(m => new MemberRecord(m.Key, m.Value.Role, m.Value.VisibleFromSeq, m.Value.JoinedAt)).ToList());

    private static (Guid, Guid) Pair(Guid a, Guid b) => a.CompareTo(b) < 0 ? (a, b) : (b, a);

    private DateTime Tick() => _clock = _clock.AddSeconds(1);

    private void ThrowIfUnavailable()
    {
        if (Unavailable)
        {
            throw new DataUnavailableException();
        }
    }

    private sealed class Conversation(Guid id, ConversationType type, string? title)
    {
        public Guid Id { get; } = id;

        public ConversationType Type { get; } = type;

        public string? Title { get; } = title;

        public long LastSeq { get; set; }

        public long LastRev { get; set; }

        public long MembersRev { get; set; }

        public Dictionary<Guid, Member> Members { get; } = [];

        public List<ChatMessageRecord> Messages { get; } = [];
    }

    private sealed record Member(ConversationRole Role, long VisibleFromSeq, long LastReadSeq, DateTime JoinedAt);
}
