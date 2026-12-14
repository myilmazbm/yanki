using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.Core.Push;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Integration;
using Yanki.Push.Sender;
using Yanki.Realtime.Contracts;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (P22; docs/protocol.md "Push kuralı", rule 2): no push of any kind reaches a device whose session is connected to
/// another <c>api</c> node than the one that runs the rule. Two production composition roots over one database, linked by
/// the mesh, push on, the fake push service in place of the relay: bob's tab is connected to the node that does not own the
/// rule and gets no message, ring or missed call, while his phone (not connected) gets all three; once the tab's
/// connection closes, it is pushed to again.
/// </summary>
public sealed class PushAcrossNodesTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly string[] PushSettings =
    [
        "Yanki:Push:Enabled=true",
        $"Yanki:Push:AllowedHosts:0={PushTestNode.AllowedHost}",
        "Yanki:Push:Subject=mailto:push-admin@corp.example",
        "Yanki:Push:Relay:Url=https://relay.corp.example:9445",
        $"Yanki:Push:Relay:AllowedThumbprints:0={new string('A', 40)}",
    ];

    [RequiresSqlServerFact]
    public async Task A_session_connected_to_another_node_gets_no_message_ring_or_missed_call()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        CancellationToken ct = cts.Token;
        var service = new FakePushService();
        var keys = new FakeWebPushKeyStore();
        await using SeamCluster cluster = await SeamCluster.StartAsync(
            fixture.ConnectionString,
            2,
            output: output,
            services: (_, services) =>
            {
                services.RemoveAll<IWebPushKeyStore>();
                services.AddSingleton<IWebPushKeyStore>(keys);
                services.AddSingleton<IPushTransport>(service);
            },
            settings: PushSettings);

        // The node that owns the rule (one owner, whichever claimed first) and the other one.
        string? owner = null;
        await UntilAsync(async () => (owner = await fixture.ScalarAsync<string>(
            "SELECT locked_by FROM jobs WHERE type = 'push-rule' AND state = 1;", ct)) is not null, ct);
        int ruleNode = cluster[0].Services.GetRequiredService<INodeInfo>().NodeId == owner ? 0 : 1;
        int otherNode = 1 - ruleNode;
        Assert.Equal(owner, cluster[ruleNode].Services.GetRequiredService<INodeInfo>().NodeId);
        IPresenceDirectory directory = cluster[ruleNode].Services.GetRequiredService<IPresenceDirectory>();

        Guid[] users = await fixture.CreateUsersAsync(2, "push-nodes-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob) = (users[0], users[1]);
        Guid dm = (await fixture.Resolve<IConversationWriter>().CreateDmAsync(alice, bob, ct)).Conversation!.Id;
        using var phone = new TestBrowser("nodes-phone");
        using var tab = new TestBrowser("nodes-tab");
        await SubscribeAsync(cluster, ruleNode, bob, phone, ct);
        IssuedSession tabSession = await SubscribeAsync(cluster, ruleNode, bob, tab, ct);
        await using RealtimeTestClient aliceWs = await cluster.ConnectAsync(ruleNode, await cluster.IssueTokenAsync(alice, ct), ct);

        // The tab connects to the node that does not run the rule; the rule's node learns it from the mesh.
        RealtimeTestClient tabWs = await cluster.ConnectAsync(otherNode, tabSession.Token, ct);
        await UntilAsync(() => Task.FromResult(directory.IsSessionConnected(tabSession.SessionId)), ct);

        // A message (the phone waits the ten seconds: bob is online), a ring and its miss: the phone gets all three.
        Guid message = await PushTestNode.SendAsync(aliceWs, dm, ct);
        Guid call = await RingAsync(dm, alice, bob, ct);
        await UntilAsync(() => Task.FromResult(phone.Got(service, "incoming_call", "callId", call)), ct);
        await MissAsync(call, bob, ct);
        await UntilAsync(() => Task.FromResult(
            phone.Got(service, "missed_call", "callId", call) && phone.Got(service, "message", "messageId", message)), ct, TimeSpan.FromSeconds(30));

        // The tab, connected to the other node all along, got none of them.
        Assert.Empty(tab.Received(service));

        // Its connection closes: the rule's node learns it, and the next message reaches the tab at once.
        await tabWs.DisposeAsync();
        await UntilAsync(() => Task.FromResult(!directory.IsSessionConnected(tabSession.SessionId)), ct);
        Guid after = await PushTestNode.SendAsync(aliceWs, dm, ct);
        await UntilAsync(() => Task.FromResult(tab.Got(service, "message", "messageId", after)), ct);
    }

    private static async Task<IssuedSession> SubscribeAsync(SeamCluster cluster, int node, Guid user, TestBrowser browser, CancellationToken ct)
    {
        IssuedSession session = await cluster[node].Services.GetRequiredService<ISessionIssuer>().IssueAsync(
            new SessionIssueRequest(user, SessionAuthMethod.LdapBind, DeviceId: null, RemoteAddress: null, UserAgent: null), ct);
        using HttpClient http = cluster.Http(node, session.Token);
        using HttpResponseMessage device = await http.PutAsJsonAsync($"/api/v1/devices/{Guid.NewGuid():D}", new { platform = "web", name = "Edge", appVersion = "5.0.0" }, ct);
        Assert.Equal(HttpStatusCode.Created, device.StatusCode);
        using HttpResponseMessage put = await http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct);
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        return session;
    }

    /// <summary>A ringing call, placed (P20: the rule hears only of a placed call).</summary>
    private async Task<Guid> RingAsync(Guid conversation, Guid caller, Guid callee, CancellationToken ct)
    {
        Guid call = Guid.NewGuid();
        await PushTestNode.ExecuteAsync(
            fixture,
            """
            INSERT INTO calls (id, conversation_id, kind, state, started_by, room_name, started_at, participant_count, version, outcome, webinar, ring_deadline, media_node, media_room_id)
            VALUES (@id, @c, 0, 0, @caller, LOWER(CONVERT(nvarchar(36), @id)), SYSUTCDATETIME(), 1, 1, 0, 0, DATEADD(second, 30, SYSUTCDATETIME()), 'media-1', 'RM_push');
            INSERT INTO call_participants (call_id, user_id, state, invited_at, role) VALUES (@id, @caller, 2, SYSUTCDATETIME(), 0), (@id, @callee, 1, SYSUTCDATETIME(), 0);
            """,
            ct,
            new SqlParameter("@id", call),
            new SqlParameter("@c", conversation),
            new SqlParameter("@caller", caller),
            new SqlParameter("@callee", callee));
        return call;
    }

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

    private static async Task UntilAsync(Func<Task<bool>> condition, CancellationToken ct, TimeSpan? limit = null)
    {
        DateTimeOffset end = DateTimeOffset.UtcNow + (limit ?? TimeSpan.FromSeconds(15));
        while (!await condition())
        {
            Assert.True(DateTimeOffset.UtcNow < end, "The expected state did not come in time.");
            await Task.Delay(100, ct);
        }
    }
}
