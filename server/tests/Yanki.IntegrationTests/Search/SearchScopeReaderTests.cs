using System.Diagnostics;
using Google.Protobuf;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Cluster.V1;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Search;
using Yanki.IntegrationTests.Data;
using Yanki.Realtime.Cluster;
using CoreSearchScope = Yanki.Core.Search.SearchScope;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// The search authorization read against SQL Server (T10, P10, P18 f): memberships and frontiers as SQL has them at the
/// moment of the read, scopes with nothing visible left out, the scope limit, and the <c>in</c> filter's membership.
/// </summary>
public sealed class SearchScopeReaderTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private ISearchScopeReader Reader => fixture.Resolve<ISearchScopeReader>();

    [RequiresSqlServerFact]
    public async Task Scopes_follow_membership_and_visibility_at_the_moment_of_the_read()
    {
        Guid[] users = await fixture.CreateUsersAsync(4, $"scopes-{Guid.NewGuid():N}-", Ct);
        (Guid owner, Guid member, Guid late, Guid outsider) = (users[0], users[1], users[2], users[3]);
        var conversations = fixture.Resolve<IConversationWriter>();
        var writer = fixture.Resolve<IChatMessageWriter>();

        Guid talked = (await conversations.CreateGroupAsync(new GroupCreateRequest(owner, Guid.NewGuid(), [member], "talked"), Ct)).Conversation!.Id;
        Guid quiet = (await conversations.CreateGroupAsync(new GroupCreateRequest(owner, Guid.NewGuid(), [member], "quiet"), Ct)).Conversation!.Id;
        for (int i = 0; i < 3; i++)
        {
            await writer.AppendAsync(new ChatAppendRequest(talked, owner, Guid.NewGuid(), $"m{i}", null), Ct);
        }

        // Joined without history after the last message: a member with nothing visible yet.
        await conversations.AddMembersAsync(talked, owner, [late], includeHistory: false, maxMembers: 250, Ct);

        SearchScopeRead all = await Reader.ReadScopesAsync(member, null, SearchOptions.MaxScopes, Ct);
        Assert.True(all.IsMember);
        Assert.False(all.TooMany);
        Assert.Equal([new CoreSearchScope(talked, 1, 3)], all.Scopes); // the quiet group has nothing visible (last_seq 0)

        SearchScopeRead lateAll = await Reader.ReadScopesAsync(late, null, SearchOptions.MaxScopes, Ct);
        Assert.Empty(lateAll.Scopes);
        SearchScopeRead lateIn = await Reader.ReadScopesAsync(late, talked, SearchOptions.MaxScopes, Ct);
        Assert.True(lateIn.IsMember);
        Assert.Empty(lateIn.Scopes);

        await writer.AppendAsync(new ChatAppendRequest(talked, owner, Guid.NewGuid(), "after", null), Ct);
        Assert.Equal([new CoreSearchScope(talked, 4, 4)], (await Reader.ReadScopesAsync(late, talked, SearchOptions.MaxScopes, Ct)).Scopes);

        SearchScopeRead outsiderIn = await Reader.ReadScopesAsync(outsider, talked, SearchOptions.MaxScopes, Ct);
        Assert.False(outsiderIn.IsMember);
        Assert.Empty(outsiderIn.Scopes);

        // The limit counts memberships, visible or not.
        SearchScopeRead limited = await Reader.ReadScopesAsync(member, null, maxScopes: 1, Ct);
        Assert.True(limited.TooMany);
        Assert.Empty(limited.Scopes);
        Assert.False((await Reader.ReadScopesAsync(member, null, maxScopes: 2, Ct)).TooMany);

        // Removed: gone from the very next read (nothing is cached).
        await conversations.RemoveMemberAsync(talked, owner, member, Ct);
        Assert.Empty((await Reader.ReadScopesAsync(member, null, SearchOptions.MaxScopes, Ct)).Scopes);
        Assert.False((await Reader.ReadScopesAsync(member, talked, SearchOptions.MaxScopes, Ct)).IsMember);
        _ = quiet;
    }

    /// <summary>
    /// The weight and cost of a request at the scope limit (P10): the read of 100,000 memberships, the mesh request it
    /// becomes, and the search node's parse of it. A measurement, not a check (<c>YANKI_SEARCH_MEASURE=1</c>).
    /// </summary>
    [SearchMeasurementFact]
    public async Task A_request_at_the_scope_limit_weighs_and_costs()
    {
        const int N = SearchOptions.MaxScopes;
        Guid user = (await fixture.CreateUsersAsync(1, $"wide-{Guid.NewGuid():N}-", Ct))[0];
        var seed = Stopwatch.StartNew();
        await using (SqlConnection connection = await fixture.OpenAsync(Ct))
        await using (var command = new SqlCommand(
            """
            SET NOCOUNT ON;
            CREATE TABLE #c (id uniqueidentifier NOT NULL PRIMARY KEY, n int NOT NULL);
            INSERT #c (id, n)
            SELECT TOP (@n) NEWID(), ROW_NUMBER() OVER (ORDER BY (SELECT NULL))
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT dbo.conversations (id, type, home_domain, last_seq, last_rev, members_rev, archived, created_at, updated_at)
            SELECT id, 1, 'yanki.test', 1000 + n % 100000, 0, 1, 0, SYSUTCDATETIME(), SYSUTCDATETIME() FROM #c;
            INSERT dbo.conversation_members (conversation_id, user_id, role, last_read_seq, visible_from_seq, mention_count, muted, notify_level, joined_at)
            SELECT id, @user, 0, 0, 1 + n % 500, 0, 0, 0, SYSUTCDATETIME() FROM #c;
            """,
            connection) { CommandTimeout = 600 })
        {
            command.Parameters.AddWithValue("@n", N);
            command.Parameters.AddWithValue("@user", user);
            await command.ExecuteNonQueryAsync(Ct);
        }

        output.WriteLine($"seeded {N:N0} memberships in {seed.Elapsed.TotalSeconds:F1} s");

        var reads = new List<double>();
        SearchScopeRead read = null!;
        for (int i = 0; i < 6; i++)
        {
            var watch = Stopwatch.StartNew();
            read = await Reader.ReadScopesAsync(user, null, N, Ct);
            reads.Add(watch.Elapsed.TotalMilliseconds);
        }

        Assert.Equal(N, read.Scopes.Count);
        output.WriteLine($"SQL read of {N:N0} scopes: first {reads[0]:F1} ms, then {string.Join(", ", reads.Skip(1).Select(static r => r.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)))} ms");

        var query = new SearchIndexQuery("toplantı notları", read.Scopes, [], null, null, 20, ReadOnlyMemory<byte>.Empty);
        var build = new List<double>();
        var encode = new List<double>();
        var parse = new List<double>();
        int size = 0;
        for (int i = 0; i < 6; i++)
        {
            var watch = Stopwatch.StartNew();
            SearchRequest request = SearchWire.ToRequest(query, Guid.CreateVersion7());
            build.Add(watch.Elapsed.TotalMilliseconds);

            watch.Restart();
            byte[] bytes = request.ToByteArray();
            encode.Add(watch.Elapsed.TotalMilliseconds);
            size = bytes.Length;

            watch.Restart();
            SearchRequest received = SearchRequest.Parser.ParseFrom(bytes);
            Assert.True(SearchWire.TryReadRequest(received, out SearchIndexQuery? back, out _));
            parse.Add(watch.Elapsed.TotalMilliseconds);
            Assert.Equal(N, back!.Scopes.Count);
        }

        output.WriteLine($"mesh request: {size:N0} bytes ({size / 1024.0 / 1024.0:F2} MiB, limit {SearchWire.MaxMessageBytes / 1024 / 1024} MiB)");
        output.WriteLine($"build (records to proto): {Describe(build)}");
        output.WriteLine($"encode (proto to bytes): {Describe(encode)}");
        output.WriteLine($"search node parse and check: {Describe(parse)}");
    }

    private static string Describe(List<double> runs) =>
        $"first {runs[0]:F1} ms, warm median {runs.Skip(1).Order().ElementAt(2):F1} ms, warm max {runs.Skip(1).Max():F1} ms";
}

/// <summary>Runs only with <c>YANKI_SEARCH_MEASURE=1</c> (a measurement, not a check).</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SearchMeasurementFactAttribute : FactAttribute
{
    public SearchMeasurementFactAttribute()
    {
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            Skip = $"{YankiDatabaseFixture.SkipVariable}=1";
        }
        else if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_SEARCH_MEASURE"), "1", StringComparison.Ordinal))
        {
            Skip = "Set YANKI_SEARCH_MEASURE=1 to run the search scope measurement.";
        }
    }
}
