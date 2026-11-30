using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Data.ValueGeneration;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// Writes a flow's seed into the M2 schema of a <see cref="ServerFlowHost"/> (docs/protocol.md "Tohum"): one fresh
/// identity source and fresh users per flow, so flows sharing a database never see each other's rows; conversations
/// with their type, owner, title, members, roles and <c>visibleFromSeq</c>; messages in order with body
/// <c>"seed &lt;seq&gt;"</c>, each advancing its sender's read cursor; deletions in the listed order, each taking
/// the next <c>rev</c>; <c>lastRead</c> with MarkRead semantics; <c>membersRev = 1</c>.
/// </summary>
/// <remarks>
/// The rows are written directly rather than through the chat writers: those cannot create a channel or set a
/// role, a visibility frontier or a read cursor the way a seed needs. A member seeded with
/// <c>visibleFromSeq = V</c> was added when <c>lastSeq</c> was <c>V - 1</c>, so its read cursor starts there.
/// Message ids come from the process's one UUIDv7 source, so they rise with seq like ids the send path makes.
/// </remarks>
internal sealed class SqlFlowSeeder : IFlowSeeder
{
    private const string HomeDomain = "corp.example";

    public async Task<FlowWorld> SeedAsync(FlowFixture fixture, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(services);

        // The seed fields of "M3 ekleri" (teams, threads, mentions, reactions, edits, channel settings, user details)
        // need the M3 schema; m3-integration seeds them.
        if (fixture.Seed.Teams.Count > 0
            || fixture.Seed.UserDetails.Any(u => !u.HasDefaults)
            || fixture.Seed.Conversations.Any(c => c.UsesM3Fields))
        {
            throw new NotSupportedException($"{fixture.Name}: the seed uses fields of \"M3 ekleri\"; seeding them waits for m3-integration.");
        }

        var world = new FlowWorld();
        UuidV7 ids = services.GetRequiredService<UuidV7>();
        DateTime now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

        await using AsyncServiceScope scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YankiDbContext>();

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

        foreach (string name in fixture.Seed.Users)
        {
            var user = new User
            {
                Id = SequentialGuid.Next(),
                IdentitySourceId = source.Id,
                HomeDomain = HomeDomain,
                UserName = $"{name}-{run}",
                DisplayName = name,
                State = UserState.Active,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Users.Add(user);
            world.Users[name] = user.Id;
        }

        foreach (FlowSeedConversation seed in fixture.Seed.Conversations)
        {
            SeedConversation(db, seed, world, ids, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        return world;
    }

    private static void SeedConversation(YankiDbContext db, FlowSeedConversation seed, FlowWorld world, UuidV7 ids, DateTime now)
    {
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
            Title = seed.Type == "dm" ? null : seed.Title,
            MembersRev = 1,
            CreatedBy = seed.Owner is null ? null : world.Users[seed.Owner],
            CreatedAt = now,
            UpdatedAt = now,
        };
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
                JoinedAt = now,
            };
            members[member.User] = row;
            db.ConversationMembers.Add(row);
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
                    Body = $"seed {seq.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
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
    }
}
