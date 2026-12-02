using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Ids;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;
using Yanki.Realtime.Configuration;
using Yanki.Realtime.Hub.Inbound;

namespace Yanki.IntegrationTests.Chat;

/// <summary>
/// The chat HTTP API and use cases through the real host (docs/protocol.md "HTTP API (M2)", "Üye olmayana
/// yanıt", "Hata eşlemesi"), over the in-memory store. The happy paths are also pinned by the M2 fixtures on the
/// SQL-backed host (Yanki.ContractTests ContractFlowTests); these tests pin the orderings and answers that a fixture run would not single out.
/// </summary>
public sealed class ChatEndpointTests(ChatHostFixture host) : IClassFixture<ChatHostFixture>
{
    private const string NotFoundBody = """{"title":"Not Found","status":404,"code":"not_found"}""";
    private const string BadRequestBody = """{"title":"Bad Request","status":400,"code":"bad_request"}""";

    private InMemoryChatStore Store => host.Store;

    [Fact]
    public async Task A_non_member_gets_exactly_the_answer_for_a_missing_conversation_on_every_path()
    {
        Guid alice = Store.AddUser();
        Guid bob = Store.AddUser();
        Guid carol = Store.AddUser();
        Guid group = Store.AddConversation(ConversationType.Group, "Ekip", alice, bob);
        Guid missing = UuidV7.Shared.Next();
        using HttpClient client = host.Client(carol);

        // Every HTTP path, for the existing conversation and for one that does not exist; and the same answer
        // for a path id that is not an id at all.
        string[] ids = [group.ToString("D"), missing.ToString("D"), "not-a-uuid"];
        (string Method, string Path, string? Body)[] requests =
        [
            ("GET", "/api/v1/conversations/{0}/messages", null),
            ("GET", "/api/v1/conversations/{0}/messages?afterSeq=0", null),
            ("GET", "/api/v1/conversations/{0}/messages?beforeSeq=5&limit=10", null),
            ("GET", "/api/v1/conversations/{0}/changes?sinceRev=0", null),
            ("GET", "/api/v1/conversations/{0}/members", null),
            ("POST", "/api/v1/conversations/{0}/members", $$"""{"userIds":["{{carol:D}}"]}"""),
            ("POST", "/api/v1/conversations/{0}/members", "not json"),
            ("POST", "/api/v1/conversations/{0}/members", """{"userIds":"x"}"""),
            ("DELETE", $"/api/v1/conversations/{{0}}/members/{bob:D}", null),
            ("DELETE", $"/api/v1/conversations/{{0}}/members/{carol:D}", null),
            ("DELETE", "/api/v1/conversations/{0}/members/not-a-uuid", null),
        ];

        foreach ((string method, string path, string? body) in requests)
        {
            foreach (string id in ids)
            {
                ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, method, string.Format(System.Globalization.CultureInfo.InvariantCulture, path, id), body);
                Assert.True(answer.Status == 404 && answer.Body == NotFoundBody, $"{method} {path} with {id}: {answer.Status} {answer.Body}");
            }
        }

        // A malformed query is refused before the conversation is looked at: the same 400 for all three.
        foreach (string id in ids)
        {
            ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{id}/changes");
            Assert.Equal((400, BadRequestBody), (answer.Status, answer.Body));
        }

        ChatHttpAnswer sync = await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/sync");
        Assert.Equal(0, sync.Json.GetProperty("conversations").GetArrayLength());

        // The WebSocket operations and the authorization of resume and focus: the same outcome, nothing spent.
        IChatCommands commands = host.Services.GetRequiredService<IChatCommands>();
        IAuthz authz = host.Services.GetRequiredService<IAuthz>();
        var principal = new SessionPrincipal(Guid.NewGuid(), carol, "corp.example", null, "Carol", IsOrgAdmin: false);
        foreach (Guid conversation in new[] { group, missing })
        {
            Assert.Equal(ChatCommandStatus.NotFound, (await commands.SendAsync(new SendCommand(carol, conversation, UuidV7.Shared.Next(), "hi", null), CancellationToken.None)).Status);
            Assert.Equal(ChatCommandStatus.NotFound, (await commands.DeleteAsync(new DeleteCommand(carol, conversation, UuidV7.Shared.Next()), CancellationToken.None)).Status);
            Assert.Equal(new MarkReadOutcome(ChatCommandStatus.NotFound), await commands.MarkReadAsync(new MarkReadCommand(carol, conversation, 1), CancellationToken.None));
            foreach (ConversationAction action in Enum.GetValues<ConversationAction>())
            {
                Assert.False(await authz.IsAllowedAsync(principal, action, conversation, CancellationToken.None));
            }
        }

        using HttpClient member = host.Client(alice);
        ChatHttpAnswer page = await ChatHttpAnswer.SendAsync(member, "GET", $"/api/v1/conversations/{group:D}/messages");
        Assert.Equal("0", page.Json.GetProperty("rangeTo").GetString());
        Assert.DoesNotContain(Store.Events, e => e.ConversationId == group);
    }

    [Fact]
    public async Task Creating_a_dm_is_idempotent_and_only_a_new_dm_announces_itself()
    {
        Guid alice = Store.AddUser();
        Guid bob = Store.AddUser();
        Guid inactive = Store.AddUser(active: false);
        using HttpClient asAlice = host.Client(alice);
        using HttpClient asBob = host.Client(bob);

        ChatHttpAnswer created = await ChatHttpAnswer.PostAsync(asAlice, "/api/v1/conversations/dm", new { userId = bob });
        ChatHttpAnswer existing = await ChatHttpAnswer.PostAsync(asBob, "/api/v1/conversations/dm", new { userId = alice });

        Assert.Equal(201, created.Status);
        Assert.Equal(200, existing.Status);
        JsonElement row = created.Json.GetProperty("conversation");
        string id = row.GetProperty("id").GetString()!;
        Assert.Equal(id, existing.Json.GetProperty("conversation").GetProperty("id").GetString());
        Assert.Equal(bob.ToString("D"), row.GetProperty("dmPeerId").GetString());
        Assert.Equal(alice.ToString("D"), existing.Json.GetProperty("conversation").GetProperty("dmPeerId").GetString());
        Assert.Equal(("dm", "1", "0"), (row.GetProperty("type").GetString(), row.GetProperty("membersRev").GetString(), row.GetProperty("lastSeq").GetString()));
        Assert.False(row.TryGetProperty("title", out _));
        Assert.False(row.TryGetProperty("lastMessageAt", out _));

        ConversationCreatedEvent announced = Assert.Single(Store.Events.OfType<ConversationCreatedEvent>(), e => e.ConversationId == Guid.Parse(id));
        Assert.Equal(1, announced.MembersRev);
        Assert.Equal(new[] { alice, bob }.Order(), announced.MemberUserIds.Order());

        Assert.Equal(400, (await ChatHttpAnswer.PostAsync(asAlice, "/api/v1/conversations/dm", new { userId = alice })).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(asAlice, "POST", "/api/v1/conversations/dm", """{"userId":"00000000-0000-0000-0000-000000000000"}""")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(asAlice, "POST", "/api/v1/conversations/dm", "[]")).Status);
        Assert.Equal(NotFoundBody, (await ChatHttpAnswer.PostAsync(asAlice, "/api/v1/conversations/dm", new { userId = inactive })).Body);
        Assert.Equal(NotFoundBody, (await ChatHttpAnswer.PostAsync(asAlice, "/api/v1/conversations/dm", new { userId = UuidV7.Shared.Next() })).Body);
    }

    [Fact]
    public async Task Group_creation_checks_in_protocol_order_and_a_repeat_returns_the_first_group()
    {
        Guid alice = Store.AddUser();
        Guid bob = Store.AddUser();
        using HttpClient client = host.Client(alice);
        Guid key = UuidV7.Shared.Next();

        // Title over 5 code points (the fixture's cap): 6 emoji are 12 UTF-16 units but 6 code points.
        Assert.Equal(422, (await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = key, memberUserIds = new[] { bob }, title = "\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600" })).Status);
        Assert.Equal(201, (await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = UuidV7.Shared.Next(), memberUserIds = Array.Empty<Guid>(), title = "\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600" })).Status);

        // The cap is checked on the list length before any user is looked up: unknown users, still 422.
        Guid[] tooMany = [bob, bob, alice, UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next(), UuidV7.Shared.Next()];
        Assert.Equal(422, (await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = UuidV7.Shared.Next(), memberUserIds = tooMany })).Status);
        Assert.Equal(404, (await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = UuidV7.Shared.Next(), memberUserIds = new[] { bob, UuidV7.Shared.Next() } })).Status);

        foreach (string malformed in new[] { """{"memberUserIds":[]}""", $$"""{"requestId":"{{key:D}}"}""", $$"""{"requestId":"{{key:D}}","memberUserIds":["x"]}""", $$"""{"requestId":"{{key:D}}","memberUserIds":[],"title":""}""", $$"""{"requestId":"{{key:D}}","memberUserIds":[],"title":3}""" })
        {
            ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "POST", "/api/v1/conversations/group", malformed);
            Assert.Equal((400, BadRequestBody), (answer.Status, answer.Body));
        }

        ChatHttpAnswer created = await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = key, memberUserIds = new[] { bob, alice, bob }, title = "Proje" });
        ChatHttpAnswer repeat = await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = key, memberUserIds = Array.Empty<Guid>(), title = "Baska" });

        Assert.Equal((201, 200), (created.Status, repeat.Status));
        JsonElement row = repeat.Json.GetProperty("conversation");
        Assert.Equal(created.Json.GetProperty("conversation").GetProperty("id").GetString(), row.GetProperty("id").GetString());
        Assert.Equal(("Proje", "owner", "1"), (row.GetProperty("title").GetString(), row.GetProperty("role").GetString(), row.GetProperty("membersRev").GetString()));
        Guid group = Guid.Parse(row.GetProperty("id").GetString()!);
        Assert.Equal(new[] { alice, bob }.Order(), Assert.Single(Store.Events.OfType<ConversationCreatedEvent>(), e => e.ConversationId == group).MemberUserIds.Order());

        // The creator left: the same key is a group they no longer see.
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "DELETE", $"/api/v1/conversations/{group:D}/members/{alice:D}")).Status);
        Assert.Equal(NotFoundBody, (await ChatHttpAnswer.PostAsync(client, "/api/v1/conversations/group", new { requestId = key, memberUserIds = new[] { bob } })).Body);
    }

    [Fact]
    public async Task Adding_members_checks_membership_and_type_before_the_body_the_bucket_and_the_cap()
    {
        Guid alice = Store.AddUser();
        Guid bob = Store.AddUser();
        Guid carol = Store.AddUser();
        Guid dave = Store.AddUser();
        Guid erin = Store.AddUser();
        Guid group = Store.AddConversation(ConversationType.Group, "Ekip", alice, bob);
        Guid dm = Store.AddConversation(ConversationType.Dm, null, alice, bob);
        await new SendHelper(host).SendAsync(alice, group);
        using HttpClient client = host.Client(alice);
        string members = $"/api/v1/conversations/{group:D}/members";

        Assert.Equal(400, (await ChatHttpAnswer.PostAsync(client, $"/api/v1/conversations/{dm:D}/members", new { userIds = new[] { carol } })).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(client, "POST", members, """{"userIds":["x"]}""")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(client, "POST", members, $$"""{"userIds":["{{carol:D}}"],"includeHistory":"yes"}""")).Status);
        ChatHttpAnswer tooLarge = await ChatHttpAnswer.SendAsync(client, "POST", members, new string(' ', Yanki.Server.Endpoints.Chat.ChatHttp.MaxBodyBytes + 1));
        Assert.Equal((413, "limit_exceeded"), (tooLarge.Status, tooLarge.Json.GetProperty("code").GetString()));

        // Bucket: 5 per minute; the four requests above did not reach it.
        Assert.Equal(422, (await ChatHttpAnswer.PostAsync(client, members, new { userIds = new[] { carol, dave, erin, UuidV7.Shared.Next(), UuidV7.Shared.Next() } })).Status);
        Assert.Equal(404, (await ChatHttpAnswer.PostAsync(client, members, new { userIds = new[] { carol, UuidV7.Shared.Next() } })).Status);
        Assert.Equal(422, (await ChatHttpAnswer.PostAsync(client, members, new { userIds = new[] { carol, dave, erin } })).Status);

        ChatHttpAnswer added = await ChatHttpAnswer.PostAsync(client, members, new { userIds = new[] { carol, carol, bob } });
        Assert.Equal("""{"membersRev":"2","added":["{{carol:D}}"]}""".Replace("{{carol:D}}", carol.ToString("D"), StringComparison.Ordinal), added.Body);
        MembershipChangedEvent change = Assert.Single(Store.Events.OfType<MembershipChangedEvent>(), e => e.ConversationId == group);
        Assert.Equal((2L, carol), (change.MembersRev, Assert.Single(change.AddedUserIds)));
        Assert.Contains((group, 2L), Store.Invalidations);

        Assert.Equal("""{"membersRev":"2","added":[]}""", (await ChatHttpAnswer.PostAsync(client, members, new { userIds = new[] { carol } })).Body);

        ChatHttpAnswer limited = await ChatHttpAnswer.PostAsync(client, members, new { userIds = new[] { dave } });
        Assert.Equal(429, limited.Status);
        Assert.Equal("rate_limited", limited.Json.GetProperty("code").GetString());
        Assert.True(limited.Json.GetProperty("retryAfterMs").GetInt64() > 0);
        Assert.False(string.IsNullOrEmpty(limited.RetryAfter));
        Assert.Single(Store.Events.OfType<MembershipChangedEvent>(), e => e.ConversationId == group);
    }

    [Fact]
    public async Task Only_the_owner_removes_others_and_a_member_may_leave()
    {
        Guid alice = Store.AddUser();
        Guid bob = Store.AddUser();
        Guid carol = Store.AddUser();
        Guid group = Store.AddConversation(ConversationType.Group, "Ekip", alice, bob, carol);
        string path = $"/api/v1/conversations/{group:D}/members";

        Assert.Equal(403, (await ChatHttpAnswer.SendAsync(host.Client(carol), "DELETE", $"{path}/{bob:D}")).Status);
        Assert.Equal("""{"membersRev":"1"}""", (await ChatHttpAnswer.SendAsync(host.Client(alice), "DELETE", $"{path}/not-a-uuid")).Body);
        Assert.Equal("""{"membersRev":"2"}""", (await ChatHttpAnswer.SendAsync(host.Client(alice), "DELETE", $"{path}/{alice:D}")).Body);

        MembershipChangedEvent left = Assert.Single(Store.Events.OfType<MembershipChangedEvent>(), e => e.ConversationId == group);
        Assert.Equal(alice, Assert.Single(left.RemovedUserIds));
    }

    [Theory]
    [InlineData("?afterSeq=1&beforeSeq=5")]
    [InlineData("?limit=0")]
    [InlineData("?limit=101")]
    [InlineData("?limit=abc")]
    [InlineData("?beforeSeq=-1")]
    [InlineData("?afterSeq=1.5")]
    [InlineData("?afterSeq=+1")]
    [InlineData("?afterSeq=99999999999999999999")]
    public async Task A_malformed_history_query_is_bad_request(string query)
    {
        Guid alice = Store.AddUser();
        Guid group = Store.AddConversation(ConversationType.Group, "Ekip", alice);

        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(host.Client(alice), "GET", $"/api/v1/conversations/{group:D}/messages{query}");

        Assert.Equal((400, BadRequestBody), (answer.Status, answer.Body));
    }

    [Fact]
    public async Task Pages_carry_messages_in_their_wire_form()
    {
        Guid alice = Store.AddUser();
        Guid bob = Store.AddUser();
        Guid group = Store.AddConversation(ConversationType.Group, "Ekip", alice, bob);
        var sender = new SendHelper(host);
        SendOutcome first = await sender.SendAsync(alice, group, metadata: """{"k":1}""");
        await sender.SendAsync(alice, group);
        IChatCommands commands = host.Services.GetRequiredService<IChatCommands>();
        Assert.Equal(1, (await commands.DeleteAsync(new DeleteCommand(alice, group, first.MessageId), CancellationToken.None)).Rev);
        using HttpClient client = host.Client(bob);

        JsonElement page = (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{group:D}/messages?limit=1")).Json;
        JsonElement changes = (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{group:D}/changes?sinceRev=0")).Json;

        Assert.Equal(("2", "2", true), (page.GetProperty("rangeFrom").GetString(), page.GetProperty("rangeTo").GetString(), page.GetProperty("hasMore").GetBoolean()));
        JsonElement latest = page.GetProperty("messages")[0];
        Assert.Equal(("2", "hi"), (latest.GetProperty("seq").GetString(), latest.GetProperty("body").GetString()));
        Assert.False(latest.TryGetProperty("rev", out _));
        Assert.False(latest.TryGetProperty("deletedAt", out _));
        Assert.EndsWith("Z", latest.GetProperty("createdAt").GetString(), StringComparison.Ordinal);

        JsonElement deleted = Assert.Single(changes.GetProperty("changes").EnumerateArray());
        Assert.Equal((first.MessageId.ToString("D"), "1", "1"), (deleted.GetProperty("id").GetString(), deleted.GetProperty("seq").GetString(), deleted.GetProperty("rev").GetString()));
        Assert.False(deleted.TryGetProperty("body", out _));
        Assert.False(deleted.TryGetProperty("metadata", out _));
        Assert.True(deleted.TryGetProperty("deletedAt", out _));
        Assert.Equal(("1", "1", false), (changes.GetProperty("rangeFromRev").GetString(), changes.GetProperty("rangeToRev").GetString(), changes.GetProperty("hasMore").GetBoolean()));
    }

    [Fact]
    public async Task A_transient_backend_failure_is_unavailable()
    {
        var store = new InMemoryChatStore();
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> failing = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                ChatHostFixture.UseStore(services, store);
                ChatHostFixture.UseHeaderSessions(services);
            }));
        using HttpClient client = failing.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{UuidV7.Shared.Next():D};0");
        store.Unavailable = true;

        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/sync");

        Assert.Equal((503, """{"title":"Service Unavailable","status":503,"code":"unavailable"}"""), (answer.Status, answer.Body));
    }

    [Fact]
    public async Task The_catch_up_reads_wait_for_the_admission_and_a_full_queue_is_answered_429()
    {
        var store = new InMemoryChatStore();
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> limited = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                ChatHostFixture.UseStore(services, store);
                ChatHostFixture.UseHeaderSessions(services);
                services.Configure<RealtimeOptions>(static o =>
                {
                    o.CatchUpMaxConcurrentReads = 1;
                    o.CatchUpMaxQueuedReads = 1;
                });
            }));
        Guid alice = store.AddUser();
        Guid group = store.AddConversation(ConversationType.Group, "Ekip", alice, store.AddUser());
        using HttpClient client = limited.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{alice:D};0");
        CatchUpAdmission admission = limited.Services.GetRequiredService<CatchUpAdmission>();

        // The node's only slot is taken (a resume read, say): /sync waits for it, holding nothing.
        IDisposable held = (await admission.EnterAsync(CatchUpKind.Resume, CancellationToken.None))!;
        Task<ChatHttpAnswer> waiting = ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/sync");
        while (admission.Queued == 0)
        {
            await Task.Delay(5);
        }

        // One HTTP waiter fills the queue: the next catch-up read is told to come back later; a history page is not admitted.
        using var changes = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/conversations/{group:D}/changes?sinceRev=0");
        using HttpResponseMessage refused = await client.SendAsync(changes);
        Assert.Equal(429, (int)refused.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
        using (JsonDocument body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()))
        {
            Assert.Equal("rate_limited", body.RootElement.GetProperty("code").GetString());
            Assert.Equal(1000, body.RootElement.GetProperty("retryAfterMs").GetInt32());
        }

        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{group:D}/messages")).Status);
        Assert.False(waiting.IsCompleted);

        held.Dispose();
        ChatHttpAnswer synced = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(200, synced.Status);
        Assert.Equal(1, synced.Json.GetProperty("conversations").GetArrayLength());
        Assert.Equal((0, 0), (admission.InFlight, admission.Queued));
    }

    [Fact]
    public async Task A_catch_up_read_waiting_when_the_node_stops_the_admission_is_answered_503()
    {
        var store = new InMemoryChatStore();
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> limited = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                ChatHostFixture.UseStore(services, store);
                ChatHostFixture.UseHeaderSessions(services);
                services.Configure<RealtimeOptions>(static o => o.CatchUpMaxConcurrentReads = 1);
            }));
        Guid alice = store.AddUser();
        using HttpClient client = limited.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{alice:D};0");
        CatchUpAdmission admission = limited.Services.GetRequiredService<CatchUpAdmission>();

        IDisposable held = (await admission.EnterAsync(CatchUpKind.Resume, CancellationToken.None))!;
        Task<ChatHttpAnswer> waiting = ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/sync");
        while (admission.Queued == 0)
        {
            await Task.Delay(5);
        }

        // The stop's cancellation is not the request's: the route answers a transient 503, not an unhandled 500.
        admission.Dispose();
        Assert.Equal(503, (await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        held.Dispose();
    }

    private sealed class SendHelper(ChatHostFixture host)
    {
        public async Task<SendOutcome> SendAsync(Guid sender, Guid conversation, string? metadata = null)
        {
            SendOutcome outcome = await host.Services.GetRequiredService<IChatCommands>()
                .SendAsync(new SendCommand(sender, conversation, UuidV7.Shared.Next(), "hi", metadata), CancellationToken.None);
            Assert.Equal(ChatCommandStatus.Ok, outcome.Status);
            return outcome;
        }
    }
}
