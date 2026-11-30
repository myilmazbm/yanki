using System.Globalization;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Lucene.Net.Util;
using Microsoft.Extensions.Logging;
using Yanki.Core.Search;
using Yanki.Search.Analysis;
using Yanki.Search.Query;
using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.Search.Index;

/// <summary>
/// One open index directory (<see cref="ISearchIndexHandle"/>). Writes go through one <see cref="IndexWriter"/>
/// (<see cref="LogByteSizeMergePolicy"/>: only adjacent segments merge, so doc id order stays close to the order of
/// addition, P18 (e)); queries read a near-real-time reader that is refreshed after every applied batch, so a batch is
/// searchable when <see cref="ApplyAsync"/> returns and durable once <see cref="CommitAsync"/> returns. Readers are
/// reference counted: a query holds its reader until its page is built, a refresh never closes a reader in use.
/// A deleted or updated message's stored body stays in its segment's files until that segment is merged; a segment
/// above the merge policy's size limit is not merged again, so there is no bound short of a rebuild yet (T9 asks for a
/// documented bound: open for the lead).
/// </summary>
internal sealed class LuceneSearchIndexHandle : ISearchIndexHandle
{
    /// <summary>The index format this code writes and reads (fields and analyzer chain); stored with every commit.</summary>
    internal const string Format = "1";

    private const string FormatKey = "yanki.index.format";
    private const string MessageKey = "yanki.feed.message";
    private const string ChangeKey = "yanki.feed.change";

    private readonly LuceneDirectory _directory;
    private readonly IndexWriter _writer;
    private readonly ReaderManager _readers;
    private readonly QueryPolicy _policy;
    private readonly SearchIndexMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Action _closed;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile SearchFeedPosition? _committed;
    private int _active = 1;
    private int _disposed;

    private LuceneSearchIndexHandle(string path, LuceneDirectory directory, IndexWriter writer, SearchFeedPosition? committed, QueryPolicy policy, SearchIndexMetrics metrics, TimeProvider time, ILogger logger, Action closed)
    {
        Directory = path;
        _directory = directory;
        _writer = writer;
        _committed = committed;
        _readers = new ReaderManager(writer, true);
        _policy = policy;
        _metrics = metrics;
        _time = time;
        _logger = logger;
        _closed = closed;
    }

    /// <inheritdoc />
    public string Directory { get; }

    /// <inheritdoc />
    public long DocumentCount
    {
        get
        {
            // Held like a query so a concurrent DisposeAsync cannot close the writer under the read; 0 once disposed.
            if (!TryEnter())
            {
                return 0;
            }

            try
            {
                return _writer.NumDocs;
            }
            finally
            {
                Exit();
            }
        }
    }

    /// <inheritdoc />
    public SearchFeedPosition? CommittedPosition => _committed;

    /// <summary>Opens (or creates) the index in <paramref name="path"/>, a fully qualified directory.</summary>
    internal static LuceneSearchIndexHandle Open(string path, QueryPolicy policy, SearchIndexMetrics metrics, TimeProvider time, ILogger logger, Action closed)
    {
        System.IO.Directory.CreateDirectory(path);
        LuceneDirectory directory = FSDirectory.Open(new DirectoryInfo(path));
        IndexWriter? writer = null;
        try
        {
            bool exists = DirectoryReader.IndexExists(directory);
            var config = new IndexWriterConfig(TextAnalysis.Version, TextAnalysis.Indexing)
            {
                OpenMode = OpenMode.CREATE_OR_APPEND,
                MergePolicy = new LogByteSizeMergePolicy(),
            };
            writer = new IndexWriter(directory, config);
            SearchFeedPosition? position = null;
            if (exists)
            {
                position = ReadPosition(writer.CommitData);
            }
            else
            {
                writer.SetCommitData(new Dictionary<string, string>(StringComparer.Ordinal) { [FormatKey] = Format });
                writer.Commit();
            }

            var handle = new LuceneSearchIndexHandle(path, directory, writer, position, policy, metrics, time, logger, closed);
            SearchIndexLog.Opened(logger, writer.NumDocs, position is not null, !exists);
            return handle;
        }
        catch
        {
            writer?.Rollback();
            directory.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public ValueTask ApplyAsync(SearchIndexBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.Upserts.Count == 0 && batch.Deletions.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        Enter();
        try
        {
            // Upserts first, deletions last: a message deleted in the same batch stays deleted (a deletion is final).
            foreach (SearchDocument document in batch.Upserts)
            {
                _writer.UpdateDocument(IndexFields.IdTerm(document.MessageId), IndexFields.Create(document));
            }

            foreach (Guid deleted in batch.Deletions)
            {
                _writer.DeleteDocuments(IndexFields.IdTerm(deleted));
            }

            _readers.MaybeRefreshBlocking();
        }
        finally
        {
            Exit();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(position);
        cancellationToken.ThrowIfCancellationRequested();
        Enter();
        try
        {
            _writer.SetCommitData(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [FormatKey] = Format,
                [MessageKey] = position.MessageId?.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty,
                [ChangeKey] = position.ChangeId.ToString(CultureInfo.InvariantCulture),
            });
            _writer.Commit();
            _committed = position;
        }
        finally
        {
            Exit();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Enter();
        long started = _time.GetTimestamp();
        try
        {
            SearchIndexStatus status = CompiledQuery.TryCompile(query, out CompiledQuery? compiled);
            if (status != SearchIndexStatus.Ok || compiled is null)
            {
                string refused = status == SearchIndexStatus.InvalidCursor ? SearchIndexMetrics.InvalidCursor : SearchIndexMetrics.InvalidQuery;
                SearchIndexLog.Refused(_logger, refused);
                _metrics.Query(_time.GetElapsedTime(started).TotalMilliseconds, refused);
                return ValueTask.FromResult(new SearchIndexPage(status, [], ReadOnlyMemory<byte>.Empty));
            }

            DirectoryReader reader = _readers.Acquire();
            try
            {
                SearchIndexPage page = Search(reader, query, compiled, cancellationToken);
                _metrics.Query(_time.GetElapsedTime(started).TotalMilliseconds, SearchIndexMetrics.Ok);
                return ValueTask.FromResult(page);
            }
            finally
            {
                _readers.Release(reader);
            }
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Waits for running queries and writes, then closes the index without committing what was applied since the last commit.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        Exit();
        await _drained.Task.ConfigureAwait(false);
        try
        {
            _readers.Dispose();
            _writer.Rollback();
            _directory.Dispose();
            SearchIndexLog.Closed(_logger);
        }
        finally
        {
            _closed();
        }
    }

    private SearchIndexPage Search(DirectoryReader reader, SearchIndexQuery query, CompiledQuery compiled, CancellationToken cancellationToken)
    {
        if (compiled.Cursor?.Typo == true)
        {
            compiled = compiled.WithTypo(TypoExpansion.Expand(reader, compiled, _policy));
        }

        IReadOnlyList<Collected> hits = Walk(reader, compiled, cancellationToken);
        if (_policy.TypoEnabled && !compiled.Typo && compiled.Cursor is null && compiled.Text.Clauses.Count > 0 && hits.Count < compiled.Limit)
        {
            // K9: typo tolerance only when results are few. The typo-tolerant list holds every strict result too
            // (each clause keeps its exact and stem forms), so the first page is simply replaced.
            IReadOnlyList<string>[] typo = TypoExpansion.Expand(reader, compiled, _policy);
            if (typo.Any(t => t.Count > 0))
            {
                compiled = compiled.WithTypo(typo);
                hits = Walk(reader, compiled, cancellationToken);
            }
        }

        int count = Math.Min(hits.Count, compiled.Limit);
        var results = new SearchHitRecord[count];
        for (int i = 0; i < count; i++)
        {
            results[i] = Hit(reader, hits[i], compiled);
        }

        ReadOnlyMemory<byte> next = hits.Count > compiled.Limit
            ? new SearchCursor(hits[compiled.Limit - 1].Key, compiled.Typo).Encode(query)
            : ReadOnlyMemory<byte>.Empty;
        return new SearchIndexPage(SearchIndexStatus.Ok, results, next);
    }

    private IReadOnlyList<Collected> Walk(DirectoryReader reader, CompiledQuery compiled, CancellationToken cancellationToken)
    {
        long driving = reader.NumDocs;
        if (compiled.Text.Clauses.Count > 0)
        {
            driving = TermCandidates.DrivingChoices(compiled)
                .Select(stems => stems.Sum(s => (long)reader.DocFreq(new Term(IndexFields.Stem, s))))
                .Min();
        }

        var shape = new QueryShape(reader.NumDocs, driving, compiled.Scopes.VisibleDocuments, compiled.Scopes.Count, reader.Leaves.Count, compiled.Limit + 1);
        FilterForm form = _policy.Selector.Select(shape);
        IReadOnlyList<Collected> hits = QueryWalk.Run(reader, compiled, form, _policy, cancellationToken, out long candidates);
        SearchIndexLog.Walked(_logger, form, candidates, hits.Count);
        return hits;
    }

    private SearchHitRecord Hit(DirectoryReader reader, Collected hit, CompiledQuery compiled)
    {
        AtomicReader leaf = reader.Leaves[hit.Leaf].AtomicReader;
        Document stored = leaf.Document(hit.Doc, IndexFields.HitStoredFields);
        string body = stored.Get(IndexFields.Body, CultureInfo.InvariantCulture) ?? string.Empty;
        BytesRef? parentBytes = stored.GetBinaryValue(IndexFields.Parent);
        Guid? parent = parentBytes is { Length: 16 } p ? new Guid(p.Bytes.AsSpan(p.Offset, 16)) : null;
        (string snippet, IReadOnlyList<SearchHighlight> highlights) = Snippets.Build(body, compiled, _policy.SnippetLength);
        return new SearchHitRecord(
            IndexFields.Join(hit.Key.IdHigh, hit.Key.IdLow),
            IndexFields.Join(Get(leaf, IndexFields.ConversationHigh, hit.Doc), Get(leaf, IndexFields.ConversationLow, hit.Doc)),
            Get(leaf, IndexFields.Seq, hit.Doc),
            IndexFields.Join(Get(leaf, IndexFields.SenderHigh, hit.Doc), Get(leaf, IndexFields.SenderLow, hit.Doc)),
            new DateTime(hit.Key.Ticks, DateTimeKind.Utc),
            parent,
            snippet,
            highlights);
    }

    private static long Get(AtomicReader leaf, string field, int doc) => leaf.GetNumericDocValues(field)!.Get(doc);

    private static SearchFeedPosition? ReadPosition(IDictionary<string, string>? data)
    {
        if (data is null || !data.TryGetValue(FormatKey, out string? format))
        {
            throw new InvalidDataException("The search index directory holds an index this version did not write; rebuild it.");
        }

        if (!string.Equals(format, Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"The search index has format {format}, this version reads {Format}; rebuild it.");
        }

        if (!data.TryGetValue(ChangeKey, out string? change))
        {
            return null;
        }

        if (!long.TryParse(change, NumberStyles.None, CultureInfo.InvariantCulture, out long changeId)
            || !data.TryGetValue(MessageKey, out string? message))
        {
            throw new InvalidDataException("The search index's stored feed position cannot be read; rebuild it.");
        }

        if (message.Length == 0)
        {
            return new SearchFeedPosition(null, changeId);
        }

        return Guid.TryParseExact(message, "D", out Guid messageId)
            ? new SearchFeedPosition(messageId, changeId)
            : throw new InvalidDataException("The search index's stored feed position cannot be read; rebuild it.");
    }

    private void Enter()
    {
        ObjectDisposedException.ThrowIf(!TryEnter(), this);
    }

    private bool TryEnter()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _active);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Exit();
            return false;
        }

        return true;
    }

    private void Exit()
    {
        if (Interlocked.Decrement(ref _active) == 0)
        {
            _drained.TrySetResult();
        }
    }
}
