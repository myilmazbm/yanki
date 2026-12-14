using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Push.Rule;
using Yanki.Push.Sender;
using Yanki.Testing.Realtime;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (§1.3 line 10 a; T15 a, b): the push rule through the binary's composition, with <c>api</c> and <c>worker</c> on
/// separate nodes over one database and the fake push service in place of the relay. Row by row
/// (docs/protocol.md "Push kuralı"): a new message reaches a member's subscriptions; a muted conversation, a channel
/// message without a mention, a person without a subscription and a session connected to the node get nothing; a
/// mention in a channel does; a ring and a missed call do. The write-to-request delay is measured (p95 under five seconds).
/// The ten-second wait for a person with another device online is the unit suite's (a fake clock).
/// </summary>
public sealed class PushHostTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [RequiresSqlServerFact]
    public async Task The_rule_runs_on_the_api_node_and_follows_the_table_with_the_worker_on_its_own_node()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        CancellationToken ct = cts.Token;
        var service = new FakePushService();
        var keys = new FakeWebPushKeyStore();
        await using PushTestNode api = await PushTestNode.StartAsync(fixture, "api", pushOn: true, service, keys);
        await using PushTestNode worker = await PushTestNode.StartAsync(fixture, "worker", pushOn: true, service, keys);

        Guid[] users = await fixture.CreateUsersAsync(3, "push-rule-", ct);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        IConversationWriter conversations = fixture.Resolve<IConversationWriter>();
        Guid dm = (await conversations.CreateDmAsync(alice, bob, ct)).Conversation!.Id;
        Guid group = (await conversations.CreateGroupAsync(new GroupCreateRequest(alice, Guid.NewGuid(), [bob, carol], "g"), ct)).Conversation!.Id;
        Guid muted = (await conversations.CreateGroupAsync(new GroupCreateRequest(alice, Guid.NewGuid(), [bob], "m"), ct)).Conversation!.Id;
        Guid channel = (await conversations.CreateGroupAsync(new GroupCreateRequest(alice, Guid.NewGuid(), [bob], "c"), ct)).Conversation!.Id;
        await PushTestNode.ExecuteAsync(fixture, "UPDATE conversations SET type = 2 WHERE id = @c;", ct, new SqlParameter("@c", channel));
        await PushTestNode.ExecuteAsync(fixture, "UPDATE conversation_members SET muted = 1 WHERE conversation_id = @c AND user_id = @u;", ct,
            new SqlParameter("@c", muted), new SqlParameter("@u", bob));

        // Bob has two browsers with a subscription; carol has none.
        using var phone = new TestBrowser("phone");
        using var tab = new TestBrowser("tab");
        IssuedSession phoneSession = await SubscribeAsync(api, bob, phone, ct);
        IssuedSession tabSession = await SubscribeAsync(api, bob, tab, ct);
        await using RealtimeTestClient aliceWs = await api.ConnectAsync((await api.IssueAsync(alice, ct)).Token, ct);

        // A new message in a DM and in a group reaches both of bob's browsers (bob is offline); nothing reaches carol.
        Guid first = await PushTestNode.SendAsync(aliceWs, dm, ct);
        Guid second = await PushTestNode.SendAsync(aliceWs, group, ct);
        await UntilAsync(() => phone.Got(service, "message", "messageId", first) && tab.Got(service, "message", "messageId", first)
            && phone.Got(service, "message", "messageId", second) && tab.Got(service, "message", "messageId", second), ct);

        // A muted conversation and a channel message without a mention reach nobody; a mention in the channel does. The
        // mention is sent last: once it arrived, the two before it were decided (the rule reads in write order).
        Guid inMuted = await PushTestNode.SendAsync(aliceWs, muted, ct);
        Guid unmentioned = await PushTestNode.SendAsync(aliceWs, channel, ct);
        Guid mentioned = await PushTestNode.SendAsync(aliceWs, channel, ct, new Mentions { UserIds = { bob.ToString("D") } });
        await UntilAsync(() => phone.Got(service, "message", "messageId", mentioned), ct);
        Assert.False(phone.Got(service, "message", "messageId", inMuted) || tab.Got(service, "message", "messageId", inMuted));
        Assert.False(phone.Got(service, "message", "messageId", unmentioned));

        // A call to everyone in the channel reaches a member at "all" (the read's other channel branch).
        Guid everyone = await PushTestNode.SendAsync(aliceWs, channel, ct, new Mentions { Everyone = true });
        await UntilAsync(() => phone.Got(service, "message", "messageId", everyone), ct);

        // A session connected to the node is not pushed to; bob is online now, so the phone waits (ten seconds, unit suite).
        await using (RealtimeTestClient bobTab = await api.ConnectAsync(tabSession.Token, ct))
        {
            Guid whileOnline = await PushTestNode.SendAsync(aliceWs, dm, ct);
            await UntilAsync(() => phone.Got(service, "message", "messageId", whileOnline), ct, TimeSpan.FromSeconds(20));
            Assert.False(tab.Got(service, "message", "messageId", whileOnline));
        }

        // A ring reaches bob's browsers even in the muted group (a ring ignores mute and level); a missed call honours it:
        // the DM's missed call goes, the muted group's does not.
        Guid ringing = await RingAsync(dm, alice, bob, ct);
        Guid ringingMuted = await RingAsync(muted, alice, bob, ct);
        await UntilAsync(() => phone.Got(service, "incoming_call", "callId", ringing) && phone.Got(service, "incoming_call", "callId", ringingMuted), ct);
        JsonElement ring = phone.Received(service).Last(r => r.Payload.GetProperty("kind").GetString() == "incoming_call").Payload;
        Assert.Equal(["kind", "conversationId", "callId"], ring.EnumerateObject().Select(p => p.Name).ToArray());
        await MissAsync(ringingMuted, bob, ct);
        await MissAsync(ringing, bob, ct);
        await UntilAsync(() => phone.Got(service, "missed_call", "callId", ringing), ct);
        Assert.False(phone.Got(service, "missed_call", "callId", ringingMuted));

        // The five-second line: from a message's write (its id's time) to the request leaving for the relay, bob offline.
        var sent = new List<Guid>();
        for (int i = 0; i < 40; i++)
        {
            sent.Add(await PushTestNode.SendAsync(aliceWs, dm, ct));
            await Task.Delay(50, ct);
        }

        await UntilAsync(() => sent.All(id => phone.Got(service, "message", "messageId", id)), ct, TimeSpan.FromSeconds(30));
        double[] delays = [.. phone.Received(service)
            .Where(r => r.Payload.TryGetProperty("messageId", out JsonElement m) && sent.Contains(Guid.Parse(m.GetString()!)))
            .Select(r => (r.At - PushRuleEngine.MessageTime(Guid.Parse(r.Payload.GetProperty("messageId").GetString()!))).TotalMilliseconds)
            .Order()];
        double p50 = delays[(int)Math.Ceiling(0.50 * delays.Length) - 1];
        double p95 = delays[(int)Math.Ceiling(0.95 * delays.Length) - 1];
        output.WriteLine($"write-to-request delay, {delays.Length} messages, LocalDB, api and worker nodes in one process: p50 {p50:F0} ms, p95 {p95:F0} ms, max {delays[^1]:F0} ms");
        Assert.True(p95 < 5_000, $"p95 {p95} ms");

        // Every request went to the allow-listed host, and none was made by the worker node (it runs no rule: one owner).
        Assert.All(service.Records, r => Assert.EndsWith("." + PushTestNode.AllowedHost, r.Target.Host, StringComparison.Ordinal));
        string apiNode = api.App.Services.GetRequiredService<Yanki.Core.Hosting.INodeInfo>().NodeId;
        Assert.Equal(apiNode, await fixture.ScalarAsync<string>("SELECT locked_by FROM jobs WHERE type = 'push-rule' AND state = 1;", ct));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE type = 'push-rule' AND locked_by = @worker;", ct,
            new SqlParameter("@worker", worker.App.Services.GetRequiredService<Yanki.Core.Hosting.INodeInfo>().NodeId)));
    }

    private static async Task<IssuedSession> SubscribeAsync(PushTestNode node, Guid user, TestBrowser browser, CancellationToken ct)
    {
        IssuedSession session = await node.IssueAsync(user, ct);
        using HttpClient http = node.Http(session.Token);
        using HttpResponseMessage device = await http.PutAsJsonAsync($"/api/v1/devices/{Guid.NewGuid():D}", new { platform = "web", name = "Edge", appVersion = "5.0.0" }, ct);
        Assert.Equal(HttpStatusCode.Created, device.StatusCode);
        using HttpResponseMessage put = await http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct);
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        return session;
    }

    private async Task<Guid> RingAsync(Guid conversation, Guid caller, Guid callee, CancellationToken ct)
    {
        Guid call = Guid.NewGuid();
        await PushTestNode.ExecuteAsync(
            fixture,
            """
            INSERT INTO calls (id, conversation_id, kind, state, started_by, room_name, started_at, participant_count, version, outcome, webinar, ring_deadline)
            VALUES (@id, @c, 0, 0, @caller, LOWER(CONVERT(nvarchar(36), @id)), SYSUTCDATETIME(), 1, 1, 0, 0, DATEADD(second, 30, SYSUTCDATETIME()));
            INSERT INTO call_participants (call_id, user_id, state, invited_at, role) VALUES (@id, @caller, 2, SYSUTCDATETIME(), 0), (@id, @callee, 1, SYSUTCDATETIME(), 0);
            """,
            ct,
            new SqlParameter("@id", call),
            new SqlParameter("@c", conversation),
            new SqlParameter("@caller", caller),
            new SqlParameter("@callee", callee));
        return call;
    }

    /// <summary>The ring deadline's transition as the state machine writes it: the row missed, the call ended, no deadline.</summary>
    private Task MissAsync(Guid call, Guid callee, CancellationToken ct) =>
        PushTestNode.ExecuteAsync(
            fixture,
            """
            UPDATE call_participants SET state = 5 WHERE call_id = @id AND user_id = @u;
            UPDATE calls SET state = 2, outcome = 2, ring_deadline = NULL, ended_at = SYSUTCDATETIME(), version = version + 1 WHERE id = @id;
            """,
            ct,
            new SqlParameter("@id", call),
            new SqlParameter("@u", callee));

    private static async Task UntilAsync(Func<bool> condition, CancellationToken ct, TimeSpan? limit = null)
    {
        DateTimeOffset end = DateTimeOffset.UtcNow + (limit ?? Wait);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < end, "The expected push did not arrive in time.");
            await Task.Delay(100, ct);
        }
    }
}
