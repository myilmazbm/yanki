using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using Yanki.Core.Push;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Push.Sender;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (T15 b, d; docs/protocol.md "Cihazlar ve web push (T15)"): the device and subscription routes in the protocol's
/// order of checks, an address typed by an attacker refused, everything a person does only to their own, and the read a
/// service worker makes. Own database.
/// </summary>
public sealed class PushEndpointTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task Devices_and_subscriptions_follow_the_protocol_and_refuse_an_attackers_address()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;
        var service = new FakePushService();
        await using PushTestNode node = await PushTestNode.StartAsync(fixture, "api", pushOn: true, service, new FakeWebPushKeyStore());
        Guid[] users = await fixture.CreateUsersAsync(2, "push-api-", ct);
        IssuedSession bob = await node.IssueAsync(users[0], ct);
        IssuedSession other = await node.IssueAsync(users[1], ct);
        using HttpClient http = node.Http(bob.Token);
        using var browser = new TestBrowser("api");
        Guid device = Guid.NewGuid();

        // The device: 400 before 422, 201 new, 200 known; a device id of another person moves to the caller.
        await ExpectAsync(http.PutAsJsonAsync("/api/v1/devices/not-a-uuid", new { platform = "web", name = "Edge", appVersion = "1" }, ct), 400, "bad_request");
        await ExpectAsync(http.PutAsJsonAsync($"/api/v1/devices/{device:D}", new { platform = "unknown", name = "Edge", appVersion = "1" }, ct), 400, "bad_request");
        await ExpectAsync(http.PutAsJsonAsync($"/api/v1/devices/{device:D}", new { platform = "web", name = new string('x', 101), appVersion = "1" }, ct), 422, "limit_exceeded");
        await ExpectAsync(http.PutAsJsonAsync($"/api/v1/devices/{device:D}", new { platform = "web", name = "Edge", appVersion = new string('1', 33) }, ct), 422, "limit_exceeded");

        // No device yet: a well-formed subscription is refused until the device is registered.
        await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct), 409, "device_required");

        using (HttpResponseMessage created = await http.PutAsJsonAsync($"/api/v1/devices/{device:D}", new { platform = "web", name = "Edge", appVersion = "5.0" }, ct))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct));
            Assert.Equal(device.ToString("D"), body.RootElement.GetProperty("device").GetProperty("id").GetString());
            Assert.Equal("web", body.RootElement.GetProperty("device").GetProperty("platform").GetString());
        }

        using (HttpResponseMessage known = await http.PutAsJsonAsync($"/api/v1/devices/{device:D}", new { platform = "web", name = "Edge", appVersion = "5.1" }, ct))
        {
            Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        }

        // An address of the attacker's choosing: an inner host, a host that only ends like an allowed one, a host that
        // only begins like one; and the forms the protocol refuses outright (a port, plain http, user information).
        foreach (string refused in new[] { "https://intranet.corp.example/x", "https://evilpush.example.net/x", "https://push.example.net.attacker.example/x" })
        {
            await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", WithEndpoint(browser, refused), ct), 422, "push_endpoint_refused");
        }

        foreach (string malformed in new[] { "https://push.example.net:8443/x", "http://push.example.net/x", "https://user@push.example.net/x", "https://10.0.0.1/x" })
        {
            await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", WithEndpoint(browser, malformed), ct), 400, "bad_request");
        }

        await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", new { endpoint = browser.Endpoint, p256dh = "AAAA", auth = "AAAA" }, ct), 400, "bad_request");

        // 201 new, 200 the same address again; another person cannot remove it; the session's DELETE removes it.
        await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct), 201, null);
        await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct), 200, null);
        using (HttpClient otherHttp = node.Http(other.Token))
        {
            await ExpectAsync(otherHttp.DeleteAsync("/api/v1/push/web", ct), 204, null);
        }

        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM web_push_subscriptions WHERE user_id = @u;", ct, new SqlParameter("@u", users[0])));
        await ExpectAsync(http.DeleteAsync("/api/v1/push/web", ct), 204, null);
        await ExpectAsync(http.DeleteAsync("/api/v1/push/web", ct), 204, null);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM web_push_subscriptions WHERE user_id = @u;", ct, new SqlParameter("@u", users[0])));
        await ExpectAsync(http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct), 201, null);
    }

    [RequiresSqlServerFact]
    public async Task The_service_worker_reads_what_a_push_is_about_only_for_its_own_person()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;
        await using PushTestNode node = await PushTestNode.StartAsync(fixture, "api", pushOn: true, new FakePushService(), new FakeWebPushKeyStore());
        Guid[] users = await fixture.CreateUsersAsync(3, "push-read-", ct);
        Guid dm = (await fixture.Resolve<IConversationWriter>().CreateDmAsync(users[0], users[1], ct)).Conversation!.Id;
        await using RealtimeTestClient alice = await node.ConnectAsync((await node.IssueAsync(users[0], ct)).Token, ct);
        Guid message = await PushTestNode.SendAsync(alice, dm, ct);
        object request = new { kind = "message", conversationId = dm.ToString("D"), messageId = message.ToString("D") };

        using HttpClient bob = node.Http((await node.IssueAsync(users[1], ct)).Token);
        using (HttpResponseMessage answer = await bob.PostAsJsonAsync("/api/v1/push/notification", request, ct))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
            Assert.Equal("dm", body.RootElement.GetProperty("conversationType").GetString());
            Assert.Equal("push test", body.RootElement.GetProperty("text").GetString());
            Assert.True(body.RootElement.TryGetProperty("senderName", out _));
            Assert.False(body.RootElement.TryGetProperty("conversationTitle", out _));
        }

        await ExpectAsync(bob.PostAsJsonAsync("/api/v1/push/notification", new { kind = "message", conversationId = dm.ToString("D") }, ct), 400, "bad_request");
        await ExpectAsync(bob.PostAsJsonAsync("/api/v1/push/notification", new { kind = "nope", conversationId = dm.ToString("D"), messageId = message.ToString("D") }, ct), 400, "bad_request");
        await ExpectAsync(bob.PostAsJsonAsync("/api/v1/push/notification", new { kind = "missed_call", conversationId = dm.ToString("D"), callId = Guid.NewGuid().ToString("D") }, ct), 404, "not_found");

        using HttpClient carol = node.Http((await node.IssueAsync(users[2], ct)).Token);
        await ExpectAsync(carol.PostAsJsonAsync("/api/v1/push/notification", request, ct), 404, "not_found");
    }

    [RequiresSqlServerFact]
    public async Task The_answer_names_the_stored_mentions_its_text_shows_and_no_one_else()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;
        await using PushTestNode node = await PushTestNode.StartAsync(fixture, "api", pushOn: true, new FakePushService(), new FakeWebPushKeyStore());
        Guid[] users = await fixture.CreateUsersAsync(5, "push-names-", ct);
        (Guid alice, Guid bob, Guid carol, Guid dave, Guid erin) = (users[0], users[1], users[2], users[3], users[4]);
        Guid unknown = Guid.NewGuid(); // no user row: the directory resolves nobody for it
        Guid dm = (await fixture.Resolve<IConversationWriter>().CreateDmAsync(alice, bob, ct)).Conversation!.Id;
        await using RealtimeTestClient sender = await node.ConnectAsync((await node.IssueAsync(alice, ct)).Token, ct);
        IssuedSession reader = await node.IssueAsync(bob, ct);
        using HttpClient http = node.Http(reader.Token);

        async Task<JsonElement> ReadAsync(Guid message)
        {
            using HttpResponseMessage answer = await http.PostAsJsonAsync(
                "/api/v1/push/notification", new { kind = "message", conversationId = dm.ToString("D"), messageId = message.ToString("D") }, ct);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            using JsonDocument body = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct));
            return body.RootElement.Clone();
        }

        static string[] Names(JsonElement answer) => answer.TryGetProperty("mentionNames", out JsonElement names)
            ? names.EnumerateArray()
                .Select(n => $"{n.GetProperty("id").GetString()}={(n.TryGetProperty("displayName", out JsonElement name) ? name.GetString() : "-")}")
                .ToArray()
            : [];

        static bool Everyone(JsonElement answer) => answer.TryGetProperty("mentionsEveryone", out JsonElement flag) && flag.GetBoolean();

        string Named(Guid user, int index) => $"{user:D}=push-names- {index}";

        // None: neither field.
        JsonElement none = await ReadAsync(await PushTestNode.SendAsync(sender, dm, ct));
        Assert.Empty(Names(none));
        Assert.False(none.TryGetProperty("mentionsEveryone", out _));

        // One.
        Guid one = await PushTestNode.SendAsync(sender, dm, ct, new Mentions { UserIds = { carol.ToString("D") } }, $"hi <@{carol:D}>");
        Assert.Equal([Named(carol, 2)], Names(await ReadAsync(one)));

        // Several, in the list's order (P44): a listed id the directory does not know is listed without a name; a listed id
        // without a token in the text and a token of an id that is not listed are not; the everyone token without the
        // stored flag gives no flag (K12: the worker draws both unlisted tokens as source text).
        Guid several = await PushTestNode.SendAsync(
            sender,
            dm,
            ct,
            new Mentions { UserIds = { dave.ToString("D"), unknown.ToString("D"), carol.ToString("D"), erin.ToString("D") } },
            $"<@{carol:D}> <@{unknown:D}> <@{dave:D}> <@everyone> <@{alice:D}>");
        JsonElement read = await ReadAsync(several);
        Assert.Equal([Named(dave, 3), $"{unknown:D}=-", Named(carol, 2)], Names(read));
        Assert.False(read.TryGetProperty("mentionsEveryone", out _));

        // The stored flag: true, also without a person.
        Guid everyone = await PushTestNode.SendAsync(sender, dm, ct, new Mentions { Everyone = true }, "see <@everyone>");
        JsonElement called = await ReadAsync(everyone);
        Assert.True(Everyone(called));
        Assert.Empty(Names(called));

        // A file without a caption whose stored list calls everyone: no text, so no flag either (the statement passes the
        // bit for kind 2; the empty caption is what withholds it).
        byte[] everyoneKey = Yanki.Data.Modeling.MessageIdStorage.ToBytes(everyone);
        await PushTestNode.ExecuteAsync(fixture, "UPDATE messages SET kind = 2, body = N'' WHERE id = @id;", ct, new SqlParameter("@id", everyoneKey));
        JsonElement file = await ReadAsync(everyone);
        Assert.False(file.TryGetProperty("text", out _));
        Assert.False(file.TryGetProperty("mentionsEveryone", out _));

        // Edited after the push: the names follow the text as it is now, and the names and the flag follow the stored list
        // as it is now; deleted: neither text nor names nor flag.
        byte[] key = Yanki.Data.Modeling.MessageIdStorage.ToBytes(several);
        await PushTestNode.ExecuteAsync(fixture, "UPDATE messages SET body = @b WHERE id = @id;", ct, new SqlParameter("@b", $"only <@{dave:D}>"), new SqlParameter("@id", key));
        Assert.Equal([Named(dave, 3)], Names(await ReadAsync(several)));
        byte[] carolAndEveryone = [0x01, .. carol.ToByteArray()];
        await PushTestNode.ExecuteAsync(
            fixture,
            "UPDATE messages SET body = @b, mentions = @m WHERE id = @id;",
            ct,
            new SqlParameter("@b", $"<@{dave:D}> <@{carol:D}> <@everyone>"),
            new SqlParameter("@m", carolAndEveryone),
            new SqlParameter("@id", key));
        JsonElement relisted = await ReadAsync(several);
        Assert.Equal([Named(carol, 2)], Names(relisted));
        Assert.True(Everyone(relisted));
        await PushTestNode.ExecuteAsync(fixture, "UPDATE messages SET mentions = NULL WHERE id = @id;", ct, new SqlParameter("@id", key));
        JsonElement unlisted = await ReadAsync(several);
        Assert.Empty(Names(unlisted));
        Assert.False(unlisted.TryGetProperty("mentionsEveryone", out _));
        await PushTestNode.ExecuteAsync(fixture, "UPDATE messages SET deleted_at = SYSUTCDATETIME() WHERE id = @id;", ct, new SqlParameter("@id", key));
        JsonElement deleted = await ReadAsync(several);
        Assert.False(deleted.TryGetProperty("text", out _));
        Assert.Empty(Names(deleted));
        await PushTestNode.ExecuteAsync(fixture, "UPDATE messages SET deleted_at = SYSUTCDATETIME() WHERE id = @id;", ct, new SqlParameter("@id", everyoneKey));
        Assert.False((await ReadAsync(everyone)).TryGetProperty("mentionsEveryone", out _));

        // An ended session is refused before anything is read.
        Guid live = await PushTestNode.SendAsync(sender, dm, ct, new Mentions { UserIds = { carol.ToString("D") }, Everyone = true }, $"<@{carol:D}> <@everyone>");
        Assert.True(await node.App.Services.GetRequiredService<ISessionRevoker>().RevokeSessionAsync(reader.SessionId, SessionRevocationReason.SignOut, ct));
        await ExpectAsync(
            http.PostAsJsonAsync("/api/v1/push/notification", new { kind = "message", conversationId = dm.ToString("D"), messageId = live.ToString("D") }, ct),
            401,
            null);
    }

    private static object WithEndpoint(TestBrowser browser, string endpoint) => new
    {
        endpoint,
        p256dh = System.Buffers.Text.Base64Url.EncodeToString(browser.P256dh),
        auth = System.Buffers.Text.Base64Url.EncodeToString(browser.Auth),
    };

    private static async Task ExpectAsync(Task<HttpResponseMessage> request, int status, string? code)
    {
        using HttpResponseMessage response = await request;
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(status == (int)response.StatusCode, $"expected {status}, got {(int)response.StatusCode}: {text}");
        if (code is not null)
        {
            Assert.Contains($"\"code\":\"{code}\"", text, StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// M5 (K4, §1.3 line 10 a): with push off, nothing of push runs: no rule job is written, no message is read for it, no
/// transport is asked (the test's transport fails the test if it is), and a subscription is refused. Own database.
/// </summary>
public sealed class PushOffTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task With_push_off_no_request_can_be_made_and_nothing_is_queued()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;
        var transport = new TripwireTransport();
        await using PushTestNode node = await PushTestNode.StartAsync(fixture, "api", pushOn: false, transport, new FakeWebPushKeyStore());
        Guid[] users = await fixture.CreateUsersAsync(2, "push-off-", ct);
        Guid dm = (await fixture.Resolve<IConversationWriter>().CreateDmAsync(users[0], users[1], ct)).Conversation!.Id;

        // A subscription that exists anyway (written before push was turned off).
        IssuedSession bob = await node.IssueAsync(users[1], ct);
        using var browser = new TestBrowser("off");
        await PushTestNode.ExecuteAsync(
            fixture,
            "INSERT INTO web_push_subscriptions (id, user_id, session_id, endpoint, p256dh, auth, registered_at) VALUES (NEWID(), @u, @s, @e, @k, @a, SYSUTCDATETIME());",
            ct,
            new SqlParameter("@u", users[1]),
            new SqlParameter("@s", bob.SessionId),
            new SqlParameter("@e", System.Data.SqlDbType.VarChar) { Value = browser.Endpoint },
            new SqlParameter("@k", browser.P256dh),
            new SqlParameter("@a", browser.Auth));

        await using RealtimeTestClient alice = await node.ConnectAsync((await node.IssueAsync(users[0], ct)).Token, ct);
        await PushTestNode.SendAsync(alice, dm, ct);
        await Task.Delay(TimeSpan.FromSeconds(4), ct);

        Assert.Equal(0, transport.Calls);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM jobs WHERE type = 'push-rule';", ct));
        using HttpClient http = node.Http(bob.Token);
        using HttpResponseMessage refused = await http.PutAsJsonAsync("/api/v1/push/web", browser.Body, ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("\"code\":\"push_disabled\"", await refused.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Null(await node.App.Services.GetRequiredService<Yanki.Push.PushAvailability>().GetAnnouncedPublicKeyAsync(ct));
    }

    private sealed class TripwireTransport : IPushTransport
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<PushDelivery> SendAsync(PushRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException("Push is off: no request may be made.");
        }
    }
}
