using Lucene.Net.Index;
using Lucene.Net.Store;
using Yanki.Core.Search;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>
/// The newest-first walk stops early on an index fed in time order, also after edits re-added old messages at the end
/// (docs/m3-measurements.md §1.10). Results are pinned by the equivalence test; this one pins the work, which a broken
/// stop would multiply without changing a single result.
/// </summary>
public sealed class EarlyStopTests
{
    [Fact]
    public async Task A_common_word_reads_a_small_part_of_its_postings()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var all = new List<SearchDocument>();
        for (int batch = 0; batch < 10; batch++)
        {
            List<SearchDocument> documents = [.. Enumerable.Range(batch * 3_000, 3_000)
                .Select(i => TestIndex.Doc(conversation, i + 1, $"ortak kelime {i}", start.AddMinutes(i)))];
            all.AddRange(documents);
            await index.ApplyAsync(documents);
        }

        // Edits of old messages: re-added last, with their original (old) times.
        await index.ApplyAsync([.. all.Where((_, i) => i % 100 == 7).Select(d => d with { Body = "ortak duzenlendi" })]);
        await index.Handle.CommitAsync(new SearchFeedPosition(null, 1), CancellationToken.None);

        var query = new SearchIndexQuery("ortak", [TestIndex.Scope(conversation)], [], null, null, 10, default);
        Assert.Equal(SearchIndexStatus.Ok, CompiledQuery.TryCompile(query, out CompiledQuery? compiled));
        using DirectoryReader reader = DirectoryReader.Open(FSDirectory.Open(index.Path));
        var work = new QueryWork(CancellationToken.None);
        IReadOnlyList<Collected> hits = QueryWalk.Run(reader, compiled!, FilterForm.TermDriven, QueryPolicy.Default, work);

        Assert.Equal(11, hits.Count);
        Assert.Equal(all[^1].CreatedAt.Ticks, hits[0].Key.Ticks);
        Assert.InRange(work.Candidates, 11, 3 * QueryPolicy.Default.MinWindow);
    }
}
