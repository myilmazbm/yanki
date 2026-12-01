using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Data.Users;
using Yanki.Data.ValueGeneration;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// Writes a flow's seed into the schema of a <see cref="ServerFlowHost"/> (docs/protocol.md "Tohum" and "M3 ekleri"): one
/// fresh identity source and fresh users per flow, so flows sharing a database never see each other's rows; teams with
/// their members and General channel; conversations with their type, owner, title, topic, visibility, members, roles,
/// <c>visibleFromSeq</c>, mute and notify level; messages in order with body <c>"seed &lt;seq&gt;"</c>; then reactions,
/// edits, deletions, <c>lastRead</c> and the archive, in that order; <c>membersRev = 1</c>.
/// </summary>
/// <remarks>
/// Rows that no product writer can make the way a seed needs (users, teams, conversations with a chosen role, frontier or
/// read cursor) are written directly. A conversation whose messages use the message fields of "M3 ekleri" (a parent,
/// mentions, a mention of everyone, an age, reactions, edits) gets its messages, reactions, edits, deletions and read
/// cursors from the product's own batches (<see cref="IChatMessageWriter"/>, <see cref="IReadCursorWriter"/>): the
/// thread summary, the mention counters, <c>last_everyone_seq</c>, the reaction summary and the change rows are then
/// the ones the send path writes, not a second copy of its rules. Any other conversation keeps M2's direct rows, so the
/// M2 flows see the bytes they always saw. A member seeded with <c>visibleFromSeq = V</c> was added when <c>lastSeq</c>
/// was <c>V - 1</c>, so its read cursor starts there. Message ids come from the process's one UUIDv7 source either way.
/// </remarks>
internal sealed class SqlFlowSeeder : IFlowSeeder
{
    private const string HomeDomain = "corp.example";

    /// <summary>The seed is the server's state, not a request: no seeded mention of everyone is refused.</summary>
    private static readonly EveryoneMentionRule AnyoneMayMentionEveryone =
        new(int.MaxValue, new ConversationRoleRequirement(ConversationRole.Member, ConversationRole.Member, ConversationRole.Member));

    public async Task<FlowWorld> SeedAsync(FlowFixture fixture, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(services);

        var world = new FlowWorld();
        UuidV7 ids = services.GetRequiredService<UuidV7>();
        TimeProvider time = services.GetRequiredService<TimeProvider>();
        DateTime now = time.GetUtcNow().UtcDateTime;

        await using AsyncServiceScope scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();

        // Flows share the database but the user directory is one per organisation: the users of the flows before this
        // one leave it (disabled users are not found by the search), so a search sees this flow's users only.
        await db.Users
            .Where(u => u.HomeDomain == HomeDomain && u.State == UserState.Active)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.State, UserState.Disabled), cancellationToken);

        string run = Guid.NewGuid().ToString("N")[..12];
        var source = new IdentitySource
        {
            Id = SequentialGuid.Next(),
            Kind = IdentitySourceKind.Local,
            Name = "flow-" + run,
            HomeDomain = HomeDomain,
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.IdentitySources.Add(source);

        Dictionary<string, FlowSeedUser> details = fixture.Seed.UserDetails.ToDictionary(u => u.Name, StringComparer.Ordinal);
        foreach (string name in fixture.Seed.Users)
        {
            FlowSeedUser? detail = details.GetValueOrDefault(name);
            var user = new User
            {
                Id = SequentialGuid.Next(),
                IdentitySourceId = source.Id,
                HomeDomain = HomeDomain,
                UserName = $"{name}-{run}",
                DisplayName = detail?.DisplayName ?? name,

                // "M3 ekleri": the fixture's upn (default <name>@corp.example) is users.upn, which the directory searches.
                Upn = detail?.Upn ?? $"{name}@{FlowSeedUser.UpnDomain}",
                State = detail is { Active: false } ? UserState.Disabled : UserState.Active,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Users.Add(user);
            world.Users[name] = user.Id;
        }

        var teams = new Dictionary<string, Team>(StringComparer.Ordinal);
        foreach (FlowSeedTeam seed in fixture.Seed.Teams)
        {
            Guid id = SequentialGuid.Next();
            var team = new Team
            {
                Id = id,
                HomeDomain = HomeDomain,
                Slug = id.ToString("D"),
                Name = seed.Name,
                CreatedBy = world.Users[seed.Members.First(m => m.Role == "owner").User],
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Teams.Add(team);
            teams[seed.Name] = team;
            world.Teams[seed.Name] = id;
            foreach (FlowSeedTeamMember member in seed.Members)
            {
                db.TeamMembers.Add(new TeamMember
                {
                    TeamId = id,
                    UserId = world.Users[member.User],
                    Role = member.Role == "owner" ? TeamMemberRole.Owner : TeamMemberRole.Member,
                    JoinedAt = now,
                });
            }
        }

        var batched = new List<(FlowSeedConversation Seed, Conversation Row)>();
        foreach (FlowSeedConversation seed in fixture.Seed.Conversations)
        {
            Conversation row = SeedConversation(db, seed, world, teams, ids, now);
            if (UsesMessageBatches(seed))
            {
                batched.Add((seed, row));
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        // The team row and its General channel refer to each other: the link is written once both rows exist.
        foreach (FlowSeedConversation general in fixture.Seed.Conversations.Where(c => c.General))
        {
            Guid teamId = teams[general.Team!].Id;
            Guid generalId = world.Conversations[general.Name];
            await db.Teams
                .Where(t => t.Id == teamId)
                .ExecuteUpdateAsync(set => set.SetProperty(t => t.GeneralConversationId, generalId), cancellationToken);
        }

        foreach ((FlowSeedConversation seed, Conversation row) in batched)
        {
            await SeedThroughBatchesAsync(scope.ServiceProvider, db, seed, row.Id, world, ids, time, cancellationToken);
        }

        // The directory answers from a per-node index that checks SQL every few seconds (P20 v).
        services.GetRequiredService<SqlUserDirectory>().Invalidate();
        return world;
    }

    /// <summary>Whether the conversation's messages use a message field of "M3 ekleri".</summary>
    private static bool UsesMessageBatches(FlowSeedConversation seed) =>
        seed.Reactions.Count > 0 || seed.Edits.Count > 0
        || seed.Messages.Any(m => m.Parent is not null || m.Mentions.Count > 0 || m.Everyone || m.AgeSeconds is not null);

    private static Conversation SeedConversation(
        YankiDbContext db, FlowSeedConversation seed, FlowWorld world, Dictionary<string, Team> teams, UuidV7 ids, DateTime now)
    {
        Team? team = seed.Team is null ? null : teams[seed.Team];
        var conversation = new Conversation
        {
            Id = SequentialGuid.Next(),
            Type = seed.Type switch
            {
                "dm" => ConversationType.Dm,
                "group" => ConversationType.Group,
                _ => ConversationType.Channel,
            },
            HomeDomain = HomeDomain,

            // A General channel carries the team's name (docs/protocol.md "Takımlar ve kanallar").
            Title = seed.Type == "dm" ? null : seed.General ? team!.Name : seed.Title,
            Topic = seed.Topic,
            TeamId = team?.Id,
            Visibility = team is null ? null : seed.Visibility == "private" ? ChannelVisibility.Private : ChannelVisibility.Public,
            MembersRev = 1,
            CreatedBy = seed.Owner is null ? null : world.Users[seed.Owner],
            CreatedAt = now,
            UpdatedAt = now,
        };

        // M3 rows know their member count (P9); M2's rows leave it to the first write that needs it.
        if (seed.UsesM3Fields)
        {
            conversation.MemberCount = seed.Members.Count;
        }


        db.Conversations.Add(conversation);
        world.Conversations[seed.Name] = conversation.Id;

        if (conversation.Type == ConversationType.Dm)
        {
            (Guid a, Guid b) = DmPair.Order(world.Users[seed.Members[0].User], world.Users[seed.Members[1].User]);
            db.DmPairs.Add(new DmPair { ConversationId = conversation.Id, UserA = a, UserB = b, CreatedAt = now });
        }

        var members = new Dictionary<string, ConversationMember>(StringComparer.Ordinal);
        foreach (FlowSeedMember member in seed.Members)
        {
            var row = new ConversationMember
            {
                ConversationId = conversation.Id,
                UserId = world.Users[member.User],
                Role = (member.Role ?? (member.User == seed.Owner ? "owner" : "member")) switch
                {
                    "owner" => ConversationRole.Owner,
                    "admin" => ConversationRole.Admin,
                    _ => ConversationRole.Member,
                },
                VisibleFromSeq = member.VisibleFromSeq ?? 1,

                // A member added at lastSeq = V - 1 starts reading there (docs/protocol.md, K7).
                LastReadSeq = (member.VisibleFromSeq ?? 1) - 1,
                Muted = member.Muted,
                NotifyLevel = member.NotifyLevel switch
                {
                    "mentions" => NotifyLevel.Mentions,
                    "none" => NotifyLevel.None,
                    _ => NotifyLevel.All,
                },
                JoinedAt = now,
            };
            members[member.User] = row;
            db.ConversationMembers.Add(row);
        }

        if (UsesMessageBatches(seed))
        {
            // Messages, changes, cursors and the archive go through the product's batches after the rows exist.
            return conversation;
        }

        var messages = new List<Message>();
        foreach (FlowSeedMessages batch in seed.Messages)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                long seq = conversation.LastSeq + 1;
                Guid id = ids.Next();
                DateTime at = UuidV7.TimeOf(id).UtcDateTime;
                var message = new Message
                {
                    ConversationId = conversation.Id,
                    Seq = seq,
                    Id = id,
                    SenderId = world.Users[batch.Sender],
                    Kind = MessageKind.Text,
                    Body = $"seed {seq.ToString(CultureInfo.InvariantCulture)}",
                    ClientMsgId = ids.Next(),
                    CreatedAt = at,
                };
                messages.Add(message);
                db.Messages.Add(message);
                world.Messages[(seed.Name, seq)] = id;
                conversation.LastSeq = seq;
                conversation.LastMessageAt = at;

                // A send advances its sender's read cursor.
                ConversationMember sender = members[batch.Sender];
                sender.LastReadSeq = Math.Max(sender.LastReadSeq, seq);
            }
        }

        foreach (long seq in seed.Deleted)
        {
            Message message = messages[(int)(seq - 1)];
            conversation.LastRev++;
            message.Rev = conversation.LastRev;
            message.Body = null;
            message.DeletedAt = now;
        }

        foreach ((string user, long seq) in seed.LastRead)
        {
            ConversationMember member = members[user];
            member.LastReadSeq = Math.Max(member.LastReadSeq, Math.Min(seq, conversation.LastSeq));
        }

        conversation.Archived = seed.Archived;
        return conversation;
    }

    /// <summary>
    /// The seed order of "M3 ekleri" (<c>messages → reactions → edits → deleted → lastRead → archived</c>), each step
    /// through the batch the product runs for it.
    /// </summary>
    private static async Task SeedThroughBatchesAsync(
        IServiceProvider services,
        YankiDbContext db,
        FlowSeedConversation seed,
        Guid conversationId,
        FlowWorld world,
        UuidV7 ids,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var writer = services.GetRequiredService<IChatMessageWriter>();
        var cursors = services.GetRequiredService<IReadCursorWriter>();
        var stored = new List<ChatMessageRecord>();
        foreach (FlowSeedMessages batch in seed.Messages)
        {
            for (int i = 0; i < batch.Count; i++)
            {
                long seq = stored.Count + 1;
                MessageMentions? mentions = batch.Mentions.Count > 0 || batch.Everyone
                    ? new MessageMentions([.. batch.Mentions.Select(m => world.Users[m])], batch.Everyone)
                    : null;
                AppendResult appended = await writer.AppendAsync(
                    new ChatAppendRequest(
                        conversationId,
                        world.Users[batch.Sender],
                        ids.Next(),
                        $"seed {seq.ToString(CultureInfo.InvariantCulture)}",
                        Metadata: null,
                        ParentId: batch.Parent is { } parent ? stored[(int)parent - 1].Id : null,
                        Mentions: mentions,
                        Everyone: batch.Everyone ? AnyoneMayMentionEveryone : null),
                    cancellationToken);
                ChatMessageRecord message = Require(appended.Status == AppendStatus.Appended, appended.Message, seed, $"send of seq {seq}: {appended.Status}");
                Require(message.Seq == seq, message, seed, $"the send took seq {message.Seq} instead of {seq}");
                stored.Add(message);
                world.Messages[(seed.Name, seq)] = message.Id;

                if (batch.AgeSeconds is { } age)
                {
                    DateTime createdAt = time.GetUtcNow().UtcDateTime.AddSeconds(-age);
                    await db.Messages
                        .Where(m => m.ConversationId == conversationId && m.Seq == seq)
                        .ExecuteUpdateAsync(set => set.SetProperty(m => m.CreatedAt, createdAt), cancellationToken);
                }
            }
        }

        foreach (FlowSeedReaction reaction in seed.Reactions)
        {
            MessageWriteResult result = await writer.ReactAsync(
                new ReactionWriteRequest(
                    conversationId,
                    stored[(int)reaction.Seq - 1].Id,
                    world.Users[reaction.User],
                    reaction.Emoji,
                    Add: true,
                    MaxReactionsPerMessage: 20,
                    MaxTextUnits: int.MaxValue,
                    time.GetUtcNow().UtcDateTime),
                cancellationToken);
            Require(result.Status == MessageWriteStatus.Written, result.Message, seed, $"reaction on seq {reaction.Seq}: {result.Status}");
        }

        foreach (FlowSeedEdit edit in seed.Edits)
        {
            // The sender's edit; the mention list stays as sent.
            ChatMessageRecord message = stored[(int)edit.Seq - 1];
            FlowSeedMessages batch = BatchOf(seed, edit.Seq);
            MessageWriteResult result = await writer.EditAsync(
                new MessageEditRequest(
                    conversationId,
                    message.Id,
                    message.SenderId,
                    edit.Body,
                    message.Mentions,
                    time.GetUtcNow().UtcDateTime,
                    EditWindowSeconds: 0,
                    AnyoneMayMentionEveryone,
                    MaxTextUnits: int.MaxValue),
                cancellationToken);
            Require(result.Status == MessageWriteStatus.Written, result.Message, seed, $"edit of seq {edit.Seq} by {batch.Sender}: {result.Status}");
        }

        foreach (long seq in seed.Deleted)
        {
            ChatMessageRecord message = stored[(int)seq - 1];
            DeleteResult result = await writer.DeleteAsync(conversationId, message.Id, message.SenderId, cancellationToken);
            Require(result.Status == DeleteStatus.Deleted, result.Message, seed, $"delete of seq {seq}: {result.Status}");
        }

        foreach ((string user, long seq) in seed.LastRead)
        {
            MarkReadResult result = await cursors.MarkReadAsync(conversationId, world.Users[user], seq, cancellationToken);
            Require(result.Status != MarkReadStatus.NotMember, result, seed, $"lastRead of {user}: not a member");
        }

        if (seed.Archived)
        {
            await db.Conversations
                .Where(c => c.Id == conversationId)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.Archived, true), cancellationToken);
        }
    }

    private static FlowSeedMessages BatchOf(FlowSeedConversation seed, long seq)
    {
        long end = 0;
        foreach (FlowSeedMessages batch in seed.Messages)
        {
            end += batch.Count;
            if (seq <= end)
            {
                return batch;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(seq));
    }

    private static T Require<T>(bool condition, T? value, FlowSeedConversation seed, string what)
        where T : class =>
        condition && value is not null ? value : throw new InvalidOperationException($"seed of \"{seed.Name}\": {what}");
}
