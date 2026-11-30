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
/// What M2 serves does not change by a byte (m3-contracts-seams): for M2 data, <c>/sync</c>, the history page and the
/// change page answer exactly the bytes M2 answered. The M3 fields of the records and DTOs are absent at their
/// defaults. The expected texts were taken from the M2 build (commit 8990a4b) running this same test, which compiles
/// against both builds because it uses only M2 members. The WebSocket frames' bytes are pinned the same way by
/// <c>Yanki.UnitTests.Contracts.ChatFramesTests</c>.
/// </summary>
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
            + Quote(sync.Json.GetProperty("serverTime").GetString()!) + "}",
            sync.Body);

        Assert.Equal(200, history.Status);
        Assert.Equal(
            """{"messages":[{"id":"0190f0a1-0000-7000-8000-000000000003","conversationId":"0190f0a1-0000-7000-8000-000000000001","seq":"1","senderId":"0190f0a1-0000-7000-8000-00000000000a","clientMsgId":"0190f0a1-0000-7000-8000-200000000001","createdAt":"2026-11-28T09:00:00.123Z","body":"merhaba","metadata":"{\"k\":1}"},{"id":"0190f0a1-0000-7000-8000-000000000004","conversationId":"0190f0a1-0000-7000-8000-000000000001","seq":"2","senderId":"0190f0a1-0000-7000-8000-00000000000b","clientMsgId":"0190f0a1-0000-7000-8000-200000000002","createdAt":"2026-11-28T09:00:00.123Z","rev":"1","deletedAt":"2026-11-28T09:00:01.123Z"}],"rangeFrom":"1","rangeTo":"2","hasMore":false}""",
            history.Body);

        Assert.Equal(200, changes.Status);
        Assert.Equal(
            """{"changes":[{"id":"0190f0a1-0000-7000-8000-000000000004","conversationId":"0190f0a1-0000-7000-8000-000000000001","seq":"2","senderId":"0190f0a1-0000-7000-8000-00000000000b","clientMsgId":"0190f0a1-0000-7000-8000-200000000002","createdAt":"2026-11-28T09:00:00.123Z","rev":"1","deletedAt":"2026-11-28T09:00:01.123Z"}],"rangeFromRev":"1","rangeToRev":"1","hasMore":false}""",
            changes.Body);
    }

    private static string Quote(string text) => "\"" + text + "\"";

    /// <summary>M2 data: a group with a live and a deleted message, and an empty DM.</summary>
    private sealed class M2Reader : IConversationReader
    {
        private static readonly ChatMessageRecord LiveMessage = new(
            Live, Group, 1, 0, Caller, Guid.Parse("0190f0a1-0000-7000-8000-200000000001"), "merhaba", """{"k":1}""", At, null);

        private static readonly ChatMessageRecord DeletedMessage = new(
            Deleted, Group, 2, 1, Peer, Guid.Parse("0190f0a1-0000-7000-8000-200000000002"), null, null, At, At.AddSeconds(1));

        public Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SyncConversationRecord>>(
            [
                new SyncConversationRecord(Group, ConversationType.Group, "Ekip", null, 2, 1, 1, 1, 3, ConversationRole.Owner, At),
                new SyncConversationRecord(Dm, ConversationType.Dm, null, Peer, 0, 0, 0, 1, 1, ConversationRole.Member, null),
            ]);

        public Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<HistoryPage?>(new HistoryPage([LiveMessage, DeletedMessage], 1, 2, false));

        public Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<ChangesPage?>(new ChangesPage([DeletedMessage], 1, 1, false));

        public Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken) =>
            Task.FromResult<ConversationMembersSnapshot?>(null);

        public Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }
}
