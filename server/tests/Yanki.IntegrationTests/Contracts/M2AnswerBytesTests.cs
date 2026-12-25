using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Contracts;

/// <summary>
/// A mapping test (m3-contracts-seams): M2 data as the SQL reader returns it maps to the bytes M2 answered on
/// <c>/sync</c>, the history page and the change page, plus the one change P19 (a) allows. The expected texts were taken
/// from the M2 build (commit 8990a4b) running this same test; m3-message-data re-pinned them when its reader began to fill
/// the M3 fields: every root message gained <c>,"thread":{}</c> before its closing brace (P8), and nothing else changed.
/// The pages' <c>myReactions</c> envelope is written too: an M2 page, where no message has reactions, ends with
/// <c>,"myReactions":{}</c> (re-pinned when m3-message-data and m3-chat met on main, P19 (a)).
/// The WebSocket frames' bytes are pinned the same way by <c>Yanki.UnitTests.Contracts.ChatFramesTests</c>.
/// </summary>
/// <remarks>
/// It replaces <see cref="IConversationReader"/> with a fake that returns what the SQL reader returns for M2 data (an empty
/// thread summary on every root, an empty envelope on every page); m3-integration adds the byte check of the real SQL
/// reader over seeded M2 data.
/// </remarks>
public sealed class M2AnswerBytesTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    private static readonly Guid Caller = Guid.Parse("0190f0a1-0000-7000-8000-00000000000a");
    private static readonly Guid Peer = Guid.Parse("0190f0a1-0000-7000-8000-00000000000b");
    private static readonly Guid Group = Guid.Parse("0190f0a1-0000-7000-8000-000000000001");
    private static readonly Guid Dm = Guid.Parse("0190f0a1-0000-7000-8000-000000000002");
    private static readonly Guid Live = Guid.Parse("0190f0a1-0000-7000-8000-000000000003");
    private static readonly Guid Deleted = Guid.Parse("0190f0a1-0000-7000-8000-000000000004");
    private static readonly DateTime At = new(2026, 11, 28, 9, 0, 0, 123, DateTimeKind.Utc);

    [Fact]
    public async Task Sync_history_and_changes_answer_the_m2_bytes()
    {
        using WebApplicationFactory<Yanki.Server.Program> host = factory.WithWebHostBuilder(static builder =>
            builder.ConfigureTestServices(static services =>
            {
                ChatHostFixture.UseStore(services, new InMemoryChatStore());
                ChatHostFixture.UseHeaderSessions(services);
                services.RemoveAll<IConversationReader>();
                services.AddSingleton<IConversationReader>(new M2Reader());
            }));
        using HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{Caller:D};0");

        ChatHttpAnswer sync = await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/sync");
        ChatHttpAnswer history = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{Group:D}/messages");
        ChatHttpAnswer changes = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{Group:D}/changes?sinceRev=0");

        Assert.Equal(200, sync.Status);
        Assert.Equal(
            """{"conversations":[{"id":"0190f0a1-0000-7000-8000-000000000001","type":"group","lastSeq":"2","lastRev":"1","lastReadSeq":"1","visibleFromSeq":"1","membersRev":"3","role":"owner","title":"Ekip","lastMessageAt":"2026-11-28T09:00:00.123Z"},{"id":"0190f0a1-0000-7000-8000-000000000002","type":"dm","lastSeq":"0","lastRev":"0","lastReadSeq":"0","visibleFromSeq":"1","membersRev":"1","role":"member","dmPeerId":"0190f0a1-0000-7000-8000-00000000000b"}],"serverTime":"""
            + Quote(sync.Json.GetProperty("serverTime").GetString()!)
            // The one later addition: the line of history (docs/protocol.md, client watermark rule 6), the last member.
            + ",\"lineage\":" + Quote(sync.Json.GetProperty("lineage").GetString()!) + "}",
            sync.Body);

        Assert.Equal(200, history.Status);
        Assert.Equal(
            """{"messages":[{"id":"0190f0a1-0000-7000-8000-000000000003","conversationId":"0190f0a1-0000-7000-8000-000000000001","seq":"1","senderId":"0190f0a1-0000-7000-8000-00000000000a","clientMsgId":"0190f0a1-0000-7000-8000-200000000001","createdAt":"2026-11-28T09:00:00.123Z","body":"merhaba","metadata":"{\"k\":1}","thread":{}},{"id":"0190f0a1-0000-7000-8000-000000000004","conversationId":"0190f0a1-0000-7000-8000-000000000001","seq":"2","senderId":"0190f0a1-0000-7000-8000-00000000000b","clientMsgId":"0190f0a1-0000-7000-8000-200000000002","createdAt":"2026-11-28T09:00:00.123Z","rev":"1","deletedAt":"2026-11-28T09:00:01.123Z","thread":{}}],"rangeFrom":"1","rangeTo":"2","hasMore":false,"myReactions":{}}""",
            history.Body);

        Assert.Equal(200, changes.Status);
        Assert.Equal(
            """{"changes":[{"id":"0190f0a1-0000-7000-8000-000000000004","conversationId":"0190f0a1-0000-7000-8000-000000000001","seq":"2","senderId":"0190f0a1-0000-7000-8000-00000000000b","clientMsgId":"0190f0a1-0000-7000-8000-200000000002","createdAt":"2026-11-28T09:00:00.123Z","rev":"1","deletedAt":"2026-11-28T09:00:01.123Z","thread":{}}],"rangeFromRev":"1","rangeToRev":"1","hasMore":false,"myReactions":{}}""",
            changes.Body);
    }

    private static string Quote(string text) => "\"" + text + "\"";

    /// <summary>M2 data as the SQL reader returns it: a group with a live and a deleted root, and an empty DM.</summary>
    private sealed class M2Reader : IConversationReader
    {
        private static readonly ChatMessageRecord LiveMessage = new(
            Live, Group, 1, 0, Caller, Guid.Parse("0190f0a1-0000-7000-8000-200000000001"), "merhaba", """{"k":1}""", At, null,
            Thread: ThreadSummaryRecord.Empty);

        private static readonly ChatMessageRecord DeletedMessage = new(
            Deleted, Group, 2, 1, Peer, Guid.Parse("0190f0a1-0000-7000-8000-200000000002"), null, null, At, At.AddSeconds(1),
            Thread: ThreadSummaryRecord.Empty);

        private static readonly IReadOnlyDictionary<Guid, IReadOnlyList<string>> NoReactions = new Dictionary<Guid, IReadOnlyList<string>>();

        public Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SyncConversationRecord>>(
            [
                new SyncConversationRecord(Group, ConversationType.Group, "Ekip", null, 2, 1, 1, 1, 3, ConversationRole.Owner, At),
                new SyncConversationRecord(Dm, ConversationType.Dm, null, Peer, 0, 0, 0, 1, 1, ConversationRole.Member, null),
            ]);

        public Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<HistoryPage?>(new HistoryPage([LiveMessage, DeletedMessage], 1, 2, false, NoReactions));

        public Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<ChangesPage?>(new ChangesPage([DeletedMessage], 1, 1, false, NoReactions));

        public Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken) =>
            Task.FromResult<ConversationMembersSnapshot?>(null);

        public Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }
}
