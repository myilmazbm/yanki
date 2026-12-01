using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.IntegrationTests.Data;
using Yanki.Search.Feed;
using Yanki.Search.Hosting;
using Yanki.Search.Rebuild;

namespace Yanki.IntegrationTests.Search;

/// <summary>
/// The rebuild and the swap (T9, P18 e) with a real database and an in-memory index: the scan adds in time order, a
/// change made during the scan reaches the new index, a cancelled rebuild leaves the old index current, and a running
/// node switches to a generation another process made current and deletes the old one.
/// </summary>
public sealed class SearchRebuildTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IDisposable
{
    private static readonly SearchFeedSettings Settings = new(TimeSpan.FromMilliseconds(300), 7);

    private static readonly TimeSpan Retention = TimeSpan.FromHours(168);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "yanki-search-test-" + Guid.NewGuid().ToString("N"));

    [RequiresSqlServerFact]
    public async Task A_rebuild_adds_in_time_order_replays_changes_made_during_the_scan_and_swaps()
    {
        DateTimeOffset now = await SearchSqlKit.SqlNowAsync(fixture);
        Guid a = await fixture.CreateConversationAsync(CancellationToken.None);
        Guid b = await fixture.CreateConversationAsync(CancellationToken.None);

        // Ids in time order across conversations, inserted out of that order.
        var ids = Enumerable.Range(0, 30).Select(i => SearchSqlKit.IdAt(now.AddMinutes(-30).AddSeconds(i))).ToArray();
        for (int i = 29; i >= 0; i--)
        {
            Guid conversation = i % 2 == 0 ? a : b;
            await SearchSqlKit.InsertMessageAsync(fixture, conversation, (i / 2) + 1, ids[i], "message " + i);
        }

        await SearchSqlKit.DeleteAsync(fixture, b, 15); // ids[29]

        var engine = new FakeIndexEngine();
        var root = new SearchIndexRoot(_directory);
        root.EnsureCreated();
        SearchRebuilder rebuilder = NewRebuilder(engine);

        // First rebuild: a new node. During its scan a message the scan already read is deleted.
        bool deletedDuringScan = false;
        RebuildResult first;
        using (IDisposable rebuildLock = root.TryLockRebuild()!)
        {
            first = await rebuilder.RebuildAsync(
                root,
                rebuildLock,
                Settings,
                Retention,
                _ =>
                {
                    if (!deletedDuringScan)
                    {
                        deletedDuringScan = true;
                        SearchSqlKit.DeleteAsync(fixture, a, 1).GetAwaiter().GetResult(); // ids[0], read by the first page
                    }
                },
                CancellationToken.None);
        }

        Assert.Equal(first.Generation, root.ReadCurrent());
        IReadOnlyDictionary<Guid, SearchDocument> index = engine.Committed(root.GenerationPath(first.Generation));
        Assert.Equal(ids[1..29].ToHashSet(), index.Keys.Where(ids.Contains).ToHashSet());

        FakeIndexHandle built = engine.Opened.Single();
        Guid[] scanned = [.. built.AppliedOrder.Where(ids.Contains)];
        Assert.Equal(scanned.OrderBy(id => id, Comparer<Guid>.Create(MessageIdOrder.Compare)), scanned);
        Assert.NotNull(root.ReadFeedState(first.Generation)?.SafeAt);

        // P20 (dz): the scan writes the placeholder of a message deleted before it (the catch-up that of one deleted during it).
        Assert.Contains(ids[29], built.DeletedOrder);
        Assert.Contains(ids[0], built.DeletedOrder);

        // Second rebuild, paced (P20 (eh)): the scan's rows at a rate of a third of them a second cannot take less than 3 s.
        int rows = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.messages;", CancellationToken.None);
        SearchRebuilder paced = new(engine, fixture.Resolve<ISearchFeedReader>(), fixture.Resolve<ISearchNodeSql>(), TimeProvider.System) { RowsPerSecond = Math.Max(1, rows / 3) };
        var pacedWatch = System.Diagnostics.Stopwatch.StartNew();
        using (IDisposable rebuildLock = root.TryLockRebuild()!)
        {
            Assert.Null(root.TryLockRebuild());
            RebuildResult second = await paced.RebuildAsync(root, rebuildLock, Settings, Retention, null, CancellationToken.None);
            Assert.Equal(second.Generation, root.ReadCurrent());
        }

        Assert.True(pacedWatch.Elapsed >= TimeSpan.FromSeconds(2.9), $"paced rebuild took {pacedWatch.Elapsed.TotalSeconds:F2} s");

        Assert.False(Directory.Exists(root.GenerationPath(first.Generation)));

        // A cancelled rebuild leaves the current generation alone and removes its own.
        string current = root.ReadCurrent()!;
        using var cancel = new CancellationTokenSource();
        using (IDisposable rebuildLock = root.TryLockRebuild()!)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                rebuilder.RebuildAsync(root, rebuildLock, Settings, Retention, _ => cancel.Cancel(), cancel.Token));
        }

        Assert.Equal(current, root.ReadCurrent());
        Assert.Equal([current], Directory.GetDirectories(_directory).Select(Path.GetFileName));

        // A rebuild that ran longer than the retention allows (changes made during its scan may be swept) is not swapped.
        using (IDisposable rebuildLock = root.TryLockRebuild()!)
        {
            await Assert.ThrowsAsync<SearchRebuildExpiredException>(() =>
                rebuilder.RebuildAsync(root, rebuildLock, Settings, TimeSpan.FromMilliseconds(1), null, CancellationToken.None));
        }

        Assert.Equal(current, root.ReadCurrent());
        Assert.Equal([current], Directory.GetDirectories(_directory).Select(Path.GetFileName));
    }

    [RequiresSqlServerFact]
    public async Task A_running_node_builds_its_first_index_serves_it_and_switches_to_a_rebuild()
    {
        var engine = new FakeIndexEngine();
        await using ServiceProvider services = NodeServices(engine, "search-node-test");
        SearchIndexHost host = services.GetRequiredService<SearchIndexHost>();
        using var stop = new CancellationTokenSource();
        await host.StartAsync(stop.Token);
        try
        {
            await WaitAsync(() => host.IsReady, "the node to become ready");
            var root = new SearchIndexRoot(_directory);
            string firstGeneration = root.ReadCurrent()!;

            Guid c = await fixture.CreateConversationAsync(CancellationToken.None);
            Guid id = SearchSqlKit.IdAt(await SearchSqlKit.SqlNowAsync(fixture));
            await SearchSqlKit.InsertMessageAsync(fixture, c, 1, id, "after start");
            await WaitAsync(() => ((FakeIndexHandle)host.Current!).Live.ContainsKey(id), "the new message to be indexed");

            // yanki search rebuild, as another process would run it.
            using (IDisposable rebuildLock = root.TryLockRebuild()!)
            {
                await NewRebuilder(engine).RebuildAsync(root, rebuildLock, Settings, Retention, null, CancellationToken.None);
            }

            string secondGeneration = root.ReadCurrent()!;
            await WaitAsync(() => host.Current?.Directory == root.GenerationPath(secondGeneration), "the node to switch");
            Assert.True(((FakeIndexHandle)host.Current!).Live.ContainsKey(id));
            await WaitAsync(() => !Directory.Exists(root.GenerationPath(firstGeneration)), "the old generation to be deleted");
        }
        finally
        {
            await stop.CancelAsync();
            await host.StopAsync(CancellationToken.None);
        }

        SearchNodeStatus row = Assert.Single(
            await fixture.Resolve<ISearchNodeStatusStore>().ReadAllAsync(CancellationToken.None), r => r.NodeId == "search-node-test");
        Assert.False(row.Ready);
        Assert.True(row.DocumentCount > 0);

        // While the service is stopped: a rebuild swaps, and an unfinished generation of a crashed rebuild stays behind.
        var stoppedRoot = new SearchIndexRoot(_directory);
        using (IDisposable rebuildLock = stoppedRoot.TryLockRebuild()!)
        {
            await NewRebuilder(engine).RebuildAsync(stoppedRoot, rebuildLock, Settings, Retention, null, CancellationToken.None);
        }

        string leftover = stoppedRoot.CreateGeneration(DateTime.UtcNow);
        await File.WriteAllTextAsync(Path.Combine(stoppedRoot.GenerationPath(leftover), "segment"), "message text");

        // The next start (a new process: another node id) deletes the leftover and the earlier process's status row.
        await using ServiceProvider restarted = NodeServices(engine, "search-node-test-2");
        SearchIndexHost second = restarted.GetRequiredService<SearchIndexHost>();
        using var stopSecond = new CancellationTokenSource();
        await second.StartAsync(stopSecond.Token);
        try
        {
            await WaitAsync(() => second.IsReady, "the restarted node to become ready");
            Assert.False(Directory.Exists(stoppedRoot.GenerationPath(leftover)));
            Assert.DoesNotContain(
                await fixture.Resolve<ISearchNodeStatusStore>().ReadAllAsync(CancellationToken.None), r => r.NodeId == "search-node-test");
        }
        finally
        {
            await stopSecond.CancelAsync();
            await second.StopAsync(CancellationToken.None);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private SearchRebuilder NewRebuilder(FakeIndexEngine engine) =>
        new(engine, fixture.Resolve<ISearchFeedReader>(), fixture.Resolve<ISearchNodeSql>(), TimeProvider.System);

    private ServiceProvider NodeServices(FakeIndexEngine engine, string nodeId)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISearchIndexEngine>(engine);
        services.AddSingleton<INodeInfo>(new NodeInfo(nodeId, NodeRole.Search, "0.0.0-test", "test-host", DateTimeOffset.UtcNow));
        services.AddSingleton(Options.Create(new SearchOptions
        {
            IndexDirectory = _directory,
            FeedMarginMs = 300,
            FeedPollIntervalMs = 50,
            FeedBatchSize = 50,
        }));
        services.AddSingleton(fixture.Resolve<ISearchFeedReader>());
        services.AddSingleton(fixture.Resolve<ISearchNodeSql>());
        services.AddSingleton(fixture.Resolve<ISearchNodeStatusStore>());
        services.AddSingleton<SearchNodeMetrics>();
        services.AddSingleton<SearchIndexHost>();
        return services.BuildServiceProvider();
    }

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 300; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("Timed out waiting for " + what + ".");
    }
}
