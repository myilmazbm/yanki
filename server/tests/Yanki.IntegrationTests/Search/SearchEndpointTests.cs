using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// <c>GET /api/v1/search</c> on the real host (roles api and search, no mesh: the in-process path through the same request
/// handler a search node runs), with the authorization read and the index replaced by fakes. What is pinned: the order of
/// the answers (docs/protocol.md "Arama (M3)"), that the scopes are read for every request and are the only thing the
/// index is asked about, the page's shape, and that a slow or absent index gives 503 within the deadline.
/// </summary>
public sealed class SearchEndpointTests : IClassFixture<SearchEndpointTests.Host>
{
    private const int QueryTimeoutMs = 400;

    private readonly Host _host;

    public SearchEndpointTests(Host host) => _host = host;

    [Fact]
    public async Task Format_then_counts_then_budget_then_membership()
    {
        Guid user = Guid.CreateVersion7();
        Guid conversation = Guid.CreateVersion7();
        _host.Scopes.Set(user, new SearchScopeRead([new SearchScope(conversation, 1, 10)], true, false));
        using HttpClient client = _host.Client(user);
        string seventeen = string.Join(' ', Enumerable.Range(0, 17).Select(static i => $"t{i}"));
        string twentyOneSenders = string.Concat(Enumerable.Range(0, 21).Select(static _ => $"&from={Guid.CreateVersion7():D}"));
        int readsBefore = _host.Scopes.Calls;

        // Format: 400, whatever the counts say.
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&from=not-an-id"));
        Assert.Equal(400, await StatusAsync(client, $"/api/v1/search?q={seventeen}&from=not-an-id"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&in=x"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&after=2026-11-30T10:00:00"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&limit=51"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&limit=0"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&cursor=a%2Bb"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&cursor=abcde"));
        Assert.Equal(400, await StatusAsync(client, $"/api/v1/search?q=a&cursor={new string('A', SearchOptions.MaxCursorLength + 4)}"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=%20%22%22%20"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search"));

        // Lengths and counts: 422.
        Assert.Equal(422, await StatusAsync(client, $"/api/v1/search?q={seventeen}"));
        Assert.Equal(422, await StatusAsync(client, $"/api/v1/search?q={new string('x', SearchQueryText.MaxLength + 1)}"));
        Assert.Equal(422, await StatusAsync(client, $"/api/v1/search?q=a{twentyOneSenders}"));

        // Nothing above spent the bucket or read a scope.
        Assert.Equal(readsBefore, _host.Scopes.Calls);

        // The bucket (burst 3 here) before membership: a non-member's request spends it too and learns nothing.
        Guid stranger = Guid.CreateVersion7();
        Assert.Equal(404, await StatusAsync(client, $"/api/v1/search?q=a&in={stranger:D}"));
        Assert.Equal(200, await StatusAsync(client, "/api/v1/search?q=a"));
        Assert.Equal(200, await StatusAsync(client, $"/api/v1/search?in={conversation:D}"));
        using HttpResponseMessage limited = await client.GetAsync(new Uri($"/api/v1/search?q=a&in={stranger:D}", UriKind.Relative));
        Assert.Equal(429, (int)limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(readsBefore + 3, _host.Scopes.Calls);
    }

    [Fact]
    public async Task Scope_limit_and_nothing_visible_are_answered_without_asking_the_index()
    {
        Guid crowded = Guid.CreateVersion7();
        Guid empty = Guid.CreateVersion7();
        _host.Scopes.Set(crowded, new SearchScopeRead([], true, TooMany: true));
        _host.Scopes.Set(empty, new SearchScopeRead([], true, false));
        int asked = _host.Index.Queries.Count;

        using HttpClient crowdedClient = _host.Client(crowded);
        Assert.Equal(422, await StatusAsync(crowdedClient, "/api/v1/search?q=a"));

        using HttpClient emptyClient = _host.Client(empty);
        using HttpResponseMessage response = await emptyClient.GetAsync(new Uri("/api/v1/search?q=a", UriKind.Relative));
        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal("""{"results":[]}""", await response.Content.ReadAsStringAsync());

        Assert.Equal(asked, _host.Index.Queries.Count);
    }

    [Fact]
    public async Task The_index_gets_this_requests_scopes_and_the_page_comes_back_in_the_protocols_shape()
    {
        Guid user = Guid.CreateVersion7();
        Guid general = Guid.CreateVersion7();
        Guid late = Guid.CreateVersion7();
        Guid sender = Guid.CreateVersion7();
        _host.Scopes.Set(user, new SearchScopeRead([new SearchScope(general, 1, 40), new SearchScope(late, 11, 12)], true, false));

        Guid root = Guid.CreateVersion7();
        Guid reply = Guid.CreateVersion7();
        var created = new DateTime(2026, 11, 30, 9, 15, 0, 123, DateTimeKind.Utc);
        byte[] next = [0xfb, 0xff, 0x01];
        _host.Index.Answer = q => q.Scopes.Any(s => s.ConversationId == general)
            ? new SearchIndexPage(
                SearchIndexStatus.Ok,
                [
                    new SearchHitRecord(reply, general, 42, sender, created, root, "görüşme notları", [new SearchHighlight(0, 7)]),
                    new SearchHitRecord(Guid.CreateVersion7(), late, 3, sender, created, null, "below the frontier", []),
                    new SearchHitRecord(Guid.CreateVersion7(), Guid.CreateVersion7(), 5, sender, created, null, "not a scope", []),
                ],
                next)
            : new SearchIndexPage(SearchIndexStatus.Ok, [], ReadOnlyMemory<byte>.Empty);

        using HttpClient client = _host.Client(user);
        using HttpResponseMessage response = await client.GetAsync(new Uri(
            $"/api/v1/search?q=g%C3%B6r%C3%BC%C5%9Fme&from={sender:D}&from={sender:D}&after=2026-11-30T12:00:00.0005%2B03:00&before=2026-12-01T00:00:00Z&limit=5&cursor=AQID",
            UriKind.Relative));
        string body = await response.Content.ReadAsStringAsync();
        Assert.Equal(200, (int)response.StatusCode);

        SearchIndexQuery seen = _host.Index.Queries.Last();
        Assert.Equal("görüşme", seen.Text);
        Assert.Equal([new SearchScope(general, 1, 40), new SearchScope(late, 11, 12)], seen.Scopes);
        Assert.Equal([sender], seen.SenderIds);
        Assert.Equal(5, seen.Limit);
        Assert.Equal(new DateTime(2026, 11, 30, 9, 0, 0, 1, DateTimeKind.Utc), seen.After); // rounded up to the millisecond
        Assert.Equal(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), seen.Before);
        Assert.Equal([1, 2, 3], seen.Cursor.ToArray());

        // Hits outside the scopes read for this request never leave the api node.
        JsonElement root0 = JsonDocument.Parse(body).RootElement;
        JsonElement hit = Assert.Single(root0.GetProperty("results").EnumerateArray());
        Assert.Equal(reply.ToString("D"), hit.GetProperty("messageId").GetString());
        Assert.Equal(general.ToString("D"), hit.GetProperty("conversationId").GetString());
        Assert.Equal("42", hit.GetProperty("seq").GetString());
        Assert.Equal(sender.ToString("D"), hit.GetProperty("senderId").GetString());
        Assert.Equal(root.ToString("D"), hit.GetProperty("parentId").GetString());
        Assert.Equal("2026-11-30T09:15:00.123Z", hit.GetProperty("createdAt").GetString());
        Assert.Equal("görüşme notları", hit.GetProperty("snippet").GetString());
        Assert.Equal("""[{"start":0,"end":7}]""", hit.GetProperty("highlights").GetRawText());
        Assert.Equal("-_8B", root0.GetProperty("nextCursor").GetString());

        // Every page reads the scopes again: a membership gone since the first page is gone from the next.
        int reads = _host.Scopes.Calls;
        _host.Scopes.Set(user, new SearchScopeRead([new SearchScope(late, 11, 12)], true, false));
        using HttpResponseMessage second = await client.GetAsync(new Uri("/api/v1/search?q=x&cursor=-_8B", UriKind.Relative));
        Assert.Equal(200, (int)second.StatusCode);
        Assert.Equal(reads + 1, _host.Scopes.Calls);
        Assert.Equal([new SearchScope(late, 11, 12)], _host.Index.Queries.Last().Scopes);
        Assert.Equal("""{"results":[]}""", await second.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// M4 (m4-search-files): <c>has=file</c> is a filter (alone it is a query, any other value is 400) that reaches the
    /// index, and a hit's files come back with their name ranges; a hit without files has no <c>attachments</c> at all.
    /// </summary>
    [Fact]
    public async Task Has_file_reaches_the_index_and_a_hits_files_come_back_with_their_name_ranges()
    {
        Guid user = Guid.CreateVersion7();
        Guid conversation = Guid.CreateVersion7();
        Guid sender = Guid.CreateVersion7();
        _host.Scopes.Set(user, new SearchScopeRead([new SearchScope(conversation, 1, 10)], true, false));
        var created = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        Guid file = Guid.CreateVersion7();
        _host.Index.Answer = q => q.Scopes.Any(s => s.ConversationId == conversation)
            ? new SearchIndexPage(
                SearchIndexStatus.Ok,
                [
                    new SearchHitRecord(file, conversation, 2, sender, created, null, string.Empty, [], [
                        new SearchAttachment("rapor_2024.final.xlsx", "application/vnd.ms-excel", 5_000_000_000, [new SearchHighlight(11, 16)]),
                        new SearchAttachment("ek.pdf", "application/pdf", 7, []),
                    ]),
                    new SearchHitRecord(Guid.CreateVersion7(), conversation, 1, sender, created, null, "final", [new SearchHighlight(0, 5)]),
                ],
                ReadOnlyMemory<byte>.Empty)
            : new SearchIndexPage(SearchIndexStatus.Ok, [], ReadOnlyMemory<byte>.Empty);
        using HttpClient client = _host.Client(user);

        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&has="));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&has=File"));
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?has=link"));

        using HttpResponseMessage alone = await client.GetAsync(new Uri("/api/v1/search?has=file", UriKind.Relative));
        Assert.Equal(200, (int)alone.StatusCode);
        Assert.True(_host.Index.Queries.Last().HasFile);
        Assert.Equal(string.Empty, _host.Index.Queries.Last().Text);

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/v1/search?q=final", UriKind.Relative));
        Assert.False(_host.Index.Queries.Last().HasFile);
        JsonElement[] hits = [.. JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("results").EnumerateArray()];
        Assert.Equal(
            """[{"name":"rapor_2024.final.xlsx","mediaType":"application/vnd.ms-excel","size":"5000000000","highlights":[{"start":11,"end":16}]},{"name":"ek.pdf","mediaType":"application/pdf","size":"7","highlights":[]}]""",
            hits[0].GetProperty("attachments").GetRawText());
        Assert.Equal(string.Empty, hits[0].GetProperty("snippet").GetString());
        Assert.False(hits[1].TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task A_refused_cursor_is_400_and_a_missing_or_slow_index_is_503_within_the_deadline()
    {
        Guid user = Guid.CreateVersion7();
        Guid conversation = Guid.CreateVersion7();
        _host.Scopes.Set(user, new SearchScopeRead([new SearchScope(conversation, 1, 1)], true, false));
        Guid other = Guid.CreateVersion7();
        _host.Scopes.Set(other, new SearchScopeRead([new SearchScope(conversation, 1, 1)], true, false));
        using HttpClient client = _host.Client(user);
        using HttpClient otherClient = _host.Client(other);

        _host.Index.Answer = q => q.Cursor.IsEmpty
            ? new SearchIndexPage(SearchIndexStatus.Ok, [], ReadOnlyMemory<byte>.Empty)
            : new SearchIndexPage(SearchIndexStatus.InvalidCursor, [], ReadOnlyMemory<byte>.Empty);
        Assert.Equal(400, await StatusAsync(client, "/api/v1/search?q=a&cursor=AAAA"));

        _host.Index.Ready = false;
        try
        {
            Assert.Equal(503, await StatusAsync(client, "/api/v1/search?q=a"));
        }
        finally
        {
            _host.Index.Ready = true;
        }

        _host.Index.Delay = TimeSpan.FromSeconds(30);
        try
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal(503, await StatusAsync(otherClient, "/api/v1/search?q=a"));
            Assert.InRange(watch.ElapsedMilliseconds, QueryTimeoutMs - 50, QueryTimeoutMs + 5_000);
        }
        finally
        {
            _host.Index.Delay = TimeSpan.Zero;
        }
    }

    private static async Task<int> StatusAsync(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative));
        return (int)response.StatusCode;
    }

    /// <summary>The real host with fakes behind the two seams of the search path.</summary>
    public sealed class Host : IDisposable
    {
        private readonly YankiApplicationFactory _factory = new();
        private readonly WebApplicationFactory<Yanki.Server.Program> _app;

        public Host()
        {
            _app = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                ChatHostFixture.UseHeaderSessions(services);
                SearchRoleWithoutNode.Apply(services);
                services.RemoveAll<ISearchScopeReader>();
                services.AddSingleton<ISearchScopeReader>(Scopes);
                services.RemoveAll<ISearchIndexProvider>();
                services.AddSingleton<ISearchIndexProvider>(Index);
                services.Configure<SearchOptions>(static o =>
                {
                    o.RequestsPerSecond = 0.1;
                    o.Burst = 3;
                    o.QueryTimeoutMs = QueryTimeoutMs;
                });
            }));
        }

        internal FakeScopeReader Scopes { get; } = new();

        internal FakeSearchIndex Index { get; } = new();

        public HttpClient Client(Guid userId)
        {
            HttpClient client = _app.CreateClient();
            client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{userId:D};0");
            return client;
        }

        public void Dispose()
        {
            _app.Dispose();
            _factory.Dispose();
        }
    }
}
