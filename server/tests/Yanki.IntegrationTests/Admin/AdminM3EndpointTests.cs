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

    /// <summary>All fifteen M3 admin routes, with a body a real admin would send.</summary>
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
    }

    /// <summary>
    /// <c>/teams</c>: the interface is not registered. The message removal: the real M2 <c>ChatCommands</c> is registered
    /// but still has the interface's default body for <c>RemoveAsOrgAdminAsync</c> (until m3-chat).
    /// </summary>
    [Theory]
    [InlineData("GET", "/api/v1/admin/teams")]
    [InlineData("DELETE", $"/api/v1/admin/conversations/{Id}/messages/{Id}")]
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

    private readonly YankiApplicationFactory _factory = new();
    private readonly WebApplicationFactory<Yanki.Server.Program> _host;
    private readonly AdminLookup _admins = new();
    private int _calls;

    public AdminM3Host()
    {
        _admins.Add(AnyAdmin);
        Moderation = new FakeModeration(this);
        Chat = new FakeChatCommands(this);
        _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            Common(services);
            Replace<IClusterNodeRegistry>(services, new FakeNodes(this));
            Replace<IOperationsReader>(services, new FakeOperations(this));
            Replace<ISearchNodeStatusStore>(services, new FakeSearchStatus(this));
            Replace<ITeamModeration>(services, Moderation);
            Replace<IChatCommands>(services, Chat);
        }));
    }

    /// <summary>Calls that reached any fake store.</summary>
    public int Calls => Volatile.Read(ref _calls);

    internal FakeModeration Moderation { get; }

    internal FakeChatCommands Chat { get; }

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

    public Task<IReadOnlyList<LossAuditDayRow>> ReadLossAuditDayAsync(DateOnly day, CancellationToken cancellationToken)
    {
        host.Called();
        return Task.FromResult<IReadOnlyList<LossAuditDayRow>>([]);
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

    public Task<ModerationResult> SetChannelArchivedAsync(Guid actorId, Guid channelId, bool archived, CancellationToken cancellationToken) =>
        Write("conversation.archive", actorId, channelId, Guid.Empty);

    public Task<ModerationResult> RemoveChannelMemberAsync(Guid actorId, Guid channelId, Guid userId, CancellationToken cancellationToken) =>
        Write("conversation.member_remove", actorId, channelId, userId);

    public Task<ModerationResult> RemoveTeamMemberAsync(Guid actorId, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        Write("team.member_remove", actorId, teamId, userId);

    public Task<ModerationResult> AssignTeamOwnerAsync(Guid actorId, Guid teamId, Guid userId, CancellationToken cancellationToken) =>
        Write("team.owner_assign", actorId, teamId, userId);

    private Task<ModerationResult> Write(string action, Guid actor, Guid target, Guid user)
    {
        host.Called();
        _writes.Enqueue((action, actor, target, user));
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

    public ValueTask<DeleteOutcome> RemoveAsOrgAdminAsync(Guid adminId, Guid conversationId, Guid messageId, CancellationToken cancellationToken)
    {
        host.Called();
        _removals.Enqueue((adminId, conversationId, messageId));
        return ValueTask.FromResult(new DeleteOutcome(ChatCommandStatus.Ok, messageId, Rev: 7, DeletedByModerator: true));
    }
}
