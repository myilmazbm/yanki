using System.Diagnostics;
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
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        const int Segments = 8;
        const int PerSegment = 15_000;
        var deletions = new List<SearchDocument>();
        for (int segment = 0; segment < Segments; segment++)
        {
            var upserts = new SearchDocument[PerSegment];
            for (int i = 0; i < PerSegment; i++)
            {
                int n = (segment * PerSegment) + i;
                upserts[i] = TestIndex.Doc(conversation, n + 1, "ortak mesaj govdesi " + n, At.AddSeconds(n));
                if (i % 100 == 0)
                {
                    deletions.Add(upserts[i]);
                }
            }

            await index.ApplyAsync(upserts);
        }

        await index.ApplyAsync([], [.. deletions]);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);

        var purge = (IDeletedTextPurge)index.Handle;
        var pass = Stopwatch.StartNew();
        Task<bool> running = Task.Run(() => purge.PurgeDeletedTextAsync(CancellationToken.None));
        double slowest = 0;
        int applied = 0;
        while (!running.IsCompleted)
        {
            var apply = Stopwatch.StartNew();
            await index.ApplyAsync([TestIndex.Doc(conversation, (Segments * PerSegment) + applied + 1, "yeni mesaj", At.AddDays(1).AddSeconds(applied))]);
            slowest = Math.Max(slowest, apply.Elapsed.TotalMilliseconds);
            applied++;
        }

        Assert.True(await running);
        double total = pass.Elapsed.TotalMilliseconds;
        Assert.True(applied > 1, $"no batch applied during a {total:F0} ms pass");
        Assert.True(slowest < total / 3, $"a batch waited {slowest:F0} ms of a {total:F0} ms pass ({applied} applied)");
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
