using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Search;
using Yanki.Search.Index;
using Yanki.Search.Query;

namespace Yanki.Search.Tests;

/// <summary>An index in a fresh temporary directory, removed on dispose.</summary>
internal sealed class TestIndex : IAsyncDisposable
{
    private readonly TestMeterFactory _meters = new();

    private TestIndex(string path, QueryPolicy policy)
    {
        Path = path;
        Engine = new LuceneSearchIndexEngine(NullLogger.Instance, _meters, TimeProvider.System, policy);
    }

    public string Path { get; }

    public LuceneSearchIndexEngine Engine { get; }

    public ISearchIndexHandle Handle { get; private set; } = null!;

    public static async Task<TestIndex> OpenAsync(QueryPolicy? policy = null)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yanki-search-tests", Guid.NewGuid().ToString("N"));
        var index = new TestIndex(path, policy ?? QueryPolicy.Default);
        index.Handle = await index.Engine.OpenAsync(path, CancellationToken.None);
        return index;
    }

    /// <summary>Closes the handle and opens the directory again (a restart).</summary>
    public async Task ReopenAsync()
    {
        await Handle.DisposeAsync();
        Handle = await Engine.OpenAsync(Path, CancellationToken.None);
    }

    /// <summary>Applies a batch (each deleted message becomes its placeholder) and refreshes: the batch is searchable on return.</summary>
    public async ValueTask ApplyAsync(IReadOnlyList<SearchDocument> upserts, params SearchDocument[] deleted)
    {
        await Handle.ApplyAsync(new SearchIndexBatch(upserts, [.. deleted.Select(Deletion)]), CancellationToken.None);
        Refresh();
    }

    /// <summary>Makes what was applied searchable, publishing <paramref name="searchable"/> with it.</summary>
    public void Refresh(params SearchableUpdate[] searchable) => ((IServingIndex)Handle).Refresh(searchable);

    /// <summary>A published value: highest seq <paramref name="high"/>, without the seqs of <paramref name="gaps"/> (pairs).</summary>
    public static SearchableUpdate Seqs(Guid conversation, long high, params long[] gaps) => new(conversation, new SearchableSeqs(high, gaps));

    public static SearchDeletion Deletion(SearchDocument message) => new(message.MessageId, message.ConversationId, message.Seq, message.CreatedAt);

    public async Task<SearchIndexPage> SearchAsync(string text, IReadOnlyList<SearchScope> scopes, int limit = 50, ReadOnlyMemory<byte> cursor = default, IReadOnlyList<Guid>? senders = null, DateTime? after = null, DateTime? before = null, bool hasFile = false) =>
        await Handle.SearchAsync(new SearchIndexQuery(text, scopes, senders ?? [], after, before, limit, cursor, hasFile), CancellationToken.None);

    /// <summary>Every page of a query, followed through its cursors.</summary>
    public async Task<List<SearchHitRecord>> SearchAllAsync(SearchIndexQuery query)
    {
        var all = new List<SearchHitRecord>();
        ReadOnlyMemory<byte> cursor = ReadOnlyMemory<byte>.Empty;
        for (int page = 0; page < 10_000; page++)
        {
            SearchIndexPage result = await Handle.SearchAsync(query with { Cursor = cursor }, CancellationToken.None);
            Assert.Equal(SearchIndexStatus.Ok, result.Status);
            Assert.True(result.Hits.Count <= query.Limit);
            all.AddRange(result.Hits);
            if (result.NextCursor.IsEmpty)
            {
                return all;
            }

            Assert.Equal(query.Limit, result.Hits.Count);
            cursor = result.NextCursor;
        }

        throw new InvalidOperationException("The cursor never ended.");
    }

    public async ValueTask DisposeAsync()
    {
        await Handle.DisposeAsync();
        _meters.Dispose();
        try
        {
            System.IO.Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A memory-mapped file can outlive the handle for a moment on Windows; the temp folder is cleaned later.
        }
    }

    public static SearchDocument Doc(Guid conversation, long seq, string body, DateTime at, Guid? sender = null, Guid? parent = null, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), conversation, seq, sender ?? Guid.Empty, at, parent, body);

    public static SearchScope Scope(Guid conversation, long visibleFromSeq = 1, long lastSeq = 0) => new(conversation, visibleFromSeq, lastSeq);

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (Meter meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}
