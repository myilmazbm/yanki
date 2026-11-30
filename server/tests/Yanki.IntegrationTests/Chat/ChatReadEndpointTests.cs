using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.Core.Operations;
using Yanki.IntegrationTests.Host;
using AdminHostFixture = Yanki.IntegrationTests.Identity.Admin.AdminHostFixture;

namespace Yanki.IntegrationTests.Chat;

/// <summary>
/// The three M3 reads (thread page, reaction detail, loss-audit digest) through the real host, in the order of
/// docs/m3-plan.md P19 (c) and docs/protocol.md: the request's format and range (<c>400</c>), then the budget where the
/// route has one (<c>429</c>, spent by a non-member too), then one combined read (<c>404</c> or <c>200</c>). The combined
/// read is scripted here (its SQL is m3-message-data's); what is pinned is the endpoint's order, what each answer
/// carries, and that a refused request never reaches the read.
/// </summary>
public sealed class ChatReadEndpointTests(ChatReadEndpointTests.Host host) : IClassFixture<ChatReadEndpointTests.Host>
{
    private const string BadRequestBody = """{"title":"Bad Request","status":400,"code":"bad_request"}""";
    private const string NotFoundBody = """{"title":"Not Found","status":404,"code":"not_found"}""";
    private const string Thumbs = "👍";
    private const string ThumbsQuery = "%F0%9F%91%8D";

    [Fact]
    public async Task The_thread_page_checks_the_query_first_has_no_budget_and_lets_one_read_decide_404()
    {
        Guid user = host.Store.AddUser();
        Guid conversation = UuidV7.Shared.Next();
        Guid root = UuidV7.Shared.Next();
        using HttpClient client = host.Client(user);

        // 400 looks at the request only: the same for any path id, a malformed one included, and nothing is read.
        foreach (string query in new[] { "beforeSeq=5&afterSeq=1", "beforeSeq=-1", "afterSeq=x", "limit=0", "limit=101" })
        {
            foreach (string ids in new[] { $"{conversation:D}/threads/{root:D}", "not-an-id/threads/x" })
            {
                ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{ids}?{query}");
                Assert.True(answer is { Status: 400, Body: BadRequestBody }, $"{query} {ids}: {answer.Status} {answer.Body}");
            }
        }

        Assert.Equal(404, (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/not-an-id/threads/{root:D}")).Status);
        Assert.Empty(host.Reader.Threads);

        // The read's null is every 404 of the protocol; no budget: repeated requests never answer 429.
        host.Reader.Thread = (_, _, _, _) => null;
        for (int i = 0; i < 30; i++)
        {
            ChatHttpAnswer missing = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{conversation:D}/threads/{root:D}");
            Assert.Equal((404, NotFoundBody), (missing.Status, missing.Body));
        }

        // 200: the query as parsed; no root field when the root is invisible; myReactions always written.
        ChatMessageRecord reply = Message(conversation, seq: 9) with { ParentId = root };
        host.Reader.Thread = (_, _, _, _) => new ThreadPage(null, [reply], 9, 12, HasMore: false);
        ChatHttpAnswer page = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/{conversation:D}/threads/{root:D}?afterSeq=8&limit=3");
        Assert.Equal(200, page.Status);
        Assert.False(page.Json.TryGetProperty("root", out _));
        Assert.Equal("{}", page.Json.GetProperty("myReactions").GetRawText());
        Assert.Equal(("9", "12", 1), (page.Json.GetProperty("rangeFrom").GetString(), page.Json.GetProperty("rangeTo").GetString(), page.Json.GetProperty("replies").GetArrayLength()));
        (Guid c, Guid u, Guid r, HistoryQuery q) = host.Reader.Threads.Last();
        Assert.Equal((conversation, user, root, new HistoryQuery(HistoryDirection.After, 8, 3)), (c, u, r, q));
    }

    [Fact]
    public async Task The_reaction_detail_checks_the_query_then_spends_its_budget_for_everyone_then_reads()
    {
        Guid user = host.Store.AddUser();
        Guid conversation = UuidV7.Shared.Next();
        Guid message = UuidV7.Shared.Next();
        string path = $"/api/v1/conversations/{conversation:D}/messages/{message:D}/reactions";
        using HttpClient client = host.Client(user);

        // 400 before the budget: no emoji, an unqualified heart (not in the fully-qualified set), a limit out of range,
        // a cursor that is not one of ours.
        foreach (string query in new[] { string.Empty, "?emoji=%E2%9D%A4", "?emoji=x", $"?emoji={ThumbsQuery}&limit=0", $"?emoji={ThumbsQuery}&limit=201", $"?emoji={ThumbsQuery}&cursor=abc" })
        {
            ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "GET", path + query);
            Assert.True(answer is { Status: 400, Body: BadRequestBody }, $"{query}: {answer.Status} {answer.Body}");
        }

        // The budget (burst 1): the first request, a non-member's, spends it and gets 404 from the read.
        host.Reader.ReactionUsers = (_, _, _, _, _, _) => null;
        Assert.Equal(404, (await ChatHttpAnswer.SendAsync(client, "GET", $"{path}?emoji={ThumbsQuery}")).Status);
        ChatHttpAnswer limited = await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/conversations/not-an-id/messages/x/reactions?emoji={ThumbsQuery}");
        Assert.Equal(429, limited.Status);
        Assert.NotNull(limited.RetryAfter);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(client, "GET", $"{path}?emoji=x")).Status); // the format still comes first
        Assert.Single(host.Reader.ReactionReads);

        // 200 and the cursor: it round-trips to the read, and belongs to this message and emoji only.
        Guid other = host.Store.AddUser();
        using HttpClient second = host.Client(other);
        var position = new ReactionUsersCursor(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), UuidV7.Shared.Next());
        host.Reader.ReactionUsers = (_, _, _, _, _, _) => new ReactionUsersPage([user], position);
        ChatHttpAnswer page = await ChatHttpAnswer.SendAsync(second, "GET", $"{path}?emoji={ThumbsQuery}&limit=1");
        Assert.Equal((200, Thumbs), (page.Status, page.Json.GetProperty("emoji").GetString()));
        string cursor = page.Json.GetProperty("nextCursor").GetString()!;
        (Guid _, Guid _, Guid _, string emoji, ReactionUsersCursor? after, int limit) = host.Reader.ReactionReads.Last();
        Assert.Equal((Thumbs, (ReactionUsersCursor?)null, 1), (emoji, after, limit));

        Guid third = host.Store.AddUser();
        using HttpClient next = host.Client(third);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(next, "GET", $"{path}?emoji=%F0%9F%8E%89&cursor={cursor}")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(next, "GET", $"/api/v1/conversations/{conversation:D}/messages/{UuidV7.Shared.Next():D}/reactions?emoji={ThumbsQuery}&cursor={cursor}")).Status);
        string upper = $"/api/v1/conversations/{conversation:D}/messages/{message.ToString("D").ToUpperInvariant()}/reactions";
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(next, "GET", $"{upper}?emoji={ThumbsQuery}&cursor={cursor}")).Status);
        Assert.Equal((ReactionUsersCursor?)position, host.Reader.ReactionReads.Last().After);
    }

    [Fact]
    public async Task The_audit_digest_checks_the_range_then_its_daily_budget_then_reads_and_reports_only_when_on()
    {
        Guid user = host.Store.AddUser();
        Guid conversation = UuidV7.Shared.Next();
        string path = $"/api/v1/conversations/{conversation:D}/audit";
        using HttpClient client = host.Client(user);

        foreach (string query in new[] { string.Empty, "?fromSeq=1", "?fromSeq=0&toSeq=5", "?fromSeq=6&toSeq=5", "?fromSeq=1&toSeq=1001", "?fromSeq=-1&toSeq=2", "?fromSeq=a&toSeq=2" })
        {
            ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "GET", path + query);
            Assert.True(answer is { Status: 400, Body: BadRequestBody }, $"{query}: {answer.Status} {answer.Body}");
        }

        // 1..1000 is the largest range; the read answers the digest of its rows with the one formula.
        Guid id1 = UuidV7.Shared.Next();
        Guid id3 = UuidV7.Shared.Next();
        AuditRow[] rows = [new(1, id1, 0), new(3, id3, 4)];
        host.Reader.Audit = (_, _, from, _) => new AuditRange(from, 3, 4, rows);
        int before = host.Recorder.Digests.Count;
        ChatHttpAnswer answered = await ChatHttpAnswer.SendAsync(client, "GET", $"{path}?fromSeq=1&toSeq=1000");
        Assert.Equal(200, answered.Status);
        Assert.Equal(
            $$"""{"fromSeq":"1","toSeq":"3","lastRev":"4","count":2,"digest":"{{LossAuditDigest.Compute(rows)}}"}""",
            answered.Body);
        Assert.Equal(before + 1, host.Recorder.Digests.Count);
        Assert.Equal(user, host.Recorder.Digests.Last().UserId);

        // The daily budget (1 here) is spent: 429 before the read, while the format is still checked first.
        int reads = host.Reader.AuditReads;
        Assert.Equal(429, (await ChatHttpAnswer.SendAsync(client, "GET", $"{path}?fromSeq=1&toSeq=2")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(client, "GET", $"{path}?fromSeq=2&toSeq=1")).Status);
        Assert.Equal(reads, host.Reader.AuditReads);

        // A non-member spends the budget too and gets the 404 of a missing conversation; nothing is reported.
        Guid outsider = host.Store.AddUser();
        using HttpClient other = host.Client(outsider);
        host.Reader.Audit = (_, _, _, _) => null;
        ChatHttpAnswer missing = await ChatHttpAnswer.SendAsync(other, "GET", $"{path}?fromSeq=1&toSeq=2");
        Assert.Equal((404, NotFoundBody), (missing.Status, missing.Body));
        Assert.Equal(429, (await ChatHttpAnswer.SendAsync(other, "GET", $"{path}?fromSeq=1&toSeq=2")).Status);
        Assert.Equal(before + 1, host.Recorder.Digests.Count);
    }

    private static ChatMessageRecord Message(Guid conversation, long seq) =>
        new(UuidV7.Shared.Next(), conversation, seq, 0, UuidV7.Shared.Next(), UuidV7.Shared.Next(), "hi", null, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), null);

    /// <summary>The real host over the in-memory store, with the three combined reads scripted and small budgets.</summary>
    public sealed class Host : IDisposable
    {
        private readonly YankiApplicationFactory _factory = new();
        private readonly WebApplicationFactory<Yanki.Server.Program> _host;

        public Host()
        {
            Reader = new ScriptedReader(Store);
            _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                ChatHostFixture.UseStore(services, Store);
                services.RemoveAll<IConversationReader>();
                services.AddSingleton<IConversationReader>(Reader);
                services.RemoveAll<ILossAuditRecorder>();
                services.AddSingleton<ILossAuditRecorder>(Recorder);
                ChatHostFixture.UseHeaderSessions(services);
                services.Configure<ChatOptions>(static options =>
                {
                    options.ReactionDetailRequestsPerMinute = 0.1;
                    options.ReactionDetailBurst = 1;
                    options.LossAuditRequestsPerDay = 1;
                });
            }));
        }

        internal InMemoryChatStore Store { get; } = new();

        internal ScriptedReader Reader { get; }

        internal CountingRecorder Recorder { get; } = new();

        public HttpClient Client(Guid userId)
        {
            HttpClient client = _host.CreateClient();
            client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{userId:D};0");
            return client;
        }

        public void Dispose()
        {
            _host.Dispose();
            _factory.Dispose();
        }
    }

    /// <summary>The M2 reads of the in-memory store; the M3 combined reads answer what the test sets, and are recorded.</summary>
    internal sealed class ScriptedReader(InMemoryChatStore inner) : IConversationReader
    {
        private int _auditReads;

        public Func<Guid, Guid, Guid, HistoryQuery, ThreadPage?> Thread { get; set; } = (_, _, _, _) => null;

        public Func<Guid, Guid, Guid, string, ReactionUsersCursor?, int, ReactionUsersPage?> ReactionUsers { get; set; } = (_, _, _, _, _, _) => null;

        public Func<Guid, Guid, long, long, AuditRange?> Audit { get; set; } = (_, _, _, _) => null;

        public ConcurrentQueue<(Guid Conversation, Guid User, Guid Root, HistoryQuery Query)> Threads { get; } = new();

        public ConcurrentQueue<(Guid Conversation, Guid User, Guid Message, string Emoji, ReactionUsersCursor? After, int Limit)> ReactionReads { get; } = new();

        public int AuditReads => Volatile.Read(ref _auditReads);

        public Task<IReadOnlyList<SyncConversationRecord>> ReadSyncAsync(Guid userId, CancellationToken cancellationToken) => inner.ReadSyncAsync(userId, cancellationToken);

        public Task<HistoryPage?> ReadHistoryAsync(Guid conversationId, Guid userId, HistoryQuery query, CancellationToken cancellationToken) =>
            inner.ReadHistoryAsync(conversationId, userId, query, cancellationToken);

        public Task<ChangesPage?> ReadChangesAsync(Guid conversationId, Guid userId, long sinceRev, int limit, CancellationToken cancellationToken) =>
            inner.ReadChangesAsync(conversationId, userId, sinceRev, limit, cancellationToken);

        public Task<ConversationMembersSnapshot?> ReadMembersAsync(Guid conversationId, CancellationToken cancellationToken) => inner.ReadMembersAsync(conversationId, cancellationToken);

        public Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken cancellationToken) => inner.IsMemberAsync(conversationId, userId, cancellationToken);

        public Task<ThreadPage?> ReadThreadAsync(Guid conversationId, Guid userId, Guid rootId, HistoryQuery query, CancellationToken cancellationToken)
        {
            Threads.Enqueue((conversationId, userId, rootId, query));
            return Task.FromResult(Thread(conversationId, userId, rootId, query));
        }

        public Task<ReactionUsersPage?> ReadReactionUsersAsync(
            Guid conversationId, Guid userId, Guid messageId, string emoji, ReactionUsersCursor? after, int limit, CancellationToken cancellationToken)
        {
            ReactionReads.Enqueue((conversationId, userId, messageId, emoji, after, limit));
            return Task.FromResult(ReactionUsers(conversationId, userId, messageId, emoji, after, limit));
        }

        public Task<AuditRange?> ReadAuditRangeAsync(Guid conversationId, Guid userId, long fromSeq, long toSeq, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _auditReads);
            return Task.FromResult(Audit(conversationId, userId, fromSeq, toSeq));
        }
    }

    /// <summary>A recorder with the loss audit on.</summary>
    internal sealed class CountingRecorder : ILossAuditRecorder
    {
        public bool Enabled => true;

        public ConcurrentQueue<LossAuditSighting> Digests { get; } = new();

        public void Synced(LossAuditSighting sighting)
        {
        }

        public void DigestRequested(LossAuditSighting sighting) => Digests.Enqueue(sighting);

        public void Completed(LossAuditCompletion completion)
        {
        }
    }
}
