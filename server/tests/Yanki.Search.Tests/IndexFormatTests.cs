using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Analysis;
using Yanki.Search.Index;

namespace Yanki.Search.Tests;

/// <summary>
/// Index format 3 and 4 (the sender term, m3-search-speed) and the serving index (P20 (dz), (ee), (ef), (eg), (er), (es)): one live document per seq with
/// placeholders for deleted messages, refreshes apart from applies with what is searchable published after them, time
/// summaries off the query path, the warm-up's limit, and the refusal of an index of an older format.
/// </summary>
public sealed class IndexFormatTests
{
    private static readonly DateTime At = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Every_seq_keeps_one_live_document_and_a_placeholder_is_never_a_result()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument kept = TestIndex.Doc(conversation, 1, "zurafa kalan", At);
        SearchDocument deleted = TestIndex.Doc(conversation, 2, "zurafa silinen", At.AddMinutes(1));
        SearchDocument neverIndexed = TestIndex.Doc(conversation, 3, "zurafa hic indekslenmedi", At.AddMinutes(2));
        SearchDocument empty = TestIndex.Doc(conversation, 4, string.Empty, At.AddMinutes(3));
        await index.ApplyAsync([kept, deleted, empty]);
        var purge = (IDeletedTextPurge)index.Handle;
        Assert.Null(purge.DeletedTextSince);

        // A deletion and a deletion of a message the index never saw, then the same deletion again (a feed reads again).
        await index.ApplyAsync([], deleted, neverIndexed);
        await index.ApplyAsync([], deleted);

        Assert.Equal(kept.MessageId, Assert.Single((await index.SearchAsync("zurafa", scopes)).Hits).MessageId);
        Assert.Equal([empty.MessageId, kept.MessageId], (await index.SearchAsync(string.Empty, scopes)).Hits.Select(h => h.MessageId));
        Assert.NotNull(purge.DeletedTextSince); // the old document of "deleted" waits for the purge

        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        await index.ReopenAsync();
        using var directory = FSDirectory.Open(index.Path);
        using DirectoryReader reader = DirectoryReader.Open(directory);
        var live = new List<(long Seq, long Placeholder)>();
        foreach (AtomicReaderContext leaf in reader.Leaves)
        {
            NumericDocValues seq = leaf.AtomicReader.GetNumericDocValues(IndexFields.Seq);
            NumericDocValues marks = IndexFields.PlaceholderMarks(leaf.AtomicReader);
            for (int doc = 0; doc < leaf.AtomicReader.MaxDoc; doc++)
            {
                if (leaf.AtomicReader.LiveDocs?.Get(doc) != false)
                {
                    live.Add((seq.Get(doc), marks.Get(doc)));
                }
            }
        }

        Assert.Equal([(1L, 0L), (2L, 1L), (3L, 1L), (4L, 0L)], live.OrderBy(d => d.Seq));
    }

    [Fact]
    public async Task Applying_does_not_refresh_and_what_is_searchable_is_published_with_the_refresh()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        var handle = (LuceneSearchIndexHandle)index.Handle;
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation, lastSeq: 1)];
        await handle.ApplyAsync(new SearchIndexBatch([TestIndex.Doc(conversation, 1, "kaplan", At)], []), CancellationToken.None);

        Assert.True(handle.HasUnrefreshed);
        Assert.Empty((await index.SearchAsync("kaplan", scopes)).Hits);
        Assert.Null(handle.Searchable.Get(conversation));

        index.Refresh(TestIndex.Seqs(conversation, 1));

        Assert.False(handle.HasUnrefreshed);
        Assert.Single((await index.SearchAsync("kaplan", scopes)).Hits);
        var read = new SearchableSeqs?[2];
        handle.Searchable.Read([scopes[0], TestIndex.Scope(Guid.NewGuid())], read);
        Assert.Equal(1, read[0]!.High);
        Assert.Null(read[1]);

        // A value the feed no longer knows is removed rather than kept.
        index.Refresh(new SearchableUpdate(conversation, null));
        Assert.Null(handle.Searchable.Get(conversation));
    }

    [Fact]
    public async Task No_reader_reaches_a_query_without_its_time_summaries()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchDocument[] documents = [.. Enumerable.Range(1, 30).Select(i => TestIndex.Doc(conversation, i, "mesaj " + i, At.AddSeconds(i)))];
        for (int i = 0; i < 3; i++)
        {
            await index.ApplyAsync(documents[(i * 10)..((i + 1) * 10)]); // a new segment per refresh
        }

        Assert.True(((LuceneSearchIndexHandle)index.Handle).EverySegmentSummarized());

        // A merge (the purge rewrites the segments with deletions), then a start: the warm-up describes the opened segments.
        await index.ApplyAsync([], documents[3], documents[14]);
        Assert.True(await ((IDeletedTextPurge)index.Handle).PurgeDeletedTextAsync(CancellationToken.None));
        Assert.True(((LuceneSearchIndexHandle)index.Handle).EverySegmentSummarized());
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);

        await index.ReopenAsync();
        var serving = (IServingIndex)index.Handle;
        IndexWarmUpResult warm = await serving.WarmUpAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.True(((LuceneSearchIndexHandle)index.Handle).EverySegmentSummarized());
        Assert.False(warm.LimitReached);
        Assert.Equal(warm.Segments, warm.SegmentsRead);
        Assert.Equal(28, (await index.SearchAsync("mesaj", [TestIndex.Scope(conversation)])).Hits.Count);
    }

    [Fact]
    public async Task The_warm_up_limit_stops_the_reading_but_never_the_summaries()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        await index.ApplyAsync([.. Enumerable.Range(1, 20).Select(i => TestIndex.Doc(conversation, i, "mesaj " + i, At.AddSeconds(i)))]);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        await index.ReopenAsync();
        Assert.False(((LuceneSearchIndexHandle)index.Handle).EverySegmentSummarized());

        // A clock whose timers fire at once: the read limit has run out before the first segment is read.
        using var directory = FSDirectory.Open(index.Path);
        using DirectoryReader reader = DirectoryReader.Open(directory);
        IndexWarmUpResult limited = await IndexWarmUp.RunAsync(reader, TimeSpan.FromSeconds(30), new ExpiredClock(), CancellationToken.None);

        Assert.True(limited.LimitReached);
        Assert.Equal(0, limited.SegmentsRead);
        IndexWarmUpResult skipped = await ((IServingIndex)index.Handle).WarmUpAsync(TimeSpan.Zero, CancellationToken.None);
        Assert.Equal(0, skipped.SegmentsRead);
        Assert.True(((LuceneSearchIndexHandle)index.Handle).EverySegmentSummarized());
    }

    [Fact]
    public async Task An_index_of_an_older_format_is_refused()
    {
        // Format 4 (before m4-search-files): its file messages have no names and no has=file term; the node rebuilds it.
        await using TestIndex index = await TestIndex.OpenAsync();
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);
        await index.Handle.DisposeAsync();
        using (var directory = FSDirectory.Open(index.Path))
        using (var writer = new IndexWriter(directory, new IndexWriterConfig(TextAnalysis.Version, TextAnalysis.Indexing)))
        {
            var data = new Dictionary<string, string>(writer.CommitData, StringComparer.Ordinal) { ["yanki.index.format"] = "4" };
            writer.SetCommitData(data);
            writer.Commit();
        }

        InvalidDataException refused = await Assert.ThrowsAsync<InvalidDataException>(async () => await index.Engine.OpenAsync(index.Path, CancellationToken.None));
        Assert.Contains("format 4", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A clock whose timers fire as soon as they are made.</summary>
    private sealed class ExpiredClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback(state);
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
