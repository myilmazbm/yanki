using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// Exit criterion §1.3 item 5, the mention path (docs/m3-plan.md P22 item 5), on a real node: a mentioned user who is not
/// a member gets no counter, no <c>/sync</c> row and no delivery; a member added without history after mentions of them
/// and after an <c>@everyone</c> (one never a member, one removed while their mention was unread) counts nothing below
/// the visibility bound (K7) and shows no everyone mark for it, on every surface that reports them: the
/// <c>/sync</c> row and the counter it serves. A mention exactly at the bound counts. The activity list has no server
/// surface (docs/m3-plan.md §1.2: derived by the client from the messages it holds).
/// </summary>
public sealed class MentionVisibilitySeamTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    [RequiresSqlServerFact]
    public async Task Mentions_of_non_members_and_below_the_bound_count_nothing_and_reach_no_one()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(5, "mention-k7-", ct);
        (Guid owner, Guid member, Guid outsider, Guid late, Guid returning) = (users[0], users[1], users[2], users[3], users[4]);

        await using SeamCluster cluster = await SeamCluster.StartAsync(fixture.ConnectionString, 1);
        string ownerToken = await cluster.IssueTokenAsync(owner, ct);
        string outsiderToken = await cluster.IssueTokenAsync(outsider, ct);
        string lateToken = await cluster.IssueTokenAsync(late, ct);
        string returningToken = await cluster.IssueTokenAsync(returning, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, ownerToken, [member, returning], ct);

        await using RealtimeTestClient ownerWs = await cluster.ConnectAsync(0, ownerToken, ct);
        await using RealtimeTestClient memberWs = await cluster.ConnectAsync(0, await cluster.IssueTokenAsync(member, ct), ct);
        await using RealtimeTestClient outsiderWs = await cluster.ConnectAsync(0, outsiderToken, ct);
        await using RealtimeTestClient lateBeforeWs = await cluster.ConnectAsync(0, lateToken, ct);
        await using RealtimeTestClient returningBeforeWs = await cluster.ConnectAsync(0, returningToken, ct);

        // seq 1: mentions a member, a member about to leave, and two users who are not members.
        Ack first = await SendAsync(ownerWs, conversation, new Mentions { UserIds = { Id(member), Id(returning), Id(outsider), Id(late) } }, ct);
        Assert.Equal(1, first.Seq);
        Assert.Equal(1, await MentionCountAsync(conversation, returning, ct));
        Assert.Equal(1, (await SeamCluster.NextAppendedAsync(returningBeforeWs, conversation, ct)).Message.Seq);
        await RemoveAsync(cluster, ownerToken, conversation, returning, ct);

        // seq 2, the last seq below the bound the added members will get: everyone, and the three non-members by name.
        Ack second = await SendAsync(ownerWs, conversation, new Mentions { UserIds = { Id(late), Id(returning), Id(outsider) }, Everyone = true }, ct);
        Assert.Equal(2, second.Seq);

        // The member has both (one node: the fan-out of seq 2 is done), then the non-members' connections are looked at.
        Assert.Equal(1, (await SeamCluster.NextAppendedAsync(memberWs, conversation, ct)).Message.Seq);
        Assert.Equal(2, (await SeamCluster.NextAppendedAsync(memberWs, conversation, ct)).Message.Seq);
        await AssertNothingDeliveredAsync(outsiderWs, conversation, ct);
        await AssertNothingDeliveredAsync(lateBeforeWs, conversation, ct);

        // The removed member's connection was subscribed while it was a member: nothing of seq 2 reaches it.
        await AssertNothingDeliveredAsync(returningBeforeWs, conversation, ct);

        // Not a member (never, or no longer): no counter row, no /sync row.
        Assert.Equal(0, await MemberRowsAsync(conversation, outsider, ct));
        Assert.Equal(0, await MemberRowsAsync(conversation, late, ct));
        Assert.Equal(0, await MemberRowsAsync(conversation, returning, ct));
        Assert.Null(await SyncRowAsync(cluster, outsiderToken, conversation, ct));
        Assert.Null(await SyncRowAsync(cluster, lateToken, conversation, ct));
        Assert.Null(await SyncRowAsync(cluster, returningToken, conversation, ct));

        // Added without history: the bound is seq 3.
        await AddAsync(cluster, ownerToken, conversation, [late, returning], ct);
        foreach ((Guid user, string token) in new[] { (late, lateToken), (returning, returningToken) })
        {
            SyncRow row = (await SyncRowAsync(cluster, token, conversation, ct))!.Value;
            Assert.Equal(3, row.VisibleFromSeq);
            Assert.Equal(2, row.LastReadSeq);
            Assert.Equal(0, row.MentionCount);
            Assert.Equal(0, await MentionCountAsync(conversation, user, ct));

            // The everyone mark (docs/protocol.md "Herkese seslenme göstergesi": E > lastReadSeq) stays off for seq 2.
            // OPEN for the lead (review finding F1 of m3-close-tests): the row still names seq 2, an everyone below this
            // member's bound (SqlConversationReader does not clamp lastEveryoneSeq to visibleFromSeq), and the protocol does
            // not say whether it may. Either the reader returns null below the bound and this becomes Assert.Null, or
            // "Mention ve sayaçlar (T4)" says the value is meaningful only against lastReadSeq. Until then only the mark is
            // asserted, not the raw value.
            Assert.True(row.LastEveryoneSeq is null || row.LastEveryoneSeq <= row.LastReadSeq, $"everyone mark below the bound: {row}");
        }

        // seq 3, exactly at the bound: it counts, marks, and reaches the added member.
        await using RealtimeTestClient lateWs = await cluster.ConnectAsync(0, lateToken, ct);
        Ack third = await SendAsync(ownerWs, conversation, new Mentions { UserIds = { Id(late), Id(returning), Id(outsider) }, Everyone = true }, ct);
        Assert.Equal(3, third.Seq);
        MessageAppended atBound = await SeamCluster.NextAppendedAsync(lateWs, conversation, ct);
        Assert.Equal(3, atBound.Message.Seq);
        Assert.Contains(Id(late), atBound.Message.Mentions.UserIds);
        foreach ((Guid user, string token) in new[] { (late, lateToken), (returning, returningToken) })
        {
            SyncRow row = (await SyncRowAsync(cluster, token, conversation, ct))!.Value;
            Assert.Equal(1, row.MentionCount);
            Assert.Equal(1, await MentionCountAsync(conversation, user, ct));
            Assert.Equal(3, row.LastEveryoneSeq);
            Assert.True(row.LastEveryoneSeq > row.LastReadSeq);
        }

        // The outsider still has nothing, and the member's count is the one mention it had (seq 1).
        Assert.Equal(3, (await SeamCluster.NextAppendedAsync(memberWs, conversation, ct)).Message.Seq);
        await AssertNothingDeliveredAsync(outsiderWs, conversation, ct);
        Assert.Equal(0, await MemberRowsAsync(conversation, outsider, ct));
        Assert.Null(await SyncRowAsync(cluster, outsiderToken, conversation, ct));
        Assert.Equal(1, (await SyncRowAsync(cluster, await cluster.IssueTokenAsync(member, ct), conversation, ct))!.Value.MentionCount);
    }

    private static string Id(Guid user) => user.ToString("D");

    private static async Task<Ack> SendAsync(RealtimeTestClient client, Guid conversation, Mentions mentions, CancellationToken ct)
    {
        string rid = Guid.NewGuid().ToString("D");
        await client.SendAsync(
            new ClientFrame
            {
                Rid = rid,
                SendMessage = new SendMessage
                {
                    ConversationId = conversation.ToString("D"),
                    ClientMsgId = Guid.NewGuid().ToString("D"),
                    Body = "mention",
                    Mentions = mentions,
                },
            },
            ct);
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            Assert.False(frame.BodyCase == ServerFrame.BodyOneofCase.Error && frame.Error.Rid == rid, $"send failed: {frame.Error}");
            if (frame.BodyCase == ServerFrame.BodyOneofCase.Ack && frame.Ack.Rid == rid)
            {
                return frame.Ack;
            }
        }
    }

    /// <summary>Everything the node had queued for the connection up to a Ping: no message event of the conversation.</summary>
    private static async Task AssertNothingDeliveredAsync(RealtimeTestClient client, Guid conversation, CancellationToken ct)
    {
        string id = conversation.ToString("D");
        List<ServerFrame> queued = await SeamCluster.BarrierAsync(client, ct);
        Assert.DoesNotContain(queued, f =>
            (f.BodyCase == ServerFrame.BodyOneofCase.MessageAppended && f.MessageAppended.Message.ConversationId == id)
            || (f.BodyCase == ServerFrame.BodyOneofCase.MessageChanged && f.MessageChanged.Message.ConversationId == id));
    }

    private static async Task AddAsync(SeamCluster cluster, string token, Guid conversation, Guid[] userIds, CancellationToken ct)
    {
        using HttpClient http = cluster.Http(0, token);
        using HttpResponseMessage response = await http.PostAsJsonAsync(
            new Uri($"/api/v1/conversations/{conversation:D}/members", UriKind.Relative),
            new { userIds, includeHistory = false },
            ct);
        Assert.True(response.IsSuccessStatusCode, $"add members: {(int)response.StatusCode}");
    }

    private static async Task RemoveAsync(SeamCluster cluster, string token, Guid conversation, Guid userId, CancellationToken ct)
    {
        using HttpClient http = cluster.Http(0, token);
        using HttpResponseMessage response = await http.DeleteAsync(
            new Uri($"/api/v1/conversations/{conversation:D}/members/{userId:D}", UriKind.Relative), ct);
        Assert.True(response.IsSuccessStatusCode, $"remove member: {(int)response.StatusCode}");
    }

    /// <summary>The caller's <c>GET /api/v1/sync</c> row for the conversation, or null when it lists none.</summary>
    private static async Task<SyncRow?> SyncRowAsync(SeamCluster cluster, string token, Guid conversation, CancellationToken ct)
    {
        using HttpClient http = cluster.Http(0, token);
        using HttpResponseMessage response = await http.GetAsync(new Uri("/api/v1/sync", UriKind.Relative), ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.IsSuccessStatusCode, $"sync: {(int)response.StatusCode}");
        using JsonDocument body = JsonDocument.Parse(text);
        foreach (JsonElement row in body.RootElement.GetProperty("conversations").EnumerateArray())
        {
            if (row.GetProperty("id").GetGuid() != conversation)
            {
                continue;
            }

            return new SyncRow(
                Long(row, "lastReadSeq")!.Value,
                Long(row, "visibleFromSeq")!.Value,
                row.TryGetProperty("mentionCount", out JsonElement count) ? count.GetInt32() : 0,
                Long(row, "lastEveryoneSeq"));
        }

        return null;
    }

    private static long? Long(JsonElement row, string name) =>
        row.TryGetProperty(name, out JsonElement value) ? long.Parse(value.GetString()!, CultureInfo.InvariantCulture) : null;

    private Task<long> MentionCountAsync(Guid conversation, Guid userId, CancellationToken ct) =>
        fixture.ScalarAsync<long>(
            "SELECT mention_count FROM conversation_members WHERE conversation_id = @c AND user_id = @u;",
            ct,
            new SqlParameter("@c", conversation),
            new SqlParameter("@u", userId));

    private Task<int> MemberRowsAsync(Guid conversation, Guid userId, CancellationToken ct) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM conversation_members WHERE conversation_id = @c AND user_id = @u;",
            ct,
            new SqlParameter("@c", conversation),
            new SqlParameter("@u", userId));

    private readonly record struct SyncRow(long LastReadSeq, long VisibleFromSeq, int MentionCount, long? LastEveryoneSeq);
}
