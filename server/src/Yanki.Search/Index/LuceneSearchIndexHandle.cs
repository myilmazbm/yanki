using System.Buffers;
using System.Globalization;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Lucene.Net.Util;
using Microsoft.Extensions.Logging;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using Yanki.Search.Analysis;
using Yanki.Search.Query;
using LuceneDirectory = Lucene.Net.Store.Directory;

namespace Yanki.Search.Index;

/// <summary>
/// One open index directory (<see cref="ISearchIndexHandle"/>). Writes go through one <see cref="IndexWriter"/>
/// (<see cref="TimeOrderMergePolicy"/>: only adjacent segments merge, so doc id order stays close to the order of
/// addition, P18 (e)); queries read a near-real-time reader. Applying a batch does not reopen it (P20 (ef)): a batch is
/// searchable after the next <see cref="Refresh"/>, which the feed calls on its own cadence together with the
/// values of what is searchable per conversation (<see cref="SearchableMap"/>), and durable once <see cref="CommitAsync"/> returns.
/// Every refreshed reader's segments have their time summaries before a query can acquire it
/// (<see cref="WarmingReaderManager"/>; merged segments get theirs from the writer's merged-segment warmer, off the
/// refresh). Readers are reference counted: a query holds its reader until its page is built, a refresh never closes a
/// reader in use.
/// A deleted or updated message's text (stored body and terms) stays in its segment's files until that segment is
/// rewritten; <see cref="PurgeDeletedTextAsync"/> rewrites every segment holding deleted documents (P20 (w)), and the
/// time the first not yet purged deletion became visible is stored with every commit (<see cref="DeletedTextSince"/>),
/// so the node's schedule survives a restart.
/// </summary>
internal sealed class LuceneSearchIndexHandle : ISearchIndexHandle, IDeletedTextPurge, IServingIndex
{
    /// <summary>
    /// The index format this code writes and reads (fields and analyzer chain); stored with every commit. 2 (P20 (eg)):
    /// placeholders for deleted messages, text fields without norms, and the stem rule of m3-search-stem. 3 (P20 (er)):
    /// technical loan words among the protected roots, and a seq placeholder where a repair found no row (P20 (es)).
    /// 4 (m3-search-speed): the sender as a term (<see cref="IndexFields.Sender"/>), so <c>from</c> can lead a walk.
    /// 5 (m4-search-files): a file message's attachment names in the text fields after the body, its attachments
    /// stored and the <c>has=file</c> term (<see cref="IndexFields.HasFile"/>); a format-4 index built at feature level 4
    /// would miss every file message's names and filter.
    /// Every change of the stem rule or its lists changes indexed terms and raises it (a test holds the stemmer's output
    /// to the format). An index of another format is refused (<see cref="InvalidDataException"/>) and the node rebuilds it.
    /// </summary>
    internal const string Format = "5";

    private const string FormatKey = "yanki.index.format";
    private const string MessageKey = "yanki.feed.message";
    private const string ChangeKey = "yanki.feed.change";
    private const string DeletedSinceKey = "yanki.deleted.since";
    private const string PurgeDurationKey = "yanki.purge.ms";

    /// <summary>Rounds of one purge pass (see <see cref="PurgeDeletedTextAsync"/>).</summary>
    private const int PurgeRounds = 3;

    private readonly LuceneDirectory _directory;
    private readonly IndexWriter _writer;
    private readonly TimeOrderMergePolicy _mergePolicy;
    private readonly WarmingReaderManager _readers;
    private readonly SearchableMap _searchable = new();
    private readonly QueryPolicy _policy;
    private readonly SearchIndexMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Action _closed;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Threading.Lock _commitGate = new();
    private volatile SearchFeedPosition? _committed;
    private long _deletedSince; // UTC ticks; 0: no deletion waits for a purge
    private long _lastPurgeMs = -1; // -1: never purged
    private int _purging;
    private int _unrefreshed;
    private Task? _merge;
    private int _active = 1;
    private int _disposed;

    private LuceneSearchIndexHandle(string path, LuceneDirectory directory, IndexWriter writer, TimeOrderMergePolicy mergePolicy, SearchFeedPosition? committed, IDictionary<string, string>? commitData, QueryPolicy policy, SearchIndexMetrics metrics, TimeProvider time, ILogger logger, Action closed)
    {
        Directory = path;
        _directory = directory;
        _writer = writer;
        _mergePolicy = mergePolicy;
        _committed = committed;
        _readers = new WarmingReaderManager(writer);
        _policy = policy;
        _metrics = metrics;
        _time = time;
        _logger = logger;
        _closed = closed;
        _deletedSince = ReadTicks(commitData, DeletedSinceKey) ?? 0;
        _lastPurgeMs = ReadTicks(commitData, PurgeDurationKey) ?? -1;

        // An index written before the schedule was stored: its deletions count from now.
        NoteDeletions();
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

    /// <inheritdoc />
    public DateTime? DeletedTextSince => Interlocked.Read(ref _deletedSince) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    /// <inheritdoc />
    public TimeSpan? LastPurgeDuration => Interlocked.Read(ref _lastPurgeMs) is var ms and >= 0 ? TimeSpan.FromMilliseconds(ms) : null;

    /// <summary>Opens (or creates) the index in <paramref name="path"/>, a fully qualified directory.</summary>
    internal static LuceneSearchIndexHandle Open(string path, QueryPolicy policy, SearchIndexMetrics metrics, TimeProvider time, ILogger logger, Action closed)
    {
        System.IO.Directory.CreateDirectory(path);
        LuceneDirectory directory = FSDirectory.Open(new DirectoryInfo(path));
        IndexWriter? writer = null;
        try
        {
            bool exists = DirectoryReader.IndexExists(directory);
            var mergePolicy = new TimeOrderMergePolicy();

            // One queue slot more than the default: the purge's merge (at most one at a time) takes one, so the feed's
            // refresh stalls no sooner than without a purge (the scheduler stalls callers once its queue is full).
            var scheduler = new ConcurrentMergeScheduler();
            scheduler.SetMaxMergesAndThreads(ConcurrentMergeScheduler.DEFAULT_MAX_MERGE_COUNT + 1, ConcurrentMergeScheduler.DEFAULT_MAX_THREAD_COUNT);
            var config = new IndexWriterConfig(TextAnalysis.Version, TextAnalysis.Indexing)
            {
                OpenMode = OpenMode.CREATE_OR_APPEND,
                MergePolicy = mergePolicy,
                MergeScheduler = scheduler,

                // A merged segment's time summary is computed on the merge's thread before the merge is visible, so neither
                // the next refresh nor a query pays for it (P20 (ee)).
                MergedSegmentWarmer = new TimeSummaryWarmer(),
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

            var handle = new LuceneSearchIndexHandle(path, directory, writer, mergePolicy, position, exists ? writer.CommitData : null, policy, metrics, time, logger, closed);
            SearchIndexLog.Opened(logger, writer.NumDocs, position is not null, !exists);
            return handle;
        }
        catch (Exception ex) when (ex is CorruptIndexException or IndexFormatTooOldException or IndexFormatTooNewException)
        {
            writer?.Rollback();
            directory.Dispose();
            throw new InvalidDataException("The search index directory holds an index this version cannot read; rebuild it.", ex);
        }
        catch
        {
            writer?.Rollback();
            directory.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public bool HasUnrefreshed => Volatile.Read(ref _unrefreshed) != 0;

    /// <summary>The values published with the refreshes (read before a query acquires its reader).</summary>
    internal SearchableMap Searchable => _searchable;

    /// <summary>Whether every segment of the current reader has its time summary (a query would otherwise compute one; tests).</summary>
    internal bool EverySegmentSummarized()
    {
        Enter();
        try
        {
            DirectoryReader reader = _readers.Acquire();
            try
            {
                return reader.Leaves.All(leaf => LeafTimeInfo.IsComputed(leaf.AtomicReader));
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
            // Every write replaces the document with the same key (Lucene applies the delete and the add together for
            // any reader), so a message has one live document whatever came before: an edit replaces its text, a
            // deletion replaces it with its placeholder (P20 (dz)), a deletion of a message never indexed adds one.
            // Upserts first, deletions last: a message deleted in the same batch stays deleted (a deletion is final).
            foreach (SearchDocument document in batch.Upserts)
            {
                _writer.UpdateDocument(IndexFields.IdTerm(document.MessageId), IndexFields.Create(document));
            }

            foreach (SearchDeletion deleted in batch.Deletions)
            {
                _writer.UpdateDocument(IndexFields.IdTerm(deleted.MessageId), IndexFields.CreatePlaceholder(deleted));
            }

            Volatile.Write(ref _unrefreshed, 1);
        }
        finally
        {
            Exit();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public void Refresh(IReadOnlyList<SearchableUpdate> searchable)
    {
        ArgumentNullException.ThrowIfNull(searchable);
        Enter();
        try
        {
            // Cleared first: a batch applied while the reader reopens (a purge's apply cannot; the feed serializes its
            // own) is marked again and waits for the next refresh.
            Volatile.Write(ref _unrefreshed, 0);
            _readers.MaybeRefreshBlocking();

            // Only now: every seq a value calls applied was applied before this refresh began, so the reader a query
            // acquires after reading the value holds it (SearchableMap).
            _searchable.Publish(searchable);

            // The purge clock starts when a deletion (or an edit's old document) becomes visible.
            NoteDeletions();
        }
        finally
        {
            Exit();
        }
    }

    /// <inheritdoc />
    public async Task<IndexWarmUpResult> WarmUpAsync(TimeSpan readLimit, CancellationToken cancellationToken)
    {
        Enter();
        try
        {
            DirectoryReader reader = _readers.Acquire();
            try
            {
                return await IndexWarmUp.RunAsync(reader, readLimit, _time, cancellationToken);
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

    /// <inheritdoc />
    public ValueTask CommitAsync(SearchFeedPosition position, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(position);
        cancellationToken.ThrowIfCancellationRequested();
        Enter();
        try
        {
            lock (_commitGate)
            {
                CommitLocked(position);
            }
        }
        finally
        {
            Exit();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<bool> PurgeDeletedTextAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _purging, 1) == 1)
        {
            return false;
        }

        try
        {
            long started = _time.GetTimestamp();
            long startedAt = _time.GetUtcNow().UtcTicks;
            long since = Interlocked.Read(ref _deletedSince);
            if (!TryEnter())
            {
                return false;
            }

            HashSet<string> before;
            try
            {
                before = SegmentsWithDeletions();
            }
            finally
            {
                Exit();
            }

            // A segment that a natural merge holds when the pass reaches it is skipped; its deletions would then wait a
            // whole period more. So each round first lets running merges end, and a segment that held deletions at the
            // start and still exists unrewritten afterwards sends the pass round again.
            HashSet<string> left = before;
            for (int round = 0; round < PurgeRounds && left.Count > 0; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await MergeAsync(_writer.WaitForMerges))
                {
                    return false;
                }

                foreach (string segment in left)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // One segment per call (TimeOrderMergePolicy.PurgeSegment): at most one purge merge waits in the
                    // writer's merge scheduler, so the feed's refresh never stalls behind the pass. The segment is
                    // rewritten on its own: doc id order inside it is the old order, so the time order the early stop
                    // reads (LeafTimeInfo) is kept, and no segment grows. Deletions that reach it while it is rewritten
                    // are carried into the new one and wait for the next pass.
                    bool merged = await MergeAsync(() =>
                    {
                        _mergePolicy.PurgeSegment = segment;
                        try
                        {
                            _writer.ForceMergeDeletes(doWait: true);
                        }
                        finally
                        {
                            _mergePolicy.PurgeSegment = null;
                        }
                    });
                    if (!merged || !TryEnter())
                    {
                        return false;
                    }

                    try
                    {
                        // Queries move to the rewritten segment, and a commit releases the old one's files: they go once
                        // no reader holds them (a query still running on them keeps them until it ends). So the pass
                        // needs about one segment of extra disk, not a copy of every segment it rewrites.
                        _readers.MaybeRefreshBlocking();
                        lock (_commitGate)
                        {
                            CommitLocked(_committed);
                        }

                        _writer.DeleteUnusedFiles();
                    }
                    finally
                    {
                        Exit();
                    }
                }

                if (!TryEnter())
                {
                    return false;
                }

                try
                {
                    left = SegmentsWithDeletions();
                    left.IntersectWith(before);
                }
                finally
                {
                    Exit();
                }
            }

            if (!TryEnter())
            {
                return false;
            }

            try
            {
                lock (_commitGate)
                {
                    Interlocked.Exchange(ref _lastPurgeMs, (long)_time.GetElapsedTime(started).TotalMilliseconds);

                    // Every deletion still in the files reached the index after the pass began, unless a segment was
                    // never rewritten: then the old clock stays and the node tries again after DeletedTextSchedule's wait.
                    Interlocked.Exchange(ref _deletedSince, left.Count > 0 && since > 0 ? since : HasDeletions() ? startedAt : 0);
                    CommitLocked(_committed);
                }

                _writer.DeleteUnusedFiles();
                return left.Count == 0;
            }
            finally
            {
                Exit();
            }
        }
        finally
        {
            Volatile.Write(ref _purging, 0);
        }
    }

    /// <inheritdoc />
    public ValueTask<SearchIndexPage> SearchAsync(SearchIndexQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Enter();
        long started = _time.GetTimestamp();

        // What is searchable of each scope, read before the reader is acquired: never newer than that reader
        // (SearchableMap). Up to 20,000 scopes: pooled, not an allocation per query. A request outside the bounds reads
        // none; the compile refuses it.
        int scopeCount = query?.Scopes is { Count: > 0 and <= SearchOptions.MaxScopes } scopes ? scopes.Count : 0;
        SearchableSeqs?[] searchable = ArrayPool<SearchableSeqs?>.Shared.Rent(Math.Max(1, scopeCount));
        try
        {
            if (scopeCount > 0)
            {
                _searchable.Read(query!.Scopes, searchable);
            }

            SearchIndexStatus status = CompiledQuery.TryCompile(query!, searchable.AsSpan(0, scopeCount), out CompiledQuery? compiled);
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
                SearchIndexPage page = Search(reader, query!, compiled, cancellationToken);
                _metrics.Query(_time.GetElapsedTime(started).TotalMilliseconds, SearchIndexMetrics.Ok);
                return ValueTask.FromResult(page);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // The caller went away: not a failure of the index.
            }
            catch
            {
                _metrics.Query(_time.GetElapsedTime(started).TotalMilliseconds, SearchIndexMetrics.Failed);
                throw;
            }
            finally
            {
                _readers.Release(reader);
            }
        }
        finally
        {
            ArrayPool<SearchableSeqs?>.Shared.Return(searchable, clearArray: true);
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

            // Aborts a running purge's merges (their partial files are dropped; the last commit stays).
            _writer.Rollback();
            if (Volatile.Read(ref _merge) is { } merge)
            {
                await merge.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
            }

            _directory.Dispose();
            SearchIndexLog.Closed(_logger);
        }
        finally
        {
            _closed();
        }
    }

    /// <summary>
    /// Runs a writer call that can last long (a merge) outside <see cref="Enter"/>, so that disposal aborts it (Rollback)
    /// instead of waiting for it. False when the handle was disposed before or meanwhile.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Only once disposed: the Rollback that aborts the merge makes it throw whatever it was doing.")]
    private async Task<bool> MergeAsync(Action merge)
    {
        if (!TryEnter())
        {
            return false;
        }

        Task task;
        try
        {
            // Started while entered, so a disposal that waits for the drain sees it and waits for its end.
            task = Task.Run(merge, CancellationToken.None);
            Volatile.Write(ref _merge, task);
        }
        finally
        {
            Exit();
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception) when (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        return true;
    }

    private SearchIndexPage Search(DirectoryReader reader, SearchIndexQuery query, CompiledQuery compiled, CancellationToken cancellationToken)
    {
        if (compiled.Cursor?.Typo == true)
        {
            // A typo cursor of a query with more terms than the policy allows (one an older build gave) expands
            // to nothing: the list stays typo-tolerant in name and continues with the strict results after the cursor.
            var frequencies = new Dictionary<string, long>(StringComparer.Ordinal);
            compiled = compiled.WithTypo(TypoExpansion.Expand(reader, compiled, _policy, new QueryWork(cancellationToken, _policy.CancellationProbe), frequencies), frequencies);
        }

        IReadOnlyList<Collected> hits = Walk(reader, compiled, cancellationToken);
        if (_policy.TypoEnabled && !compiled.Typo && compiled.Cursor is null && compiled.Text.Clauses.Count > 0 && hits.Count < compiled.Limit)
        {
            // K9: typo tolerance only when results are few. The typo-tolerant list holds every strict result too
            // (each clause keeps its exact and stem forms), so the first page is simply replaced. The strict walk
            // collected fewer than a page, so it ran to the end and its results are all the strict ones: the typo walk
            // starts from them and looks only for documents that need an alternative (m3-search-speed). A query of more
            // terms than TypoMaxTerms gets no alternative (P20 (he) (1)), so its strict page stands.
            var frequencies = new Dictionary<string, long>(StringComparer.Ordinal);
            IReadOnlyList<string>[] typo = TypoExpansion.Expand(reader, compiled, _policy, new QueryWork(cancellationToken, _policy.CancellationProbe), frequencies);
            if (typo.Any(t => t.Count > 0))
            {
                compiled = compiled.WithTypo(typo, frequencies);
                hits = Walk(reader, compiled, cancellationToken, strict: hits);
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

    /// <summary>
    /// One walk: the form (P20 (eb): the rule, or the forced form), the walk, and its log line (the form, both
    /// estimates and the work; no text, no id).
    /// </summary>
    private IReadOnlyList<Collected> Walk(DirectoryReader reader, CompiledQuery compiled, CancellationToken cancellationToken, IReadOnlyList<Collected>? strict = null)
    {
        long started = _time.GetTimestamp();
        var work = new QueryWork(cancellationToken, _policy.CancellationProbe);
        (IReadOnlyList<Collected> hits, FormChoice choice) = QueryWalk.RunChosen(reader, compiled, _policy, work, strict);
        double elapsedMs = _time.GetElapsedTime(started).TotalMilliseconds;
        SearchIndexLog.Walked(
            _logger,
            choice.Form,
            choice.Forced,
            choice.TermCost,
            choice.ConversationCost,
            work.Segments,
            work.Seeks,
            work.Postings,
            work.Advances,
            work.Candidates,
            work.Counted,
            work.Deferred,
            work.RunnerWindows,
            hits.Count,
            elapsedMs);
        return hits;
    }

    private SearchHitRecord Hit(DirectoryReader reader, Collected hit, CompiledQuery compiled)
    {
        AtomicReader leaf = reader.Leaves[hit.Leaf].AtomicReader;
        Document stored = leaf.Document(hit.Doc, IndexFields.HitStoredFields);
        string body = stored.Get(IndexFields.Body, CultureInfo.InvariantCulture) ?? string.Empty;
        BytesRef? parentBytes = stored.GetBinaryValue(IndexFields.Parent);
        Guid? parent = parentBytes is { Length: 16 } p ? new Guid(p.Bytes.AsSpan(p.Offset, 16)) : null;
        var terms = new HighlightTerms(compiled, hit.Key.Class);
        (string snippet, IReadOnlyList<SearchHighlight> highlights) = Snippets.Build(body, terms, _policy.SnippetLength);
        return new SearchHitRecord(
            IndexFields.Join(hit.Key.IdHigh, hit.Key.IdLow),
            IndexFields.Join(Get(leaf, IndexFields.ConversationHigh, hit.Doc), Get(leaf, IndexFields.ConversationLow, hit.Doc)),
            Get(leaf, IndexFields.Seq, hit.Doc),
            IndexFields.Join(Get(leaf, IndexFields.SenderHigh, hit.Doc), Get(leaf, IndexFields.SenderLow, hit.Doc)),
            new DateTime(hit.Key.Ticks, DateTimeKind.Utc),
            parent,
            snippet,
            highlights,
            Files(stored, terms));
    }

    /// <summary>The stored attachments of a hit, each with the ranges of its name that matched; null when it has none.</summary>
    private static SearchAttachment[]? Files(Document stored, HighlightTerms terms)
    {
        string[] values = stored.GetValues(IndexFields.Files, CultureInfo.InvariantCulture);
        if (values.Length == 0)
        {
            return null;
        }

        var files = new List<SearchAttachment>(values.Length);
        foreach (string value in values)
        {
            if (IndexFields.DecodeFile(value) is { } file)
            {
                files.Add(file with { Highlights = Snippets.NameHighlights(file.Name, terms) });
            }
        }

        return files.Count == 0 ? null : [.. files];
    }

    private static long Get(AtomicReader leaf, string field, int doc) => leaf.GetNumericDocValues(field)!.Get(doc);

    /// <summary>Computes a merged segment's time summary before the merge is visible (<see cref="LeafTimeInfo"/>).</summary>
    private sealed class TimeSummaryWarmer : IndexWriter.IndexReaderWarmer
    {
        public override void Warm(AtomicReader reader) => LeafTimeInfo.Compute(reader);
    }

    /// <summary>Commits with <paramref name="position"/> and the purge schedule. Hold <see cref="_commitGate"/>.</summary>
    private void CommitLocked(SearchFeedPosition? position)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal) { [FormatKey] = Format };
        if (position is not null)
        {
            data[MessageKey] = position.MessageId?.ToString("D", CultureInfo.InvariantCulture) ?? string.Empty;
            data[ChangeKey] = position.ChangeId.ToString(CultureInfo.InvariantCulture);
        }

        long since = Interlocked.Read(ref _deletedSince);
        if (since > 0)
        {
            data[DeletedSinceKey] = since.ToString(CultureInfo.InvariantCulture);
        }

        long purgeMs = Interlocked.Read(ref _lastPurgeMs);
        if (purgeMs >= 0)
        {
            data[PurgeDurationKey] = purgeMs.ToString(CultureInfo.InvariantCulture);
        }

        _writer.SetCommitData(data);
        _writer.Commit();
        _committed = position;
    }

    /// <summary>Starts the purge clock at the first deletion the current reader shows (an edit deletes the old document).</summary>
    private void NoteDeletions()
    {
        if (Interlocked.Read(ref _deletedSince) == 0 && HasDeletions())
        {
            Interlocked.CompareExchange(ref _deletedSince, _time.GetUtcNow().UtcTicks, 0);
        }
    }

    /// <summary>Names of the current reader's segments that hold deleted documents. Hold <see cref="Enter"/>.</summary>
    private HashSet<string> SegmentsWithDeletions()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        DirectoryReader reader = _readers.Acquire();
        try
        {
            foreach (AtomicReaderContext leaf in reader.Leaves)
            {
                if (leaf.AtomicReader is SegmentReader segment && segment.NumDeletedDocs > 0)
                {
                    names.Add(segment.SegmentName);
                }
            }
        }
        finally
        {
            _readers.Release(reader);
        }

        return names;
    }

    private bool HasDeletions()
    {
        DirectoryReader reader = _readers.Acquire();
        try
        {
            return reader.HasDeletions;
        }
        finally
        {
            _readers.Release(reader);
        }
    }

    private static long? ReadTicks(IDictionary<string, string>? data, string key) =>
        data is not null && data.TryGetValue(key, out string? text)
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            ? value
            : null;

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
