using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Index;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The work the query loops do, which no result shows (results are pinned by <see cref="FilterFormEquivalenceTests"/>):
/// the conversation-driven form's counting stop (P20 (dz)) and cancellation inside the loops (P20 (ed)).
/// </summary>
public sealed class ConversationFormTests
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
        // stop never comes: only counting can end the walk. Without a known last seq the scopes are read to the end.
        (IReadOnlyList<Collected> counted, QueryWork countedWork) = Walk(reader, [.. conversations.Select(c => TestIndex.Scope(c, 599, 600))]);
        (IReadOnlyList<Collected> unknown, QueryWork unknownWork) = Walk(reader, [.. conversations.Select(c => TestIndex.Scope(c, 599, 0))]);

        Assert.Equal(39, counted.Count);
        Assert.Equal(unknown.Select(c => c.Key), counted.Select(c => c.Key));
        Assert.Equal(reader.NumDocs, unknownWork.Postings);
        Assert.True(countedWork.Postings * 4 < unknownWork.Postings, $"{countedWork.Postings} postings read with counting, {unknownWork.Postings} without");
        Assert.True(countedWork.Segments < unknownWork.Segments);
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

    private static (IReadOnlyList<Collected> Hits, QueryWork Work) Walk(DirectoryReader reader, SearchScope[] scopes, DateTime? before = null)
    {
        var query = new SearchIndexQuery("olagan", scopes, [], null, before, 50, default);
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, out CompiledQuery? compiled));
        var work = new QueryWork(CancellationToken.None);
        return (QueryWalk.Run(reader, compiled!, FilterForm.ConversationDriven, QueryPolicy.Default, work), work);
    }
}
