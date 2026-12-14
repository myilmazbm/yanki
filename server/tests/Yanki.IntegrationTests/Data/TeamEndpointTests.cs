using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Teams;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The team and channel routes through the real host and the real SQL (docs/protocol.md "HTTP API (M3)"): what the
/// bodies parse and where in the order a malformed request is answered, the paged list's cursor, and the management
/// bucket's 429. The hub is replaced by a sink that drops events (the hints are pinned by <see cref="TeamStoreTests"/>).
/// </summary>
public sealed class TeamEndpointTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string BadRequest = """{"title":"Bad Request","status":400,"code":"bad_request"}""";
    private const string NotFound = """{"title":"Not Found","status":404,"code":"not_found"}""";

    [RequiresSqlServerFact]
    public async Task Each_route_parses_its_request_and_answers_in_the_protocols_order()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, "http-", CancellationToken.None);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        using var factory = new YankiApplicationFactory();
        using WebApplicationFactory<Yanki.Server.Program> host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            ChatHostFixture.UseHeaderSessions(services);
            Use(services, fixture.Resolve<ITeamStore>());
            Use(services, fixture.Resolve<ITeamAccessReader>());
            Use(services, fixture.Resolve<ITeamModerationStore>());
            Use(services, fixture.Resolve<IConversationReader>());
            Yanki.Server.Endpoints.Meetings.MeetingsRegistration.ReplaceNodeSink(services, new DroppingSink());
            Use<IConversationMembership>(services, new DroppingSink());
        }));
        using HttpClient a = Client(host, alice);
        using HttpClient b = Client(host, bob);
        using HttpClient c = Client(host, carol);

        // Creation: format first; then the team, General's sync row, and 201.
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(a, "POST", "/api/v1/teams", """{"name":"x"}""")));
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(a, "POST", "/api/v1/teams", $$"""{"requestId":"{{Guid.NewGuid()}}","name":""}""")));
        ChatHttpAnswer created = await ChatHttpAnswer.SendAsync(a, "POST", "/api/v1/teams", $$"""{"requestId":"{{Guid.NewGuid()}}","name":"Takim","description":"aciklama"}""");
        Assert.Equal(201, created.Status);
        string team = created.Json.GetProperty("team").GetProperty("id").GetString()!;
        string general = created.Json.GetProperty("team").GetProperty("generalChannelId").GetString()!;
        Assert.Equal("owner", created.Json.GetProperty("team").GetProperty("role").GetString());
        Assert.Equal(general, created.Json.GetProperty("general").GetProperty("id").GetString());

        // Membership comes before the body: an outsider's malformed request is 404, a member's is 400.
        Assert.Equal((404, NotFound), Pair(await ChatHttpAnswer.SendAsync(c, "PATCH", $"/api/v1/teams/{team}", """{"name":""}""")));
        Assert.Equal((404, NotFound), Pair(await ChatHttpAnswer.SendAsync(c, "PATCH", "/api/v1/teams/not-an-id", """{"name":"x"}""")));
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(a, "PATCH", $"/api/v1/teams/{team}", """{"name":""}""")));
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(a, "POST", $"/api/v1/teams/{team}/members", $$"""{"userIds":["{{bob}}"]}""")).Status);
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(a, "PUT", $"/api/v1/teams/{team}/members/{bob}/role", """{"role":"admin"}""")));

        // Channels: visibility is public or private; the list pages with an opaque cursor bound to its team.
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(b, "POST", $"/api/v1/teams/{team}/channels", $$"""{"requestId":"{{Guid.NewGuid()}}","title":"x","visibility":"secret"}""")));
        ChatHttpAnswer cay = await ChatHttpAnswer.SendAsync(b, "POST", $"/api/v1/teams/{team}/channels", $$"""{"requestId":"{{Guid.NewGuid()}}","title":"Çay","visibility":"public"}""");
        Assert.Equal((201, "owner"), (cay.Status, cay.Json.GetProperty("conversation").GetProperty("role").GetString()));
        string channel = cay.Json.GetProperty("conversation").GetProperty("id").GetString()!;
        ChatHttpAnswer first = await ChatHttpAnswer.SendAsync(a, "GET", $"/api/v1/teams/{team}/channels?limit=1");
        Assert.Equal(general, first.Json.GetProperty("channels")[0].GetProperty("id").GetString());
        string cursor = first.Json.GetProperty("nextCursor").GetString()!;
        ChatHttpAnswer second = await ChatHttpAnswer.SendAsync(a, "GET", $"/api/v1/teams/{team}/channels?limit=1&cursor={cursor}");
        Assert.Equal(channel, second.Json.GetProperty("channels")[0].GetProperty("id").GetString());
        Assert.False(second.Json.TryGetProperty("nextCursor", out _));
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(a, "GET", $"/api/v1/teams/{team}/channels?limit=0")));
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(a, "GET", $"/api/v1/teams/{team}/channels?cursor=AAAA")));
        Assert.Equal((404, NotFound), Pair(await ChatHttpAnswer.SendAsync(c, "GET", $"/api/v1/teams/{team}/channels?limit=0")));

        // PATCH: visibility never changes (400); a topic over 1,000 code points is 422; "owner" is not a role one gives.
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(b, "PATCH", $"/api/v1/channels/{channel}", """{"visibility":"private"}""")));
        Assert.Equal(422, (await ChatHttpAnswer.SendAsync(b, "PATCH", $"/api/v1/channels/{channel}", $$"""{"topic":"{{new string('k', 1_001)}}"}""")).Status);
        ChatHttpAnswer patched = await ChatHttpAnswer.SendAsync(a, "PATCH", $"/api/v1/channels/{channel}", """{"topic":"yeni konu"}""");
        Assert.Equal((200, "yeni konu", false), (patched.Status, patched.Json.GetProperty("channel").GetProperty("topic").GetString(), patched.Json.GetProperty("channel").GetProperty("isMember").GetBoolean()));
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(b, "PUT", $"/api/v1/channels/{channel}/members/{alice}/role", """{"role":"owner"}""")));
        Assert.Equal((404, NotFound), Pair(await ChatHttpAnswer.SendAsync(c, "POST", $"/api/v1/channels/{channel}/join")));
        Assert.Equal("2", (await ChatHttpAnswer.SendAsync(a, "POST", $"/api/v1/channels/{channel}/join")).Json.GetProperty("conversation").GetProperty("membersRev").GetString());

        // Settings: a non-member's request is 404 whatever its body; an unknown level is 400; the bucket ends in 429.
        Assert.Equal((404, NotFound), Pair(await ChatHttpAnswer.SendAsync(c, "PUT", $"/api/v1/conversations/{general}/settings", """{"notifyLevel":"loud"}""")));
        Assert.Equal((400, BadRequest), Pair(await ChatHttpAnswer.SendAsync(b, "PUT", $"/api/v1/conversations/{general}/settings", """{"notifyLevel":"loud"}""")));
        int writes = 0;
        ChatHttpAnswer answer;
        do
        {
            answer = await ChatHttpAnswer.SendAsync(b, "PUT", $"/api/v1/conversations/{general}/settings", $$"""{"muted":{{(writes % 2 == 0 ? "true" : "false")}}}""");
            writes++;
        }
        while (answer.Status == 200 && writes < 100);

        Assert.Equal(429, answer.Status);
        Assert.NotNull(answer.RetryAfter);
        Assert.True(writes > 1);
    }

    private static (int, string) Pair(ChatHttpAnswer answer) => (answer.Status, answer.Body);

    private static HttpClient Client(WebApplicationFactory<Yanki.Server.Program> host, Guid userId)
    {
        HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{userId:D};0");
        return client;
    }

    private static void Use<T>(IServiceCollection services, T instance)
        where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(instance);
    }

    private sealed class DroppingSink : IChatEventSink, IConversationMembership
    {
        public ValueTask PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<ConversationMembership?> GetAsync(Guid conversationId, CancellationToken cancellationToken) => ValueTask.FromResult<ConversationMembership?>(null);

        public ValueTask<ConversationMembership?> GetAtLeastAsync(Guid conversationId, long minMembersRev, CancellationToken cancellationToken) => ValueTask.FromResult<ConversationMembership?>(null);

        public ConversationMembership? TryGetCached(Guid conversationId) => null;

        public void Invalidate(Guid conversationId, long membersRev)
        {
        }
    }
}
