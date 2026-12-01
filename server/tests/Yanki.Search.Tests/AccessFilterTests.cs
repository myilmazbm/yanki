using Yanki.Core.Search;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The authorization filter and the cursor as untrusted input (T10, P10): no form, no query form and no cursor returns
/// a document outside the scopes, below a scope's frontier or above its last seq (P20 (ea)).
/// </summary>
public sealed class AccessFilterTests
{
    private static readonly DateTime At = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    public static TheoryData<int> Forms => [(int)FilterForm.TermDriven, (int)FilterForm.ConversationDriven];

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Nothing_outside_the_scopes_or_its_seq_range_whatever_the_scope_numbers_claim(int form)
    {
        await using TestIndex index = await TestIndex.OpenAsync(QueryPolicy.Default with { ForcedForm = (FilterForm)form, TypoEnabled = false });
        Guid mine = Guid.NewGuid();
        Guid other = Guid.NewGuid();
        var documents = new List<SearchDocument>();
        for (int seq = 1; seq <= 20; seq++)
        {
            documents.Add(TestIndex.Doc(mine, seq, "gizli plan", At.AddMinutes(seq)));
            documents.Add(TestIndex.Doc(other, seq, "gizli plan", At.AddMinutes(seq).AddSeconds(30)));
        }

        await index.ApplyAsync(documents);

        // The frontier is 15; LastSeq is too small, inside, unknown or too large, and the conversation is named twice
        // with a wider frontier: the filter keeps the narrower bounds, and LastSeq only ever narrows.
        foreach ((long lastSeq, int expected) in new (long, int)[] { (1, 0), (15, 1), (17, 3), (0, 6), (long.MaxValue, 6) })
        {
            SearchScope[] scopes = [new(mine, 15, lastSeq), new(mine, 1, 0)];
            foreach (string text in new[] { "gizli", "\"gizli plan\"", "gizli plan", string.Empty })
            {
                var query = new SearchIndexQuery(text, scopes, [], null, null, 3, default);
                List<SearchHitRecord> hits = await index.SearchAllAsync(query);
                Assert.Equal(expected, hits.Count);
                Assert.All(hits, h => Assert.True(h.ConversationId == mine && h.Seq >= 15 && (lastSeq == 0 || h.Seq <= lastSeq)));
            }
        }
    }

    [Fact]
    public async Task A_forged_cursor_is_refused_or_only_skips_results()
    {
        await using TestIndex index = await TestIndex.OpenAsync(QueryPolicy.Default with { TypoEnabled = false });
        Guid mine = Guid.NewGuid();
        Guid other = Guid.NewGuid();
        await index.ApplyAsync(
        [
            TestIndex.Doc(mine, 1, "zurafa bir", At),
            TestIndex.Doc(mine, 2, "zurafa iki", At.AddMinutes(1)),
            TestIndex.Doc(mine, 3, "zurafa uc", At.AddMinutes(2)),
            TestIndex.Doc(other, 1, "zurafa gizli", At.AddMinutes(3)),
        ]);
        SearchScope[] scopes = [TestIndex.Scope(mine)];
        SearchIndexPage first = await index.SearchAsync("zurafa", scopes, limit: 1);
        byte[] cursor = first.NextCursor.ToArray();
        Assert.Equal(SearchCursor.Length, cursor.Length);

        // Garbage, a truncated or extended cursor, another version, and a cursor of another query are refused.
        foreach (byte[] bad in new[]
        {
            new byte[] { 0, 0, 0 },
            cursor[..^1],
            [.. cursor, 0],
            Tampered(cursor, 0, 9),
            Tampered(cursor, 1, 7),
            Tampered(cursor, 10, 9),
            new byte[SearchCursor.Length],
        })
        {
            Assert.Equal(SearchIndexStatus.InvalidCursor, (await index.SearchAsync("zurafa", scopes, cursor: bad)).Status);
        }

        Assert.Equal(SearchIndexStatus.InvalidCursor, (await index.SearchAsync("kaplan", scopes, cursor: cursor)).Status);
        Assert.Equal(SearchIndexStatus.InvalidCursor, (await index.SearchAsync("zurafa", scopes, cursor: cursor, after: At)).Status);

        // A well-formed cursor that points far into the future (its fingerprint recomputed by a forger who knows the
        // layout) can only skip: what comes back is still inside the scopes.
        byte[] refingerprinted = new SearchCursor(new ResultKey(DateTime.MaxValue.Ticks, 0, long.MaxValue, long.MaxValue), false)
            .Encode(new SearchIndexQuery("zurafa", scopes, [], null, null, 1, default));
        SearchIndexPage page = await index.SearchAsync("zurafa", scopes, limit: 10, cursor: refingerprinted);
        Assert.Equal(SearchIndexStatus.Ok, page.Status);
        Assert.Equal(3, page.Hits.Count);
        Assert.All(page.Hits, h => Assert.Equal(mine, h.ConversationId));
    }

    [Fact]
    public async Task Requests_outside_the_contract_bounds_are_invalid()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        SearchScope[] scopes = [TestIndex.Scope(Guid.NewGuid())];
        Assert.Equal(SearchIndexStatus.InvalidQuery, (await index.SearchAsync("a", [])).Status);
        Assert.Equal(SearchIndexStatus.InvalidQuery, (await index.SearchAsync("a", scopes, limit: 0)).Status);
        Assert.Equal(SearchIndexStatus.InvalidQuery, (await index.SearchAsync("a", scopes, limit: 51)).Status);
        Assert.Equal(SearchIndexStatus.InvalidQuery, (await index.SearchAsync(string.Join(' ', Enumerable.Repeat("a", 17)), scopes)).Status);
        Assert.Equal(SearchIndexStatus.InvalidQuery, (await index.SearchAsync(new string('a', 257), scopes)).Status);
        Assert.Equal(SearchIndexStatus.InvalidQuery, (await index.SearchAsync("a", scopes, senders: [.. Enumerable.Range(0, 21).Select(_ => Guid.NewGuid())])).Status);
        Assert.Equal(SearchIndexStatus.Ok, (await index.SearchAsync("  ", scopes)).Status);
    }

    private static byte[] Tampered(byte[] cursor, int at, byte value)
    {
        byte[] copy = (byte[])cursor.Clone();
        copy[at] = value;
        return copy;
    }
}
