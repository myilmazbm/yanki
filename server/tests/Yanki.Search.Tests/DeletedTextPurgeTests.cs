using System.Runtime.CompilerServices;
using System.Text;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Index;

namespace Yanki.Search.Tests;

/// <summary>
/// P20 (w): the old text of a deleted or edited message leaves the index files. Proven on the bytes of the directory,
/// with the precondition that the same check sees the text before the pass; the pass keeps the time order and the
/// answers, and runs while queries do.
/// </summary>
public sealed class DeletedTextPurgeTests
{
    private static readonly DateTime At = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_purge_removes_the_old_text_from_every_file_and_keeps_the_order_and_the_answers()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        string deletedText = Marker();
        string editedText = Marker();

        // Three segments in time order (every batch is refreshed into its own segment); the two marked messages share
        // their segments with live ones, so only a rewrite can drop them (a segment with no live document is dropped anyway).
        var documents = new List<SearchDocument>();
        for (int batch = 0; batch < 3; batch++)
        {
            var upserts = new List<SearchDocument>();
            for (int i = 0; i < 40; i++)
            {
                int n = (batch * 40) + i;
                string body = n switch
                {
                    13 => "ortak " + deletedText,
                    57 => "ortak " + editedText,
                    _ => "ortak mesaj " + n,
                };
                upserts.Add(TestIndex.Doc(conversation, n + 1, body, At.AddSeconds(n)));
            }

            await index.ApplyAsync(upserts);
            documents.AddRange(upserts);
        }

        await index.Handle.CommitAsync(new SearchFeedPosition(documents[^1].MessageId, 1), CancellationToken.None);
        Assert.True(ContainsInAnyFile(index.Path, deletedText), "precondition: the byte check sees indexed text");

        var purge = (IDeletedTextPurge)index.Handle;
        Assert.Null(purge.DeletedTextSince);
        SearchDocument edited = documents[57] with { Body = "ortak duzeltilmis" };
        await index.ApplyAsync([edited], documents[13]);
        await index.Handle.CommitAsync(new SearchFeedPosition(documents[^1].MessageId, 3), CancellationToken.None);
        Assert.NotNull(purge.DeletedTextSince);
        Assert.True(ContainsInAnyFile(index.Path, deletedText) && ContainsInAnyFile(index.Path, editedText), "a deletion alone leaves the text in the files");

        List<Guid> before = [.. (await index.SearchAllAsync(Query(scopes))).Select(h => h.MessageId)];
        using var stop = new CancellationTokenSource();
        Task<int> queries = QueryWhileAsync(index, Query(scopes), before.Count, stop.Token);

        Assert.True(await purge.PurgeDeletedTextAsync(CancellationToken.None));
        await stop.CancelAsync();
        Assert.True(await queries > 0);

        Assert.False(ContainsInAnyFile(index.Path, deletedText), "the deleted message's text is still in a file");
        Assert.False(ContainsInAnyFile(index.Path, editedText), "the edited message's old text is still in a file");
        Assert.Null(purge.DeletedTextSince);
        Assert.NotNull(purge.LastPurgeDuration);
        Assert.Equal(before, (await index.SearchAllAsync(Query(scopes))).Select(h => h.MessageId));
        Assert.Equal(edited.MessageId, Assert.Single((await index.SearchAsync("duzeltilmis", scopes)).Hits).MessageId);

        // The merged segments keep the order of addition, which was time order (the early stop's assumption, P18 (e)).
        using (var directory = FSDirectory.Open(index.Path))
        using (DirectoryReader reader = DirectoryReader.Open(directory))
        {
            long previous = long.MinValue;
            foreach (AtomicReaderContext leaf in reader.Leaves)
            {
                NumericDocValues ticks = leaf.AtomicReader.GetNumericDocValues(IndexFields.Ticks);
                for (int doc = 0; doc < leaf.AtomicReader.MaxDoc; doc++)
                {
                    long t = ticks.Get(doc);
                    // The edited message and the deleted one's placeholder were re-added at the end with their old time.
                    if (documents[57].CreatedAt.Ticks != t && documents[13].CreatedAt.Ticks != t)
                    {
                        Assert.True(t >= previous, "doc id order left time order");
                        previous = t;
                    }
                }
            }

            Assert.False(reader.HasDeletions);
        }
    }

    [Fact]
    public async Task The_purge_clock_is_stored_with_the_commit_and_drives_the_schedule_with_a_wait_after_a_missed_pass()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchDocument[] documents = [.. Enumerable.Range(1, 4).Select(i => TestIndex.Doc(conversation, i, "mesaj " + i, At.AddSeconds(i)))];
        await index.ApplyAsync(documents);
        await index.ApplyAsync([], documents[1]);
        DateTime since = ((IDeletedTextPurge)index.Handle).DeletedTextSince!.Value;
        await index.Handle.CommitAsync(new SearchFeedPosition(documents[^1].MessageId, 1), CancellationToken.None);

        await index.ReopenAsync();

        Assert.Equal(since, ((IDeletedTextPurge)index.Handle).DeletedTextSince);

        TimeSpan bound = TimeSpan.FromHours(168);
        Assert.False(DeletedTextRule.Due(null, null, bound, since.AddDays(30)));
        Assert.False(DeletedTextRule.Due(since, null, bound, since.AddHours(166)));
        Assert.True(DeletedTextRule.Due(since, null, bound, since.AddHours(167))); // lead: at least an hour
        Assert.True(DeletedTextRule.Due(since, TimeSpan.FromHours(10), bound, since.AddHours(148))); // twice the last pass
        Assert.True(DeletedTextRule.Due(since, TimeSpan.FromHours(100), bound, since.AddHours(84))); // at most half the bound

        // A pass that failed or left a segment unrewritten keeps the clock, so the rule stays due; the node waits one lead
        // (here the hour's minimum) before it tries that index again, instead of starting a full pass at its next check.
        var schedule = new DeletedTextSchedule();
        var purge = (IDeletedTextPurge)index.Handle;
        DateTime due = since.AddHours(170);
        Assert.True(schedule.Due("gen-a", purge, bound, due));
        Assert.Equal(TimeSpan.FromHours(1), schedule.Missed("gen-a", purge.LastPurgeDuration, bound, due));
        Assert.False(schedule.Due("gen-a", purge, bound, due.AddMinutes(1)));
        Assert.False(schedule.Due("gen-a", purge, bound, due.AddMinutes(59)));
        Assert.True(schedule.Due("gen-a", purge, bound, due.AddHours(1)));
        Assert.True(schedule.Due("gen-b", purge, bound, due.AddMinutes(1))); // another index (after a switch) is not held back
    }

    [Fact]
    public async Task The_feed_keeps_applying_while_the_purge_rewrites_more_segments_than_the_merge_scheduler_queues()
    {
        // The writer's merge scheduler stalls every thread that calls into it (the feed's refresh does) while more merges
        // are pending than it queues; a pass that handed it every segment at once held the feed for most of the pass.
        // No duration is compared: each rewrite is held open until the feed has applied, refreshed and committed a batch
        // beside it. A slow machine only takes longer; a pass that holds the feed can never let that batch end.
        await using TestIndex index = await TestIndex.OpenAsync();
        LiveIndexWriterConfig config = Writer((LuceneSearchIndexHandle)index.Handle).Config;
        int queued = ((ConcurrentMergeScheduler)config.MergeScheduler).MaxMergeCount;
        int segments = queued + 1;

        // One more segment for the placeholders and one per batch of the feed. Below the merge factor no natural merge
        // starts; one would take all these segments at once and leave the purge nothing to rewrite.
        Assert.True((2 * segments) + 1 < ((LogMergePolicy)config.MergePolicy).MergeFactor, "a natural merge would take the purge's segments");

        Guid conversation = Guid.NewGuid();
        const int PerSegment = 50;
        var deletions = new List<SearchDocument>();
        for (int segment = 0; segment < segments; segment++)
        {
            int first = segment * PerSegment;
            SearchDocument[] upserts = [.. Enumerable.Range(first, PerSegment).Select(n => TestIndex.Doc(conversation, n + 1, "ortak mesaj govdesi " + n, At.AddSeconds(n)))];
            deletions.Add(upserts[0]);
            await index.ApplyAsync(upserts);
        }

        await index.ApplyAsync([], [.. deletions]);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);

        using var rewrites = new HeldRewrites(config.MergedSegmentWarmer);
        config.MergedSegmentWarmer = rewrites;
        Task<bool> pass = Task.Run(() => ((IDeletedTextPurge)index.Handle).PurgeDeletedTextAsync(CancellationToken.None));
        try
        {
            for (int rewrite = 1; rewrite <= segments; rewrite++)
            {
                Assert.True(await rewrites.NextAsync(Hang), $"the pass did not reach rewrite {rewrite} of {segments}");
                SearchDocument message = TestIndex.Doc(conversation, (segments * PerSegment) + rewrite, "yeni mesaj", At.AddDays(1).AddSeconds(rewrite));
                Task feed = Task.Run(async () =>
                {
                    await index.ApplyAsync([message]);
                    await index.Handle.CommitAsync(new SearchFeedPosition(message.MessageId, 1), CancellationToken.None);
                });
                Assert.True(await Task.WhenAny(feed, Task.Delay(Hang)) == feed, $"the feed could not apply a batch during rewrite {rewrite} of {segments}");
                await feed;
                rewrites.Release();
            }
        }
        finally
        {
            rewrites.ReleaseAll();
            await Task.WhenAny(pass, Task.Delay(Hang)); // Also after a failure: its merges still use the hook and the index.
        }

        Assert.True(pass.IsCompleted, "the pass did not end");
        Assert.True(await pass);
        Assert.Equal(segments, rewrites.Count);
    }

    /// <summary>Only ends a run that hangs; far above anything a slow or briefly stalled machine needs for one small batch.</summary>
    private static readonly TimeSpan Hang = TimeSpan.FromMinutes(1);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_writer")]
    private static extern ref readonly IndexWriter Writer(LuceneSearchIndexHandle handle);

    /// <summary>
    /// Stands before the writer's merged-segment warmer, which runs on the merge's thread when the segment is written and
    /// before it replaces the old one: a merge of one segment (only the purge makes those) waits here for its release.
    /// </summary>
    private sealed class HeldRewrites(IndexWriter.IndexReaderWarmer inner) : IndexWriter.IndexReaderWarmer, IDisposable
    {
        private readonly SemaphoreSlim _reached = new(0);
        private readonly SemaphoreSlim _released = new(0);
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override void Warm(AtomicReader reader)
        {
            inner.Warm(reader);
            if (((SegmentReader)reader).SegmentInfo.Info.Diagnostics["mergeFactor"] == "1")
            {
                Interlocked.Increment(ref _count);
                _reached.Release();
                _released.Wait();
            }
        }

        public Task<bool> NextAsync(TimeSpan timeout) => _reached.WaitAsync(timeout);

        public void Release() => _released.Release();

        public void ReleaseAll() => _released.Release(1_000);

        public void Dispose()
        {
            _reached.Dispose();
            _released.Dispose();
        }
    }

    private static SearchIndexQuery Query(SearchScope[] scopes) => new("ortak", scopes, [], null, null, 7, default);

    private static async Task<int> QueryWhileAsync(TestIndex index, SearchIndexQuery query, int expected, CancellationToken cancellationToken)
    {
        await Task.Yield();
        int runs = 0;
        while (!cancellationToken.IsCancellationRequested || runs == 0)
        {
            Assert.Equal(expected, (await index.SearchAllAsync(query)).Count);
            runs++;
        }

        return runs;
    }

    private static string Marker() => "zq" + Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant();

    private static bool ContainsInAnyFile(string path, string text)
    {
        byte[] needle = Encoding.UTF8.GetBytes(text);
        foreach (string file in System.IO.Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file) == "write.lock")
            {
                continue; // Empty, and held by the writer.
            }

            byte[] bytes;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }

            if (bytes.AsSpan().IndexOf(needle) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
