using Lucene.Net.Index;
using Lucene.Net.Store;
using Xunit.Abstractions;
using Yanki.Core.Search;
using Yanki.Search.Index;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The work the query loops do, which no result shows (results are pinned by <see cref="FilterFormEquivalenceTests"/>):
/// the conversation-driven form's counting stop (P20 (dz), (es)) and cancellation inside the loops (P20 (ed)).
/// </summary>
public sealed class ConversationFormTests(ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_counting_stop_leaves_older_segments_unread()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid[] conversations = [.. Enumerable.Range(0, 20).Select(_ => Guid.NewGuid())];
        var last = new List<SearchDocument>();
        int minute = 0;
        for (int batch = 0; batch < 60; batch++)
        {
            var documents = new List<SearchDocument>();
            for (int i = 0; i < 10; i++)
            {
                foreach (Guid conversation in conversations)
                {
                    long seq = (batch * 10) + i + 1;
                    documents.Add(TestIndex.Doc(conversation, seq, "olagan mesaj", Start.AddMinutes(minute++)));
                }
            }

            await index.ApplyAsync(documents);
            last = documents;
        }

        // The newest message of one conversation is deleted: its placeholder keeps the count complete.
        SearchDocument deleted = last.Last(d => d.ConversationId == conversations[0]);
        await index.ApplyAsync([], deleted);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        Assert.True(reader.Leaves.Count > 3);

        // The thin profile: the last two messages of each conversation are visible. Fewer than a page match, so the time
        // stop never comes: only counting can end the walk. Without a known last seq the scopes are read to the end (the
        // conversation form alone: the term scan beside it would read the word's postings too).
        QueryPolicy alone = QueryPolicy.Default with { RunnerAfter = long.MaxValue };
        (IReadOnlyList<Collected> counted, QueryWork countedWork) = Walk(reader, [.. conversations.Select(c => TestIndex.Scope(c, 599, 600))], policy: alone);
        (IReadOnlyList<Collected> unknown, QueryWork unknownWork) = Walk(reader, [.. conversations.Select(c => TestIndex.Scope(c, 599, 0))], policy: alone);

        Assert.Equal(39, counted.Count);
        Assert.Equal(unknown.Select(c => c.Key), counted.Select(c => c.Key));
        // The newest segment holds only the deleted message's placeholder, which no word can match: it is not read.
        Assert.Equal(reader.NumDocs - 1, unknownWork.Postings);
        Assert.True(countedWork.Postings * 4 < unknownWork.Postings, $"{countedWork.Postings} postings read with counting, {unknownWork.Postings} without");
        Assert.True(countedWork.Segments < unknownWork.Segments);
    }

    [Fact]
    public async Task An_open_gap_hides_only_its_seq_and_the_count_still_completes()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid[] conversations = [.. Enumerable.Range(0, 20).Select(_ => Guid.NewGuid())];
        int minute = 0;
        for (int batch = 0; batch < 60; batch++)
        {
            var documents = new List<SearchDocument>();
            for (int i = 0; i < 10; i++)
            {
                foreach (Guid conversation in conversations)
                {
                    long seq = (batch * 10) + i + 1;

                    // Seq 595 of the first conversation is not applied yet (a row the eager read skipped): the feed's
                    // tracker has an open gap there.
                    if (conversation != conversations[0] || seq != 595)
                    {
                        documents.Add(TestIndex.Doc(conversation, seq, "olagan mesaj", Start.AddMinutes(minute++)));
                    }
                }
            }

            await index.ApplyAsync(documents);
        }

        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));

        // The first conversation's last eleven messages are visible to the caller, the others' last one.
        SearchScope[] scopes = [.. conversations.Select((c, i) => TestIndex.Scope(c, i == 0 ? 590 : 600, 600))];
        SearchableSeqs[] every = [.. conversations.Select(_ => new SearchableSeqs(600))];
        SearchableSeqs?[] now = [new SearchableSeqs(600, [595, 595]), .. every[1..]];
        SearchableSeqs?[] before = [new SearchableSeqs(594), .. every[1..]]; // the rule this replaces: below the lowest gap
        (IReadOnlyList<Collected> gap, QueryWork gapWork) = Walk(reader, scopes, searchable: now);
        (IReadOnlyList<Collected> old, QueryWork oldWork) = Walk(reader, scopes, searchable: before);
        (IReadOnlyList<Collected> none, QueryWork noneWork) = Walk(reader, scopes);
        output.WriteLine($"gap open, P20 (es): {gap.Count} hits, {gapWork.Postings} postings, {gapWork.Segments} segments");
        output.WriteLine($"gap open, value below the lowest gap: {old.Count} hits, {oldWork.Postings} postings, {oldWork.Segments} segments");
        output.WriteLine($"gap open, no value (the request's last seq): {none.Count} hits, {noneWork.Postings} postings, {noneWork.Segments} segments");

        // Only seq 595 is missing from the hits; the older rule hid 596..600 too. Without the gap's seq left out of the
        // target the first scope never completes and is read to the end.
        Assert.Equal(29, gap.Count);
        Assert.Equal(none.Select(c => c.Key), gap.Select(c => c.Key));
        Assert.Equal(24, old.Count);
        Assert.True(gapWork.Postings * 3 < noneWork.Postings, $"{gapWork.Postings} postings read with the gap left out, {noneWork.Postings} without");
        Assert.True(gapWork.Segments < noneWork.Segments);
    }

    [Fact]
    public async Task A_segment_newer_than_the_time_bound_is_still_counted()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid[] conversations = [.. Enumerable.Range(0, 20).Select(_ => Guid.NewGuid())];
        int minute = 0;
        DateTime newestBatch = Start;
        for (int batch = 0; batch < 60; batch++)
        {
            newestBatch = Start.AddMinutes(minute);
            var documents = new List<SearchDocument>();
            for (int i = 0; i < 10; i++)
            {
                foreach (Guid conversation in conversations)
                {
                    long seq = (batch * 10) + i + 1;
                    documents.Add(TestIndex.Doc(conversation, seq, "olagan mesaj", Start.AddMinutes(minute++)));
                }
            }

            await index.ApplyAsync(documents);
        }

        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        long bound = IndexFields.UtcTicks(newestBatch);
        Assert.Contains(reader.Leaves, l => LeafTimeInfo.Of(l.AtomicReader).MinTicks >= bound);

        // Every visible message lies in the newest segment, after `before` (as on a later page whose cursor day ends
        // before it): no result, and the count completes there, so no older segment is read.
        SearchScope[] scopes = [.. conversations.Select(c => TestIndex.Scope(c, 599, 600))];
        (IReadOnlyList<Collected> first, QueryWork firstWork) = Walk(reader, scopes);
        (IReadOnlyList<Collected> bounded, QueryWork boundedWork) = Walk(reader, scopes, before: newestBatch);

        Assert.Equal(40, first.Count);
        Assert.Empty(bounded);
        Assert.True(boundedWork.Postings <= firstWork.Postings, $"{boundedWork.Postings} postings read with `before`, {firstWork.Postings} without");
    }

    [Theory]
    [InlineData((int)FilterForm.TermDriven)]
    [InlineData((int)FilterForm.ConversationDriven)]
    public async Task A_cancelled_query_stops_within_a_bounded_amount_of_work(int form)
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        await index.ApplyAsync([.. Enumerable.Range(1, 20_000).Select(i => TestIndex.Doc(conversation, i, "olagan mesaj", Start.AddSeconds(i)))]);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));

        // The api node gives up once the walk has started reading. Both words are in every message but never in this
        // order, so either form would read every posting.
        using var cancellation = new CancellationTokenSource();
        QueryWork? work = null;
        var policy = QueryPolicy.Default with { CancellationProbe = () => { if (work!.Postings + work.Candidates > 0) { cancellation.Cancel(); } } };
        work = new QueryWork(cancellation.Token, policy.CancellationProbe);
        var query = new SearchIndexQuery("\"mesaj olagan\"", [TestIndex.Scope(conversation)], [], null, null, 20, default);
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, out CompiledQuery? compiled));

        Assert.ThrowsAny<OperationCanceledException>(() => QueryWalk.Run(reader, compiled!, (FilterForm)form, policy, work));
        Assert.InRange(work.Postings + work.Candidates, 1, 4 * QueryWork.CheckEvery);
    }

    private static (IReadOnlyList<Collected> Hits, QueryWork Work) Walk(DirectoryReader reader, SearchScope[] scopes, DateTime? before = null, SearchableSeqs?[]? searchable = null, QueryPolicy? policy = null)
    {
        var query = new SearchIndexQuery("olagan", scopes, [], null, before, 50, default);
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, searchable ?? [], out CompiledQuery? compiled));
        var work = new QueryWork(CancellationToken.None);
        return (QueryWalk.Run(reader, compiled!, FilterForm.ConversationDriven, policy ?? QueryPolicy.Default, work), work);
    }
}
