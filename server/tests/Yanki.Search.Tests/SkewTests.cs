using Lucene.Net.Index;
using Lucene.Net.Store;
using Xunit.Abstractions;
using Yanki.Core.Search;
using Yanki.Search.Index;
using Yanki.Search.Query;
using Yanki.Search.Tests.Legacy;

namespace Yanki.Search.Tests;

/// <summary>
/// A caller whose visible documents mostly cannot match (m3-search-skew; docs/m3-plan.md P20 (hg)): a channel whose many
/// newest messages hold none of the query's words, the word frequent in other conversations of the same segments, and
/// the newest segments without the word at all. Every way of walking (each form alone as before, each form with the other
/// scan beside it and the deferred count, the rule's choice) returns the page the walk before m3-search-speed returned
/// (<see cref="LegacyQueryWalk"/>), page by page, also when a page continues another form's cursor; and the work stays
/// within the bound the walk states.
/// </summary>
public sealed class SkewTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The forms alone, as before m3-search-skew: no other scan, every deferred segment counted at once.</summary>
    private static readonly QueryPolicy Alone = QueryPolicy.Default with { MinWindow = LeafTimeInfo.Block, SinglePass = 16, RunnerAfter = long.MaxValue, CountAhead = long.MaxValue };

    /// <summary>The product's settings with the test index's small windows.</summary>
    private static readonly QueryPolicy Product = QueryPolicy.Default with { MinWindow = LeafTimeInfo.Block, SinglePass = 16 };

    /// <summary>The other scan from the first window, short turns, and a count that reads no more than the walk.</summary>
    private static readonly QueryPolicy Eager = Product with { RunnerAfter = 0, RunnerChunk = 8, RunnerRatio = 4, CountAhead = 0 };

    private static readonly (string Name, FilterForm Form, QueryPolicy Policy)[] Ways =
    [
        ("term alone", FilterForm.TermDriven, Alone),
        ("conversation alone", FilterForm.ConversationDriven, Alone),
        ("term", FilterForm.TermDriven, Product),
        ("conversation", FilterForm.ConversationDriven, Product),
        ("term eager", FilterForm.TermDriven, Eager),
        ("conversation eager", FilterForm.ConversationDriven, Eager),
    ];

    [Fact]
    public async Task Both_forms_return_the_same_pages_and_the_work_stays_bounded()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Skewed skewed = await Skewed.BuildAsync(index);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        Assert.True(reader.Leaves.Count > 4);
        SearchScope[] scopes = [TestIndex.Scope(skewed.Channel, 1, skewed.ChannelLast), .. skewed.Mine.Select(c => TestIndex.Scope(c, 1, skewed.Last[c]))];

        ComparePages(reader, scopes, "rapor");

        // The work of the first page: the conversation form alone reads every channel message of the newest segments;
        // with the deferred count and the term scan beside it, at most 2 (r + 1) times the cheaper form plus the floors
        // and a few turns per segment (QueryWalk's bound).
        SearchIndexQuery query = Query(scopes, "rapor", default);
        long term = Walk(reader, query, FilterForm.TermDriven, Alone).Work.Units;
        long conversation = Walk(reader, query, FilterForm.ConversationDriven, Alone).Work.Units;
        foreach ((string name, FilterForm form, QueryPolicy policy) in Ways.Where(w => w.Policy != Alone))
        {
            QueryWork work = Walk(reader, query, form, policy).Work;
            output.WriteLine($"{name}: {work.Units} units ({work.Postings} postings, {work.Advances} advances, {work.Candidates} candidates, {work.Seeks} seeks, {work.Counted} counted), {work.Segments} segments walked, {work.Deferred} deferred, {work.RunnerWindows} windows finished by the other scan; term alone {term}, conversation alone {conversation}");
            long slack = (policy.RunnerRatio + 1L) * policy.RunnerChunk * 4 * reader.Leaves.Count;
            long floors = Math.Min(policy.RunnerAfter, 1_000_000) + Math.Min(policy.CountAhead, 1_000_000);
            Assert.True(work.Units <= (2 * (policy.RunnerRatio + 1L) * Math.Min(term, conversation)) + slack + floors, $"{name}: {work.Units} units");
            Assert.True(work.Deferred > 0, $"{name}: no segment was deferred");
        }

        // The deferred count reads no more than the walk (its allowance with CountAhead 0), and the conversation form with
        // the term scan beside it does less than alone.
        QueryWork eager = Walk(reader, query, FilterForm.ConversationDriven, Eager).Work;
        Assert.True(eager.Counted > 0 && eager.Counted <= eager.Units - eager.Counted, $"{eager.Counted} postings counted, {eager.Units} units in all");
        Assert.True(eager.Units < conversation, $"the conversation form with the term scan beside it: {eager.Units} units, alone {conversation}");
    }

    /// <summary>
    /// The mirror of the skew: the rule chooses the term form (two words, a large visible share), but the words meet only
    /// in the caller's own newest messages, while the newer messages of conversations the caller cannot see hold each word
    /// alone, so the term form's leapfrog reads them all and the conversation form fills the page at once. Through the
    /// rule's own choice and estimates (the other scan's start), the page is the reference's and the work stays within
    /// the bound, the start counted at most max(4 E, RunnerAfter).
    /// </summary>
    [Fact]
    public async Task The_term_form_chosen_against_the_correlation_switches_within_the_bound()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        var random = new Random(20261204);
        Guid[] mine = [.. Enumerable.Range(0, 6).Select(_ => Guid.NewGuid())];
        Guid[] others = [.. Enumerable.Range(0, 6).Select(_ => Guid.NewGuid())];
        var last = new Dictionary<Guid, long>();
        int minute = 0;
        SearchDocument Next(Guid conversation, string body)
        {
            long seq = last[conversation] = last.GetValueOrDefault(conversation) + 1;
            return TestIndex.Doc(conversation, seq, body, Start.AddMinutes(minute++));
        }

        // Few segments, so that none is merged. Oldest: the caller's ordinary messages; then the caller's newest, holding
        // both words; newest: the others' messages, a third with one word, a third with the other, a third with neither.
        for (int batch = 0; batch < 2; batch++)
        {
            await index.ApplyAsync([.. Enumerable.Range(0, 6_000).Select(_ => Next(mine[random.Next(mine.Length)], "olagan mesaj"))]);
        }

        await index.ApplyAsync([.. Enumerable.Range(0, 40).Select(_ => Next(mine[random.Next(mine.Length)], "rapor hazir"))]);
        for (int batch = 0; batch < 4; batch++)
        {
            await index.ApplyAsync([.. Enumerable.Range(0, 12_000).Select(i => Next(others[random.Next(others.Length)], (i % 3) switch { 0 => "rapor haftalik", 1 => "hazir degil", _ => "olagan mesaj" }))]);
        }

        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        SearchScope[] scopes = [.. mine.Select(c => TestIndex.Scope(c, 1, last[c]))];
        SearchIndexQuery query = Query(scopes, "rapor hazir", default);
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, out CompiledQuery? compiled));
        IReadOnlyList<Collected> expected = LegacyQueryWalk.Run(reader, compiled!, FilterForm.TermDriven, Alone, new QueryWork(CancellationToken.None));
        long term = Walk(reader, query, FilterForm.TermDriven, Alone).Work.Units;
        QueryWork conversationWork = Walk(reader, query, FilterForm.ConversationDriven, Alone).Work;
        long conversation = conversationWork.Units;
        output.WriteLine($"conversation alone: {conversationWork.Postings} postings, {conversationWork.Advances} advances, {conversationWork.Candidates} candidates, {conversationWork.Seeks} seeks, {conversationWork.Segments} segments, {reader.Leaves.Count} leaves");
        Assert.True(conversation * 5 < term, $"not the mirror shape: term alone {term} units, conversation alone {conversation}");

        // The product's settings, and with the floor out of the way so that the estimates set the start alone.
        foreach (QueryPolicy policy in new[] { Product, Product with { RunnerAfter = 1, RunnerChunk = 8, CountAhead = 0 } })
        {
            var work = new QueryWork(CancellationToken.None);
            (IReadOnlyList<Collected> hits, FormChoice choice) = QueryWalk.RunChosen(reader, compiled!, policy, work);
            output.WriteLine($"RunnerAfter {policy.RunnerAfter}: form {choice.Form}, estimates term {choice.TermCost:F1} us, conversation {choice.ConversationCost:F1} us; {work.Units} units, {work.RunnerWindows} windows finished by the other scan, {work.Counted} counted; term alone {term}, conversation alone {conversation}");
            Assert.Equal(FilterForm.TermDriven, choice.Form);
            Assert.True(expected.Select(c => c.Key).SequenceEqual(hits.Select(c => c.Key)), $"RunnerAfter {policy.RunnerAfter}: the page differs");
            long start = Math.Max(policy.RunnerAfter, (long)(4 * FormSelection.Units(choice.TermCost)));
            long slack = (policy.RunnerRatio + 1L) * policy.RunnerChunk * 4 * reader.Leaves.Count;
            Assert.True(work.Units <= (2 * (policy.RunnerRatio + 1L) * Math.Min(term, conversation)) + slack + start + policy.CountAhead, $"RunnerAfter {policy.RunnerAfter}: {work.Units} units");
            Assert.True(work.RunnerWindows > 0, $"RunnerAfter {policy.RunnerAfter}: the walk never switched");
        }
    }

    [Fact]
    public async Task A_frontier_inside_a_skipped_segment_keeps_the_range_and_the_count_stop()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Skewed skewed = await Skewed.BuildAsync(index);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));

        // The channel's frontier lies in its newest messages, in segments without the word: nothing visible matches,
        // while its older messages (below the frontier) do. The count must complete in the skipped segments, so the walk
        // ends there without offering anything.
        long frontier = skewed.ChannelLast - 150;
        SearchScope[] alone = [TestIndex.Scope(skewed.Channel, frontier, skewed.ChannelLast)];
        foreach ((string name, FilterForm form, QueryPolicy policy) in Ways)
        {
            (IReadOnlyList<Collected> hits, QueryWork work) = Walk(reader, Query(alone, "rapor", default), form, policy);
            output.WriteLine($"{name}: {hits.Count} hits, {work.Units} units, {work.Segments} segments walked, {work.Candidates} candidates, {work.Deferred} deferred");
            Assert.Empty(hits);
            if (form == FilterForm.ConversationDriven && policy != Eager)
            {
                Assert.Equal(0, work.Candidates);
            }
        }

        // With other scopes beside it the page fills from them; the channel's older matches stay invisible.
        SearchScope[] mixed = [.. alone, .. skewed.Mine.Select(c => TestIndex.Scope(c, 1, skewed.Last[c]))];
        ComparePages(reader, mixed, "rapor");
        ComparePages(reader, [.. alone, TestIndex.Scope(skewed.Channel, 1, skewed.ChannelLast)], "rapor");
    }

    [Fact]
    public async Task Deletions_and_edits_in_a_skipped_segment_change_nothing_but_their_own_messages()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Skewed skewed = await Skewed.BuildAsync(index);

        // The newest segment: channel messages deleted (placeholders), old matching messages edited so that they no longer
        // match (re-added at the newest end with their old seq and time), all without the word.
        var random = new Random(5);
        SearchDocument[] deleted = [.. skewed.ChannelNew.OrderBy(_ => random.Next()).Take(20)];
        SearchDocument[] edited = [.. skewed.Matching.OrderBy(_ => random.Next()).Take(15).Select(d => d with { Body = "duzeltildi zq" })];
        await index.ApplyAsync(edited, deleted);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 2), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));

        SearchScope[] scopes = [TestIndex.Scope(skewed.Channel, 1, skewed.ChannelLast), .. skewed.Mine.Select(c => TestIndex.Scope(c, 1, skewed.Last[c]))];
        ComparePages(reader, scopes, "rapor");
        ComparePages(reader, [TestIndex.Scope(skewed.Channel, skewed.ChannelLast - 150, skewed.ChannelLast), .. scopes.Skip(1)], "rapor");
        IReadOnlyList<Collected> all = Walk(reader, Query(scopes, "rapor", default, limit: 50), FilterForm.ConversationDriven, Eager).Hits;
        Assert.DoesNotContain(all, h => edited.Any(e => IndexFields.Split(e.MessageId) == (h.Key.IdHigh, h.Key.IdLow)));
    }

    /// <summary>
    /// Every way gives the reference's pages, through the reference's cursors (an old cursor: its wire form is the
    /// result key, whatever made it), and a page that follows another way's cursor is the reference's next page.
    /// </summary>
    private static void ComparePages(DirectoryReader reader, SearchScope[] scopes, string text)
    {
        ReadOnlyMemory<byte> cursor = default;
        for (int page = 0; page < 4; page++)
        {
            SearchIndexQuery query = Query(scopes, text, cursor);
            Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, out CompiledQuery? compiled));
            IReadOnlyList<Collected> expected = LegacyQueryWalk.Run(reader, compiled!, FilterForm.TermDriven, Alone, new QueryWork(CancellationToken.None));
            foreach ((string name, FilterForm form, QueryPolicy policy) in Ways)
            {
                IReadOnlyList<Collected> actual = Walk(reader, query, form, policy).Hits;
                Assert.True(expected.Select(c => c.Key).SequenceEqual(actual.Select(c => c.Key)), $"{name}, page {page}: expected {expected.Count}, got {actual.Count}");

                // The next page in the other form, from this way's cursor.
                if (actual.Count > query.Limit)
                {
                    SearchIndexQuery next = query with { Cursor = new SearchCursor(actual[query.Limit - 1].Key, false).Encode(query) };
                    FilterForm otherForm = form == FilterForm.TermDriven ? FilterForm.ConversationDriven : FilterForm.TermDriven;
                    Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(next, out CompiledQuery? nextCompiled));
                    IReadOnlyList<Collected> reference = LegacyQueryWalk.Run(reader, nextCompiled!, FilterForm.TermDriven, Alone, new QueryWork(CancellationToken.None));
                    Assert.True(reference.Select(c => c.Key).SequenceEqual(Walk(reader, next, otherForm, policy).Hits.Select(c => c.Key)), $"{name}, page {page + 1} in the other form");
                }
            }

            if (expected.Count <= query.Limit)
            {
                return;
            }

            cursor = new SearchCursor(expected[query.Limit - 1].Key, false).Encode(query);
        }
    }

    private static SearchIndexQuery Query(SearchScope[] scopes, string text, ReadOnlyMemory<byte> cursor, int limit = 10) =>
        new(text, scopes, [], null, null, limit, cursor);

    private static (IReadOnlyList<Collected> Hits, QueryWork Work) Walk(DirectoryReader reader, SearchIndexQuery query, FilterForm form, QueryPolicy policy)
    {
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, out CompiledQuery? compiled));
        var work = new QueryWork(CancellationToken.None);
        return (QueryWalk.Run(reader, compiled!, form, policy, work), work);
    }

    /// <summary>
    /// The skewed index: thirty older batches where the caller's own conversations and other people's mention "rapor"
    /// (the channel too, in its first ones); ten where the channel writes 59 of every 60 messages, without the word, beside
    /// other people's "rapor"; ten newest where nobody writes it.
    /// </summary>
    private sealed class Skewed
    {
        public Guid Channel { get; } = Guid.NewGuid();

        public Guid[] Mine { get; } = [.. Enumerable.Range(0, 8).Select(_ => Guid.NewGuid())];

        public Dictionary<Guid, long> Last { get; } = [];

        public long ChannelLast => Last[Channel];

        /// <summary>The channel's messages of the newest batches.</summary>
        public List<SearchDocument> ChannelNew { get; } = [];

        /// <summary>Matching messages of the channel and the caller's conversations.</summary>
        public List<SearchDocument> Matching { get; } = [];

        public static async Task<Skewed> BuildAsync(TestIndex index)
        {
            var skewed = new Skewed();
            Guid[] others = [.. Enumerable.Range(0, 8).Select(_ => Guid.NewGuid())];
            var random = new Random(20261203);
            int minute = 0;
            SearchDocument Next(Guid conversation, string body)
            {
                long seq = skewed.Last[conversation] = skewed.Last.GetValueOrDefault(conversation) + 1;
                return TestIndex.Doc(conversation, seq, body, Start.AddMinutes(minute++));
            }

            string Noise() => "zq" + string.Concat(Enumerable.Range(0, 5).Select(_ => (char)('a' + random.Next(26))));
            for (int batch = 0; batch < 50; batch++)
            {
                var documents = new List<SearchDocument>();
                if (batch < 30)
                {
                    for (int i = 0; i < 40; i++)
                    {
                        SearchDocument document = (i % 3) switch
                        {
                            0 => Next(skewed.Mine[random.Next(skewed.Mine.Length)], random.Next(3) == 0 ? "rapor hazir" : "olagan mesaj"),
                            1 => Next(others[random.Next(others.Length)], "rapor haftalik"),
                            _ => Next(skewed.Channel, batch < 5 && random.Next(2) == 0 ? "rapor alarm" : Noise()),
                        };
                        documents.Add(document);
                        if (document.Body.StartsWith("rapor", StringComparison.Ordinal) && document.ConversationId != others[0] && !others.Contains(document.ConversationId))
                        {
                            skewed.Matching.Add(document);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < (batch < 40 ? 600 : 220); i++)
                    {
                        SearchDocument document = i % 60 == 0
                            ? Next(others[random.Next(others.Length)], batch < 40 ? "rapor haftalik" : "olagan mesaj")
                            : Next(skewed.Channel, Noise());
                        documents.Add(document);
                        if (batch >= 40 && document.ConversationId == skewed.Channel)
                        {
                            skewed.ChannelNew.Add(document);
                        }
                    }
                }

                await index.ApplyAsync(documents);
            }

            await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
            return skewed;
        }
    }
}
