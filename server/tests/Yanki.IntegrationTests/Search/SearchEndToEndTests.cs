using System.Collections.Concurrent;
using System.Diagnostics;
using Lucene.Net.Analysis.Core;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Lucene.Net.Util;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.IntegrationTests.Data;
using Yanki.Search.Hosting;
using Yanki.Search.Rebuild;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// Search end to end (T9, T10; docs/protocol.md "Arama (M3)"): messages written by the send batch are found through
/// <c>GET /api/v1/search</c>, the mesh (in process on a node with both roles, and over mutual TLS to a search-only node)
/// and the index the node built from SQL with its feed. What only the whole path can get wrong: nothing from a
/// conversation the caller cannot read (on a typo page, after a membership change between pages, through a cursor of
/// another query), edits and deletions reaching the results, a rebuild swapping under running queries, an index of
/// another format, and a node that is not ready.
/// </summary>
public sealed class SearchEndToEndTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    [RequiresSqlServerFact]
    public async Task One_node_with_both_roles_rebuilds_an_unreadable_index_and_answers_only_inside_the_callers_scopes()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, $"e2e-{Guid.NewGuid():N}-", CancellationToken.None);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        Guid shared = await SearchSeed.GroupAsync(fixture, bob, alice);          // alice reads all of it
        Guid secret = await SearchSeed.GroupAsync(fixture, bob, carol);          // alice is not a member
        Guid late = await SearchSeed.GroupAsync(fixture, bob);                   // alice joins after seq 2
        await SearchSeed.SendAsync(fixture, secret, bob, "zurafa gizli istanbul");
        await SearchSeed.SendAsync(fixture, late, bob, "zurafa eski bir");
        await SearchSeed.SendAsync(fixture, late, bob, "zurafa eski iki");
        await fixture.Resolve<IConversationWriter>().AddMembersAsync(late, bob, [alice], includeHistory: false, maxMembers: 250, CancellationToken.None);
        var visibleLate = new List<Guid>
        {
            (await SearchSeed.SendAsync(fixture, late, bob, "zurafa yeni bir")).Id,
            (await SearchSeed.SendAsync(fixture, late, bob, "zurafa yeni iki")).Id,
        };
        var sharedIds = new List<Guid>(); // the newest: the first page holds three of them
        for (int i = 0; i < 5; i++)
        {
            sharedIds.Add((await SearchSeed.SendAsync(fixture, shared, bob, $"zurafa ortak {i}")).Id);
        }

        string? unreadable = null;
        await using SearchNodes nodes = await SearchNodes.StartAsync(fixture, ["api,search"], (_, data) => unreadable = WriteForeignIndex(Path.Combine(data, "search")));
        string tokenAlice = await nodes.TokenAsync(alice);
        using HttpClient asAlice = nodes.Http(0, tokenAlice);
        using HttpClient asBob = nodes.Http(0, await nodes.TokenAsync(bob));

        // The current generation has another format: the node rebuilds it (no failure loop) and serves the new one.
        (SearchAnswer all, TimeSpan ready) = await SearchAnswer.WaitAsync(asAlice, "q=zurafa", static a => a.Hits.Count > 0, Wait);
        output.WriteLine($"ready after {ready.TotalSeconds:F1} s");
        var root = new SearchIndexRoot(nodes.IndexDirectory(0));
        Assert.NotEqual(unreadable, root.ReadCurrent());
        Assert.False(System.IO.Directory.Exists(root.GenerationPath(unreadable!)));

        // Only the caller's conversations, and in `late` only from her frontier on.
        Assert.Equal(sharedIds.Concat(visibleLate).Order(), all.Hits.Select(h => h.MessageId).Order());
        Assert.DoesNotContain(all.Hits, h => h.ConversationId == secret);

        // `from` reads the sender's postings (index format 4): the rebuilt index has them.
        Assert.Equal(all.Hits.Select(h => h.MessageId).Order(), (await SearchAnswer.GetAsync(asAlice, $"q=zurafa&from={bob:D}")).Hits.Select(h => h.MessageId).Order());
        Assert.Empty((await SearchAnswer.GetAsync(asAlice, $"q=zurafa&from={carol:D}")).Hits);

        // A typo page: the alternative comes from the whole index ("istanbul" exists only in `secret`), the hits do not.
        Assert.Equal(secret, Assert.Single((await SearchAnswer.GetAsync(asBob, "q=istnbul")).Hits).ConversationId);
        Assert.Empty((await SearchAnswer.GetAsync(asAlice, "q=istnbul")).Hits);

        // A cursor carries no authority: removed from `shared` between pages, alice gets nothing more from it.
        SearchAnswer first = await SearchAnswer.GetAsync(asAlice, "q=zurafa&limit=3");
        Assert.Equal(3, first.Hits.Count);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(400, (await SearchAnswer.GetAsync(asAlice, $"q=ortak&limit=3&cursor={first.NextCursor}")).Status);
        await fixture.Resolve<IConversationWriter>().RemoveMemberAsync(shared, bob, alice, CancellationToken.None);
        var rest = new List<SearchAnswerHit>();
        for (string? cursor = first.NextCursor; cursor is not null;)
        {
            SearchAnswer page = await SearchAnswer.GetAsync(asAlice, $"q=zurafa&limit=3&cursor={cursor}");
            Assert.Equal(200, page.Status);
            rest.AddRange(page.Hits);
            cursor = page.NextCursor;
        }

        Assert.Equal(sharedIds[2..], first.Hits.Select(h => h.MessageId).Order());
        Assert.Equal(visibleLate.Order(), rest.Select(h => h.MessageId).Order());

        // A rebuild swaps generations while queries run: none of them fails.
        string before = root.ReadCurrent()!;
        var failures = new ConcurrentBag<int>();
        int answered = 0;
        using var stop = new CancellationTokenSource();
        Task[] load = [.. Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using HttpClient client = nodes.Http(0, tokenAlice);
            while (!stop.IsCancellationRequested)
            {
                SearchAnswer answer = await SearchAnswer.GetAsync(client, "q=zurafa");
                if (answer.Status != 200 || answer.Hits.Count != visibleLate.Count)
                {
                    failures.Add(answer.Status);
                }

                Interlocked.Increment(ref answered);
            }
        }))];

        IServiceProvider services = nodes[0].Services;
        var rebuilder = new SearchRebuilder(
            services.GetRequiredService<ISearchIndexEngine>(),
            services.GetRequiredService<ISearchFeedReader>(),
            services.GetRequiredService<ISearchNodeSql>(),
            TimeProvider.System,
            logger: services.GetRequiredService<ILogger<SearchRebuilder>>());
        using (IDisposable rebuildLock = root.TryLockRebuild()!)
        {
            await rebuilder.RebuildAsync(root, rebuildLock, services.GetRequiredService<SearchIndexHost>().Settings, TimeSpan.FromHours(168), null, CancellationToken.None);
        }

        Assert.NotEqual(before, root.ReadCurrent());
        var swap = Stopwatch.StartNew();
        while (System.IO.Directory.Exists(root.GenerationPath(before)))
        {
            Assert.True(swap.Elapsed < Wait, "the node did not switch to the rebuilt generation");
            await Task.Delay(50);
        }

        int atSwitch = Volatile.Read(ref answered);
        await Task.Delay(500);
        await stop.CancelAsync();
        await Task.WhenAll(load);

        // A message the feed brings after the swap is found by its sender too.
        Guid fed = (await SearchSeed.SendAsync(fixture, late, bob, "zurafa beslemeden")).Id;
        (SearchAnswer byBob, _) = await SearchAnswer.WaitAsync(asAlice, $"q=beslemeden&from={bob:D}", static a => a.Hits.Count > 0, Wait);
        Assert.Equal(fed, Assert.Single(byBob.Hits).MessageId);
        output.WriteLine($"{answered} queries during the rebuild, {atSwitch} before the old generation was deleted, failures: {string.Join(",", failures)}");
        Assert.Empty(failures);
        Assert.True(atSwitch > 0);
    }

    [RequiresSqlServerFact]
    public async Task Over_the_mesh_edits_and_deletions_reach_the_results_within_the_lag_target()
    {
        Guid[] users = await fixture.CreateUsersAsync(3, $"mesh-{Guid.NewGuid():N}-", CancellationToken.None);
        (Guid alice, Guid bob, Guid carol) = (users[0], users[1], users[2]);
        Guid shared = await SearchSeed.GroupAsync(fixture, bob, alice);
        Guid secret = await SearchSeed.GroupAsync(fixture, bob, carol);
        await SearchSeed.SendAsync(fixture, secret, bob, "kaplan gizli");

        // Node 0 serves clients and has no index; node 1 only searches. The query crosses the mesh's mutual TLS.
        await using SearchNodes nodes = await SearchNodes.StartAsync(fixture, ["api", "search"]);
        using HttpClient asAlice = nodes.Http(0, await nodes.TokenAsync(alice));
        Assert.Null(nodes[0].Services.GetService<ISearchIndexProvider>()?.Current);

        var writer = fixture.Resolve<IChatMessageWriter>();
        var edits = new List<double>();
        var deletions = new List<double>();
        for (int round = 0; round < 5; round++)
        {
            string word = "kaplan" + (char)('a' + round);
            (Guid id, _) = await SearchSeed.SendAsync(fixture, shared, bob, $"{word} ilk");
            await SearchAnswer.WaitAsync(asAlice, "q=" + word, a => a.Hits.Any(h => h.MessageId == id), Wait);

            // The product's edit and delete batches: what they write to message_changes is what the feed reads (the seam).
            MessageWriteResult edited = await writer.EditAsync(
                new MessageEditRequest(shared, id, bob, $"aslan{round} duzeltildi", null, fixture.Clock.GetUtcNow().UtcDateTime, 0, NoEveryone, int.MaxValue),
                CancellationToken.None);
            Assert.Equal(MessageWriteStatus.Written, edited.Status);
            (_, TimeSpan edit) = await SearchAnswer.WaitAsync(asAlice, $"q=aslan{round}", a => a.Hits.Any(h => h.MessageId == id), Wait);
            Assert.Empty((await SearchAnswer.GetAsync(asAlice, "q=" + word)).Hits);
            edits.Add(edit.TotalMilliseconds);

            Assert.Equal(DeleteStatus.Deleted, (await writer.DeleteAsync(shared, id, bob, CancellationToken.None)).Status);
            (_, TimeSpan deletion) = await SearchAnswer.WaitAsync(asAlice, $"q=aslan{round}", a => a.Hits.Count == 0, Wait);
            deletions.Add(deletion.TotalMilliseconds);
        }

        Assert.Empty((await SearchAnswer.GetAsync(asAlice, "q=kaplan")).Hits); // only `secret` holds it now
        output.WriteLine($"edit to searchable (ms): {string.Join(", ", edits.Select(e => e.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)))}");
        output.WriteLine($"delete to gone (ms): {string.Join(", ", deletions.Select(e => e.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)))}");

        // The median of each kind must be inside the lag target (p99 <= 2 s under load, docs/m3-plan.md §1.3 item 4); the tail
        // belongs to docs/m3-measurements.md, because on a shared CI runner single samples have taken several seconds while the rest took half a second.
        Assert.True(Median(edits) < 2_000, $"edit median {Median(edits):F0} ms");
        Assert.True(Median(deletions) < 2_000, $"delete median {Median(deletions):F0} ms");
    }

    private static double Median(List<double> samples)
    {
        double[] sorted = [.. samples.Order()];
        int middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    [RequiresSqlServerFact]
    public async Task A_node_whose_index_is_not_ready_answers_503_within_the_query_timeout()
    {
        Guid alice = (await fixture.CreateUsersAsync(1, $"notready-{Guid.NewGuid():N}-", CancellationToken.None))[0];
        Guid group = await SearchSeed.GroupAsync(fixture, alice);
        await SearchSeed.SendAsync(fixture, group, alice, "zurafa");

        // The index directory is a file: the search node cannot open or build an index and stays not ready.
        await using SearchNodes nodes = await SearchNodes.StartAsync(
            fixture, ["api,search"], static (_, data) => File.WriteAllText(Path.Combine(data, "search"), "not a directory"), "Yanki:Search:QueryTimeoutMs=500");
        using HttpClient asAlice = nodes.Http(0, await nodes.TokenAsync(alice));

        // The node's first request pays its cold start (the pipeline's first compilation, the session and scope reads'
        // first SQL connections), which has nothing to do with the search: on a starved runner it alone took 1.6 s with no
        // search attempt at all. It must answer 503 too, under a looser bound that still catches a hang (a cold node is not
        // what the query timeout's bound measures); the tight bound applies from the second request on.
        var cold = Stopwatch.StartNew();
        Assert.Equal(503, (await SearchAnswer.GetAsync(asAlice, "q=zurafa")).Status);
        Assert.True(cold.ElapsedMilliseconds < 5_000, $"cold first request: {cold.ElapsedMilliseconds} ms");
        for (int i = 0; i < 3; i++)
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal(503, (await SearchAnswer.GetAsync(asAlice, "q=zurafa")).Status);
            Assert.True(watch.ElapsedMilliseconds < 500 + 1_000, $"{watch.ElapsedMilliseconds} ms");
        }
    }

    private static readonly EveryoneMentionRule NoEveryone = new(0, Yanki.Core.Identity.ConversationRoleRequirement.Nobody);

    /// <summary>Makes <paramref name="directory"/>'s current generation a Lucene index that says it has format 0.</summary>
    private static string WriteForeignIndex(string directory)
    {
        var root = new SearchIndexRoot(directory);
        root.EnsureCreated();
        string generation = root.CreateGeneration(DateTime.UtcNow.AddDays(-1));
        using (FSDirectory index = FSDirectory.Open(root.GenerationPath(generation)))
        using (var writer = new IndexWriter(index, new IndexWriterConfig(LuceneVersion.LUCENE_48, new KeywordAnalyzer())))
        {
            writer.SetCommitData(new Dictionary<string, string> { ["yanki.index.format"] = "0", ["yanki.feed.change"] = "0", ["yanki.feed.message"] = string.Empty });
            writer.Commit();
        }

        root.SetCurrent(generation);
        return generation;
    }
}
