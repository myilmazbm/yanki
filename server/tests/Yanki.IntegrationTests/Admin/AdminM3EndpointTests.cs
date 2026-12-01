using Microsoft.AspNetCore.Builder;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.Core.Operations;
using Yanki.Core.Search;
using Yanki.Identity.Authorization;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Admin;

/// <summary>
/// The M3 admin panel endpoints (m3-admin-api) over small fakes of the interfaces other packages implement (no SQL):
/// every route's authorization, its answer to an org admin, K11 (a) in the channel listing, paging and limits, and
/// that moderation writes reach the store as the admin (whose audit row the store writes).
/// </summary>
public sealed class AdminM3EndpointTests(AdminM3Host host) : IClassFixture<AdminM3Host>
{
    private const string Id = "0190f0a1-0000-7000-8000-000000000001";

    /// <summary>All sixteen M3 admin routes, with a body a real admin would send.</summary>
    public static TheoryData<string, string, string?> Routes => new()
    {
        { "GET", "/api/v1/admin/nodes", null },
        { "GET", "/api/v1/admin/search/status", null },
        { "GET", "/api/v1/admin/metrics?name=yanki.chat.send_ms", null },
        { "GET", "/api/v1/admin/metrics/names", null },
        { "GET", "/api/v1/admin/client-errors", null },
        { "GET", "/api/v1/admin/loss-audit?day=2026-11-30", null },
        { "GET", "/api/v1/admin/audit-log", null },
        { "GET", "/api/v1/admin/jobs", null },
        { "GET", "/api/v1/admin/teams", null },
        { "GET", $"/api/v1/admin/teams/{Id}/channels", null },
        { "GET", $"/api/v1/admin/teams/{Id}/members", null },
        { "PUT", $"/api/v1/admin/channels/{Id}/archived", """{"archived":true}""" },
        { "DELETE", $"/api/v1/admin/channels/{Id}/members/{Id}", null },
        { "DELETE", $"/api/v1/admin/teams/{Id}/members/{Id}", null },
        { "PUT", $"/api/v1/admin/teams/{Id}/owner", $$"""{"userId":"{{Id}}"}""" },
        { "DELETE", $"/api/v1/admin/conversations/{Id}/messages/{Id}", null },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_route_answers_401_without_a_session(string method, string path, string? body)
    {
        using HttpClient client = host.Anonymous();
        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, method, path, body);
        Assert.Equal(401, answer.Status);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_route_answers_403_to_a_user_without_the_action_and_reaches_no_store(string method, string path, string? body)
    {
        int before = host.Calls;
        using HttpClient plain = host.Client(Guid.CreateVersion7(), sessionSaysOrgAdmin: false);
        using HttpClient demoted = host.Client(Guid.CreateVersion7(), sessionSaysOrgAdmin: true);

        ChatHttpAnswer plainAnswer = await ChatHttpAnswer.SendAsync(plain, method, path, body);
        ChatHttpAnswer demotedAnswer = await ChatHttpAnswer.SendAsync(demoted, method, path, body);

        Assert.Equal(403, plainAnswer.Status);
        Assert.Equal(403, demotedAnswer.Status);
        Assert.Equal(before, host.Calls);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_route_answers_an_org_admin(string method, string path, string? body)
    {
        using HttpClient admin = host.Admin();
        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(admin, method, path, body);
        Assert.Equal(200, answer.Status);
    }

    [Fact]
    public async Task The_channel_listing_shows_a_private_channel_without_its_topic_or_members()
    {
        using HttpClient admin = host.Admin();
        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/channels");

        Assert.Equal(200, answer.Status);
        JsonElement[] channels = answer.Json.GetProperty("channels").EnumerateArray().ToArray();
        JsonElement general = channels[0];
        JsonElement secret = channels[1];
        Assert.Equal(["id", "teamId", "visibility", "memberCount", "isMember", "topic", "general", "ownerId"], Names(general));
        Assert.Equal(["id", "teamId", "visibility", "memberCount", "isMember", "title", "archived", "ownerId"], Names(secret));
        Assert.Equal("private", secret.GetProperty("visibility").GetString());
        Assert.False(secret.GetProperty("isMember").GetBoolean());
        Assert.Equal(7, secret.GetProperty("memberCount").GetInt32());
        Assert.DoesNotContain(AdminM3Host.SecretTopic, answer.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_next_cursor_comes_back_to_the_store_as_it_left_and_foreign_or_broken_cursors_are_400()
    {
        using HttpClient admin = host.Admin();

        ChatHttpAnswer first = await ChatHttpAnswer.SendAsync(admin, "GET", "/api/v1/admin/teams?limit=1");
        string next = first.Json.GetProperty("nextCursor").GetString()!;
        ChatHttpAnswer second = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams?limit=1&cursor={next}");
        ChatHttpAnswer channels = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/channels");
        string channelCursor = channels.Json.GetProperty("nextCursor").GetString()!;
        ChatHttpAnswer channelsAgain = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/channels?cursor={channelCursor}");

        Assert.Equal(200, second.Status);
        Assert.Equal(AdminM3Host.TeamNext, host.Moderation.LastTeamCursor);
        Assert.Equal(200, channelsAgain.Status);
        Assert.Equal(AdminM3Host.ChannelNext, host.Moderation.LastChannelCursor);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/audit-log?cursor={next}")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", "/api/v1/admin/jobs?cursor=not-a-cursor!")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/client-errors?cursor={new string('A', 1025)}")).Status);
    }

    [Fact]
    public async Task The_member_list_pages_a_team_or_a_public_channel_and_stays_closed_for_a_private_one()
    {
        using HttpClient admin = host.Admin();

        // The team's list: team roles as owner or member; the cursor comes back as it left, bound to its list.
        ChatHttpAnswer team = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/members?limit=1");
        Assert.Equal(200, team.Status);
        Assert.Equal(["owner"], team.Json.GetProperty("members").EnumerateArray().Select(static m => m.GetProperty("role").GetString()));
        string next = team.Json.GetProperty("nextCursor").GetString()!;
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/members?cursor={next}")).Status);
        Assert.Equal((Guid.Parse(Id), (Guid?)null, (Guid?)AdminM3Host.MemberNext), host.Moderation.LastMembers);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/members?channelId={Id}&cursor={next}")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{AdminM3Host.PrivateChannel}/members?cursor={next}")).Status);

        // The documented order: query format (400) before the path id (404).
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", "/api/v1/admin/teams/not-an-id/members?cursor=bad")).Status);
        Assert.Equal(404, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/not-an-id/members?cursor={next}")).Status);

        // A public channel's list: stored channel roles.
        ChatHttpAnswer channel = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/members?channelId={Id}");
        Assert.Equal(["owner"], channel.Json.GetProperty("members").EnumerateArray().Select(static m => m.GetProperty("role").GetString()));

        // K11 (a): a private channel's list is refused with the moderation refusal's one fixed body, nothing of it read.
        ChatHttpAnswer secret = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{Id}/members?channelId={AdminM3Host.PrivateChannel}");
        Assert.Equal(403, secret.Status);
        Assert.DoesNotContain("members", secret.Body, StringComparison.Ordinal);
        host.Moderation.Next = TeamOutcomeStatus.Forbidden;
        ChatHttpAnswer refusedWrite = await ChatHttpAnswer.SendAsync(admin, "PUT", $"/api/v1/admin/channels/{Id}/archived", """{"archived":true}""");
        host.Moderation.Next = TeamOutcomeStatus.Changed;
        Assert.Equal(Shape(refusedWrite), Shape(secret));

        Assert.Equal(404, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/teams/{AdminM3Host.MissingTeam}/members")).Status);
        Assert.Equal(404, (await ChatHttpAnswer.SendAsync(admin, "GET", "/api/v1/admin/teams/not-an-id/members")).Status);
    }

    [Fact]
    public async Task The_loss_audit_report_is_paged_by_a_cursor_bound_to_its_day()
    {
        using HttpClient admin = host.Admin();

        ChatHttpAnswer first = await ChatHttpAnswer.SendAsync(admin, "GET", "/api/v1/admin/loss-audit?day=2026-11-30&limit=1");
        string next = first.Json.GetProperty("nextCursor").GetString()!;
        ChatHttpAnswer second = await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/loss-audit?day=2026-11-30&cursor={next}");

        Assert.Equal(200, second.Status);
        Assert.Equal((new DateOnly(2026, 11, 30), (LossAuditPosition?)AdminM3Host.LossAuditNext, 100), host.Operations.LastLossAudit);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/loss-audit?day=2026-12-01&cursor={next}")).Status);

        // Without a day the cursor's day is read, not the server's today (paging across UTC midnight).
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(admin, "GET", $"/api/v1/admin/loss-audit?cursor={next}")).Status);
        Assert.Equal(new DateOnly(2026, 11, 30), host.Operations.LastLossAudit.Day);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(admin, "GET", "/api/v1/admin/loss-audit?limit=501")).Status);
    }

    [Theory]
    [InlineData("/api/v1/admin/client-errors?limit=0")]
    [InlineData("/api/v1/admin/client-errors?limit=501")]
    [InlineData("/api/v1/admin/client-errors?kind=anything")]
    [InlineData("/api/v1/admin/teams?limit=201")]
    [InlineData("/api/v1/admin/metrics")]
    [InlineData("/api/v1/admin/metrics?name=a&limit=10001")]
    [InlineData("/api/v1/admin/metrics?name=a&from=2026-10-01T00:00:00Z&to=2026-11-30T00:00:00Z")]
    [InlineData("/api/v1/admin/metrics/names?from=2026-11-30T00:00:00")]
    [InlineData("/api/v1/admin/loss-audit?day=30.11.2026")]
    [InlineData("/api/v1/admin/audit-log?targetId=x")]
    [InlineData("/api/v1/admin/jobs?state=Pending")]
    [InlineData("/api/v1/admin/teams/0190f0a1-0000-7000-8000-000000000001/members?channelId=x")]
    [InlineData("/api/v1/admin/teams/0190f0a1-0000-7000-8000-000000000001/members?limit=1001")]
    public async Task Malformed_queries_and_limits_out_of_range_are_400_before_any_read(string path)
    {
        using HttpClient admin = host.Admin();
        int before = host.Calls;

        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(admin, "GET", path);

        Assert.Equal(400, answer.Status);
        Assert.Equal(before, host.Calls);
    }

    [Fact]
    public async Task Moderation_writes_reach_the_store_as_the_admin_and_its_refusals_map_to_one_answer_each()
    {
        Guid adminId = Guid.CreateVersion7();
        Guid target = Guid.CreateVersion7();
        using HttpClient admin = host.Admin(adminId);

        ChatHttpAnswer removed = await ChatHttpAnswer.SendAsync(admin, "DELETE", $"/api/v1/admin/teams/{Id}/members/{target}");
        Assert.Equal(200, removed.Status);
        Assert.Equal("{}", removed.Body);
        Assert.Contains(("team.member_remove", adminId, Guid.Parse(Id), target), host.Moderation.Writes);
        Assert.Equal(AdminM3Host.ClientAddress, host.Moderation.LastActor?.IpAddress); // P20 (d): the client address reaches the store

        host.Moderation.Next = TeamOutcomeStatus.NotFound;
        ChatHttpAnswer missing = await ChatHttpAnswer.SendAsync(admin, "DELETE", $"/api/v1/admin/channels/{Id}/members/{target}");
        ChatHttpAnswer malformed = await ChatHttpAnswer.SendAsync(admin, "DELETE", $"/api/v1/admin/channels/not-an-id/members/{target}");
        host.Moderation.Next = TeamOutcomeStatus.UnknownUser;
        ChatHttpAnswer unknownUser = await ChatHttpAnswer.SendAsync(admin, "PUT", $"/api/v1/admin/teams/{Id}/owner", $$"""{"userId":"{{target}}"}""");
        host.Moderation.Next = TeamOutcomeStatus.Forbidden;
        ChatHttpAnswer general = await ChatHttpAnswer.SendAsync(admin, "PUT", $"/api/v1/admin/channels/{Id}/archived", """{"archived":true}""");
        host.Moderation.Next = TeamOutcomeStatus.Changed;
        ChatHttpAnswer badBody = await ChatHttpAnswer.SendAsync(admin, "PUT", $"/api/v1/admin/channels/{Id}/archived", """{"archived":"yes"}""");

        Assert.Equal(404, missing.Status);
        Assert.Equal(Shape(malformed), Shape(missing));
        Assert.Equal(Shape(missing), Shape(unknownUser));
        Assert.Equal(403, general.Status);
        Assert.Equal(400, badBody.Status);
    }

    [Fact]
    public async Task The_admin_message_removal_answers_only_the_rev_and_acts_as_the_admin()
    {
        Guid adminId = Guid.CreateVersion7();
        Guid message = Guid.CreateVersion7();
        using HttpClient admin = host.Admin(adminId);

        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(admin, "DELETE", $"/api/v1/admin/conversations/{Id}/messages/{message}");

        Assert.Equal(200, answer.Status);
        Assert.Equal("""{"rev":"7"}""", answer.Body);
        Assert.Contains((adminId, Guid.Parse(Id), message), host.Chat.Removals);
        Assert.Equal(AdminM3Host.ClientAddress, host.Chat.LastAddress);
    }

    /// <summary>
    /// <c>/teams</c>: the interface is not registered (until m3-teams). The message removal left this list when m3-chat
    /// filled <c>RemoveAsOrgAdminAsync</c>: on the bare host it now answers by the chat rules.
    /// </summary>
    [Theory]
    [InlineData("GET", "/api/v1/admin/teams")]
    public async Task A_route_whose_implementation_is_missing_or_incomplete_answers_501(string method, string path)
    {
        using WebApplicationFactory<Yanki.Server.Program> bare = host.Bare();
        using HttpClient admin = bare.CreateClient();
        admin.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{AdminM3Host.AnyAdmin:D};1");

        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(admin, method, path);

        Assert.Equal(501, answer.Status);
    }

    private static string[] Names(JsonElement element) => element.EnumerateObject().Select(static p => p.Name).ToArray();

    /// <summary>A problem without its per-request <c>traceId</c>.</summary>
    private static string Shape(ChatHttpAnswer answer) =>
        string.Join(',', answer.Json.EnumerateObject().Where(static p => p.Name != "traceId").Select(static p => $"{p.Name}={p.Value}"));
}

/// <summary>The real host with the admin endpoints over fakes of their data interfaces and the header session scheme.</summary>
public sealed class AdminM3Host : IDisposable
{
    /// <summary>The session flag and the store both say org_admin only for ids the fixture made admins (<see cref="Admin"/>).</summary>
    public static readonly Guid AnyAdmin = Guid.CreateVersion7();

    public const string SecretTopic = "topic-of-a-private-channel";

    public static readonly AdminTeamCursor TeamNext = new("team b", Guid.CreateVersion7());

    public static readonly ChannelListCursor ChannelNext = new(false, "secret | channel", Guid.CreateVersion7());

    public static readonly Guid MemberNext = Guid.CreateVersion7();

    /// <summary>The client address every request of this host comes from (TestServer leaves it unset).</summary>
    public const string ClientAddress = "192.0.2.10";

    public static readonly Guid PrivateChannel = Guid.CreateVersion7();

    public static readonly Guid MissingTeam = Guid.CreateVersion7();

    public static readonly LossAuditPosition LossAuditNext = new(Guid.CreateVersion7());

    private readonly YankiApplicationFactory _factory = new();
    private readonly WebApplicationFactory<Yanki.Server.Program> _host;
    private readonly AdminLookup _admins = new();
    private int _calls;

    public AdminM3Host()
    {
        _admins.Add(AnyAdmin);
        Moderation = new FakeModeration(this);
        Chat = new FakeChatCommands(this);
        Operations = new FakeOperations(this);
        _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            Common(services);
            Replace<IClusterNodeRegistry>(services, new FakeNodes(this));
            Replace<IOperationsReader>(services, Operations);
            Replace<ISearchNodeStatusStore>(services, new FakeSearchStatus(this));
            Replace<ITeamModeration>(services, Moderation);
            Replace<IChatCommands>(services, Chat);
        }));
    }

    /// <summary>Calls that reached any fake store.</summary>
    public int Calls => Volatile.Read(ref _calls);

    internal FakeModeration Moderation { get; }

    internal FakeChatCommands Chat { get; }

    internal FakeOperations Operations { get; }

    public HttpClient Anonymous() => _host.CreateClient();

    public HttpClient Client(Guid userId, bool sessionSaysOrgAdmin)
    {
        HttpClient client = _host.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{userId:D};{(sessionSaysOrgAdmin ? 1 : 0)}");
        return client;
    }

    public HttpClient Admin(Guid? userId = null)
    {
        Guid id = userId ?? AnyAdmin;
        _admins.Add(id);
        return Client(id, sessionSaysOrgAdmin: true);
    }

    /// <summary>The same host without the admin data interfaces and with the real <c>IChatCommands</c>.</summary>
    public WebApplicationFactory<Yanki.Server.Program> Bare() =>
        _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            Common(services);
            services.RemoveAll<IOperationsReader>();
            services.RemoveAll<ITeamModeration>();

            // ISearchNodeStatusStore stays: the search node's singletons need it for the host to build at all.
        }));

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
    }

    internal void Called() => Interlocked.Increment(ref _calls);

    private void Common(IServiceCollection services)
    {
        services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(new ClientAddressFilter());
        ChatHostFixture.UseStore(services, new InMemoryChatStore());
        ChatHostFixture.UseHeaderSessions(services);
        services.RemoveAll<IOrgAdminLookup>();
        services.AddSingleton<IOrgAdminLookup>(_admins);
    }

    private static void Replace<T>(IServiceCollection services, T instance)
        where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton(instance);
    }

    private sealed class ClientAddressFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(static (Microsoft.AspNetCore.Http.HttpContext context, Func<Task> inner) =>
            {
                context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(ClientAddress);
                return inner();
            });
            next(app);
        };
    }

    private sealed class AdminLookup : IOrgAdminLookup
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _ids = new();

        public void Add(Guid id) => _ids[id] = true;

        public ValueTask<bool> IsEffectiveOrgAdminAsync(Guid userId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(_ids.ContainsKey(userId));
    }
}

internal sealed class FakeNodes(AdminM3Host host) : IClusterNodeRegistry
{
    public Task UpsertHeartbeatAsync(string nodeId, string hostName, int grpcPort, string version, NodeRole roles, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<IReadOnlyList<ClusterNodeInfo>> ListAliveAsync(TimeSpan? maxAge = null, CancellationToken cancellationToken = default)
    {
        host.Called();
        return Task.FromResult<IReadOnlyList<ClusterNodeInfo>>(
            [new ClusterNodeInfo("node-a", "node-a.corp.example", 7443, "1.0.0", NodeRole.Api | NodeRole.Search, DateTime.UtcNow, DateTime.UtcNow)]);
    }

    public Task<bool> RemoveAsync(string nodeId, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

internal sealed class FakeSearchStatus(AdminM3Host host) : ISearchNodeStatusStore
{
    public Task<IReadOnlyList<SearchNodeStatus>> ReadAllAsync(CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult<IReadOnlyList<SearchNodeStatus>>(
            [new SearchNodeStatus("node-a", true, 10, new SearchFeedPosition(Guid.CreateVersion7(), 3), 120, null, null, null, null, DateTime.UtcNow)]);
    }
}

internal sealed class FakeOperations(AdminM3Host host) : IOperationsReader
{
    public Task<IReadOnlyList<MetricRow>> ReadMetricsAsync(IReadOnlyCollection<string> names, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult<IReadOnlyList<MetricRow>>([new MetricRow(fromUtc, "node-a", names.First(), 1, 2, 2, 2, null, null, null)]);
    }

    public Task<IReadOnlyList<string>> ReadMetricNamesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult<IReadOnlyList<string>>(["yanki.chat.send_ms"]);
    }

    public Task<ClientErrorPage> ReadClientErrorsAsync(ClientErrorFilter filter, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult(new ClientErrorPage([], null));
    }

    public (DateOnly Day, LossAuditPosition? After, int Limit) LastLossAudit { get; private set; }

    public Task<LossAuditPage> ReadLossAuditAsync(DateOnly day, LossAuditPosition? after, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        LastLossAudit = (day, after, limit);
        return Task.FromResult(new LossAuditPage([], AdminM3Host.LossAuditNext));
    }

    public Task<AuditLogPage> ReadAuditLogAsync(AuditLogFilter filter, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult(new AuditLogPage([], new AuditLogPosition(DateTime.UtcNow, Guid.CreateVersion7())));
    }

    public Task<JobPage> ReadJobsAsync(JobState? state, Guid? beforeId, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult(new JobPage([], null));
    }
}

internal sealed class FakeModeration(AdminM3Host host) : ITeamModeration
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string, Guid, Guid, Guid)> _writes = new();

    public TeamOutcomeStatus Next { get; set; } = TeamOutcomeStatus.Changed;

    public AdminTeamCursor? LastTeamCursor { get; private set; }

    public ChannelListCursor? LastChannelCursor { get; private set; }

    public (Guid Team, Guid? Channel, Guid? After) LastMembers { get; private set; }

    public ModerationActor? LastActor { get; private set; }

    public IReadOnlyCollection<(string Action, Guid Actor, Guid Target, Guid User)> Writes => _writes;

    public Task<AdminTeamPage> ListTeamsAsync(AdminTeamCursor? after, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        LastTeamCursor = after;
        return Task.FromResult(new AdminTeamPage([new AdminTeamRecord(Guid.CreateVersion7(), "team a", 0, 3, Guid.CreateVersion7())], AdminM3Host.TeamNext));
    }

    public Task<ChannelPage?> ListChannelsAsync(Guid teamId, ChannelListCursor? after, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        LastChannelCursor = after;
        Guid owner = Guid.CreateVersion7();
        return Task.FromResult<ChannelPage?>(new ChannelPage(
            [
                new ChannelRecord(Guid.CreateVersion7(), teamId, null, "general topic", ChannelVisibility.Public, true, false, owner, 12, false),
                new ChannelRecord(Guid.CreateVersion7(), teamId, "secret", AdminM3Host.SecretTopic, ChannelVisibility.Private, false, true, owner, 7, true),
            ],
            AdminM3Host.ChannelNext));
    }

    public Task<AdminMemberPage> ListMembersAsync(Guid teamId, Guid? channelId, Guid? afterUserId, int limit, CancellationToken cancellationToken)
    {
        host.Called();
        LastMembers = (teamId, channelId, afterUserId);
        if (teamId == AdminM3Host.MissingTeam)
        {
            return Task.FromResult(AdminMemberPage.Of(AdminMemberListStatus.NotFound));
        }

        if (channelId == AdminM3Host.PrivateChannel)
        {
            return Task.FromResult(AdminMemberPage.Of(AdminMemberListStatus.Private));
        }

        AdminMemberRecord member = channelId is null
            ? new AdminMemberRecord(Guid.CreateVersion7(), TeamMemberRole.Owner, null)
            : new AdminMemberRecord(Guid.CreateVersion7(), null, ConversationRole.Owner);
        return Task.FromResult(new AdminMemberPage(AdminMemberListStatus.Ok, [member], AdminM3Host.MemberNext));
    }

    public Task<ModerationResult> SetChannelArchivedAsync(ModerationActor actor, Guid channelId, bool archived, CancellationToken cancellationToken) =>
        Write("conversation.archive", actor, channelId, Guid.Empty);

    public Task<ModerationResult> RemoveChannelMemberAsync(ModerationActor actor, Guid channelId, Guid userId, CancellationToken cancellationToken) =>
        Write("conversation.member_remove", actor, channelId, userId);

    public Task<ModerationResult> RemoveTeamMemberAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        Write("team.member_remove", actor, teamId, userId);

    public Task<ModerationResult> AssignTeamOwnerAsync(ModerationActor actor, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        Write("team.owner_assign", actor, teamId, userId);

    private Task<ModerationResult> Write(string action, ModerationActor actor, Guid target, Guid user)
    {
        host.Called();
        LastActor = actor;
        _writes.Enqueue((action, actor.UserId, target, user));
        return Task.FromResult(new ModerationResult(Next));
    }
}

internal sealed class FakeChatCommands(AdminM3Host host) : IChatCommands
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(Guid, Guid, Guid)> _removals = new();

    public IReadOnlyCollection<(Guid Admin, Guid Conversation, Guid Message)> Removals => _removals;

    public ValueTask<SendOutcome> SendAsync(SendCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<DeleteOutcome> DeleteAsync(DeleteCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();

    public ValueTask<MarkReadOutcome> MarkReadAsync(MarkReadCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();

    public string? LastAddress { get; private set; }

    public ValueTask<DeleteOutcome> RemoveAsOrgAdminAsync(ModerationActor admin, Guid conversationId, Guid messageId, CancellationToken cancellationToken)
    {
        host.Called();
        LastAddress = admin.IpAddress;
        _removals.Enqueue((admin.UserId, conversationId, messageId));
        return ValueTask.FromResult(new DeleteOutcome(ChatCommandStatus.Ok, messageId, Rev: 7, DeletedByModerator: true));
    }
}
