using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.Search.Feed;
using Yanki.Search.Hosting;

namespace Yanki.Search.Rebuild;

/// <summary>
/// Builds a new index beside the serving one and swaps (T9, P18 e). The index is a cache: a rebuild is a scan of SQL.
/// </summary>
/// <remarks>
/// <para><b>Steps.</b> (1) Take the rebuild lock and record the start. (2) Fix the change start: the newest change row older
/// than twice the margin; every change at or below it was committed (or rolled back) before the scan begins, so the scan
/// reads its result, and every later one is replayed. (3) Scan every message in time order (stored-id order, P18 e: an
/// index built in scan order cannot stop early), a deleted one as its placeholder (P20 (dz)), up to SQL Server's clock at
/// the start minus the margin, and commit with the settled cursor at that bound. (4) Catch up with an ordinary <see cref="SearchFeed"/> until it is caught up. (5) Commit,
/// close, and make the new generation current (one atomic rename). (6) Delete the old generation, or leave it to the
/// service that still has it open.</para>
/// <para><b>Crashes.</b> Before (5) the pointer still names the old generation (or none on a new node): the next start
/// serves the old index and deletes the unfinished one once it has opened the old one (<see cref="SearchIndexHost"/>,
/// under the rebuild lock), or the next rebuild deletes it first. After (5) the new one serves and the old one is deleted
/// the same way. A rebuild that did not finish is not resumed; it is started again.</para>
/// <para><b>Cost to SQL.</b> The scan reads <see cref="SearchFeedSettings.BatchSize"/> rows per statement through the
/// unique index on the id with one key lookup per row (no new index on <c>messages</c>, T16), under RCSI: no shared lock,
/// nothing held between pages. Its pages are spread over the table's history, away from the tail that sends write. On a
/// large, cold table the scan pulls much of <c>messages</c> through the buffer pool while sends run, so it can be paced
/// (<see cref="RowsPerSecond"/>, <c>Yanki:Search:RebuildRowsPerSecond</c>, P20 (eh); unpaced by default): a pause
/// lengthens the rebuild, which the retention check below must still cover.</para>
/// <para><b>Retention.</b> Before the swap the rebuild checks that no change after its change start can have been swept
/// (<see cref="SearchRebuildExpiredException"/>).</para>
/// </remarks>
public sealed class SearchRebuilder(
    ISearchIndexEngine engine,
    ISearchFeedReader reader,
    ISearchNodeSql sql,
    TimeProvider time,
    SearchNodeMetrics? metrics = null,
    ILogger<SearchRebuilder>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Commit the new index every this many scanned documents (a crash still restarts the rebuild).</summary>
    public int ScanCommitEvery { get; init; } = 200_000;

    /// <summary>Called once the change start is fixed (the status row shows it while the rebuild runs).</summary>
    public Action<long>? ChangeStartObserved { get; init; }

    /// <summary>
    /// Most rows the scan reads per second (0: no limit): after each page the scan waits, on the <see cref="TimeProvider"/>,
    /// until the rows read so far are within the rate since the scan began.
    /// </summary>
    public int RowsPerSecond { get; init; }

    /// <summary>
    /// Rebuilds into a new generation of <paramref name="root"/> and makes it current. The caller holds
    /// <paramref name="rebuildLock"/> (from <see cref="SearchIndexRoot.TryLockRebuild"/>).
    /// </summary>
    /// <param name="root">The index root.</param>
    /// <param name="rebuildLock">Proof the caller holds the rebuild lock.</param>
    /// <param name="settings">Feed settings (margin, batch).</param>
    /// <param name="retention">
    /// The change table's retention (<c>ChangeRetentionHours</c>). The change rows after the change start are protected
    /// from the sweep only while they are younger than it (no status row protects a rebuild's own cursor for longer, and a
    /// CLI rebuild writes none): a rebuild that ran so long that the sweep may have removed one of them fails before the
    /// swap with <see cref="SearchRebuildExpiredException"/>, and the previous index stays current.
    /// </param>
    /// <param name="progress">Called after each scanned page with the documents written so far.</param>
    /// <param name="cancellationToken">Cancels the rebuild; nothing is swapped then.</param>
    public async Task<RebuildResult> RebuildAsync(
        SearchIndexRoot root,
        IDisposable rebuildLock,
        SearchFeedSettings settings,
        TimeSpan retention,
        Action<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(rebuildLock);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retention, TimeSpan.Zero);

        root.DeleteLeftovers(keep: null);
        DateTime startedAt = await sql.ReadClockAsync(cancellationToken);
        long started = time.GetTimestamp();
        RebuildRecord? previous = root.ReadRebuildRecord();
        root.WriteRebuildRecord(new RebuildRecord(startedAt, previous?.CompletedAt, previous?.DocumentCount));

        string generation = root.CreateGeneration(startedAt);
        IDisposable? hold = root.HoldOpen(generation);
        ISearchIndexHandle? handle = null;
        bool swapped = false;
        try
        {
            handle = await engine.OpenAsync(root.GenerationPath(generation), cancellationToken);
            long changeStart = await sql.ReadChangeStartAsync(2 * settings.Margin, cancellationToken);
            SearchNodeLog.RebuildStarted(_logger, generation, changeStart);
            ChangeStartObserved?.Invoke(changeStart);

            // The scan's bound: ids up to the start minus the margin. Later ids come from the feed below.
            Guid bound = LargestIdAt(startedAt - settings.Margin);
            long scanned = await ScanAsync(handle, bound, changeStart, settings, progress, cancellationToken);
            await handle.CommitAsync(new SearchFeedPosition(bound, changeStart), cancellationToken);
            double scanSeconds = time.GetElapsedTime(started).TotalSeconds;
            SearchNodeLog.RebuildScanned(_logger, scanned, scanSeconds);

            var feed = new SearchFeed(handle, reader, sql, settings, new SearchFeedPosition(bound, changeStart), time, metrics, _logger);
            while (!(await feed.PollAsync(cancellationToken)).CaughtUp)
            {
            }

            await feed.CommitAsync(cancellationToken);

            // Every change after the change start was written after startedAt − 2 × margin; the sweep may delete one once it
            // is older than the retention. If that moment (less the guard) has passed, the catch-up may have missed an
            // edit or a deletion made during the scan: do not swap (RetentionRule with the scan's start as the safe point).
            DateTime checkedAt = await sql.ReadClockAsync(cancellationToken);
            if (RetentionRule.Behind(new RetentionState(checkedAt, null, null), retention, settings.Margin, startedAt - settings.Margin) is { } reason)
            {
                throw new SearchRebuildExpiredException(reason, checkedAt - startedAt, retention);
            }

            // The previous generation's node id goes with the index: the service that opens it deletes the status row an
            // earlier process wrote under that id (a process without a pinned id gets a new one), so no ghost row stays.
            string? old = root.ReadCurrent();
            string? previousNodeId = old is null ? null : root.ReadFeedState(old)?.NodeId;
            root.WriteFeedState(generation, new FeedState(feed.SafeAt, previousNodeId, feed.OpenGaps));
            long documents = handle.DocumentCount;
            SearchFeedPosition position = feed.Committed;
            await handle.DisposeAsync();
            handle = null;

            root.SetCurrent(generation);
            swapped = true;
            hold.Dispose();
            hold = null;
            DateTime completedAt = await sql.ReadClockAsync(cancellationToken);
            root.WriteRebuildRecord(new RebuildRecord(startedAt, completedAt, documents));
            if (old is not null && !root.TryDeleteGeneration(old))
            {
                // Still open in the service; it deletes the directory once it has switched to the new one.
            }

            double totalSeconds = time.GetElapsedTime(started).TotalSeconds;
            SearchNodeLog.RebuildCompleted(_logger, generation, documents, totalSeconds);
            return new RebuildResult(generation, documents, position, startedAt, completedAt);
        }
        finally
        {
            if (handle is not null)
            {
                await handle.DisposeAsync();
            }

            hold?.Dispose();
            if (!swapped)
            {
                root.TryDeleteGeneration(generation);
            }
        }
    }

    /// <summary>The largest stored message id whose UUIDv7 time is at most <paramref name="utc"/> (millisecond prefix, rest all ones).</summary>
    public static Guid LargestIdAt(DateTime utc)
    {
        long ms = Math.Clamp(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), 0, (1L << 48) - 1);
        Span<byte> bytes = stackalloc byte[16];
        bytes.Fill(0xFF);
        bytes[0] = (byte)(ms >> 40);
        bytes[1] = (byte)(ms >> 32);
        BinaryPrimitives.WriteUInt32BigEndian(bytes[2..], (uint)ms);
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>Waits until <paramref name="rows"/> read since <paramref name="started"/> are within <see cref="RowsPerSecond"/>.</summary>
    private async Task PaceAsync(long rows, long started, CancellationToken cancellationToken)
    {
        if (RowsPerSecond <= 0)
        {
            return;
        }

        TimeSpan ahead = TimeSpan.FromSeconds((double)rows / RowsPerSecond) - time.GetElapsedTime(started);
        if (ahead > TimeSpan.Zero)
        {
            await Task.Delay(ahead, time, cancellationToken);
        }
    }

    private async Task<long> ScanAsync(
        ISearchIndexHandle handle,
        Guid bound,
        long changeStart,
        SearchFeedSettings settings,
        Action<long>? progress,
        CancellationToken cancellationToken)
    {
        Guid? after = null;
        long scanned = 0;
        long sinceCommit = 0;
        long rows = 0;
        long scanStarted = time.GetTimestamp();
        while (true)
        {
            SearchFeedPage page = await reader.ReadForRebuildAsync(after, settings.BatchSize, cancellationToken);
            if (page.LastMessageId is null)
            {
                return scanned;
            }

            bool reachedBound = MessageIdOrder.Compare(page.LastMessageId.Value, bound) > 0;
            var documents = reachedBound
                ? page.Documents.Where(document => MessageIdOrder.Compare(document.MessageId, bound) <= 0).ToList()
                : page.Documents;
            var deletions = reachedBound
                ? page.Deletions.Where(deletion => MessageIdOrder.Compare(deletion.MessageId, bound) <= 0).ToList()
                : page.Deletions;
            if (documents.Count + deletions.Count > 0)
            {
                // Deleted messages too: their placeholders keep one document per seq (P20 (dz)).
                await handle.ApplyAsync(new SearchIndexBatch(documents, deletions), cancellationToken);
                scanned += documents.Count + deletions.Count;
                sinceCommit += documents.Count + deletions.Count;
                metrics?.RebuildWrote(documents.Count + deletions.Count);
            }

            rows += page.Documents.Count + page.Deletions.Count;
            await PaceAsync(rows, scanStarted, cancellationToken);

            progress?.Invoke(scanned);
            if (reachedBound)
            {
                return scanned;
            }

            after = page.LastMessageId;
            if (sinceCommit >= ScanCommitEvery)
            {
                // Durable progress for the index's own merges; the position is the scan point (a crash restarts the rebuild).
                await handle.CommitAsync(new SearchFeedPosition(after, changeStart), cancellationToken);
                sinceCommit = 0;
            }
        }
    }
}

/// <summary>Result of <see cref="SearchRebuilder.RebuildAsync"/>.</summary>
public sealed record RebuildResult(string Generation, long DocumentCount, SearchFeedPosition Position, DateTime StartedAt, DateTime CompletedAt);

/// <summary>
/// A rebuild ran so long that the change sweep may have removed a change made during its scan; it was not swapped and the
/// previous index stays current. The retention (<c>Yanki:Search:ChangeRetentionHours</c>) must be longer than a rebuild.
/// </summary>
public sealed class SearchRebuildExpiredException : Exception
{
    /// <summary>Creates the exception.</summary>
    public SearchRebuildExpiredException()
        : base("The search rebuild took longer than the change table's retention allows; it was not swapped.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public SearchRebuildExpiredException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and an inner exception.</summary>
    public SearchRebuildExpiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a rebuild that ran <paramref name="elapsed"/> against <paramref name="retention"/>.</summary>
    public SearchRebuildExpiredException(string reason, TimeSpan elapsed, TimeSpan retention)
        : base(string.Create(
            CultureInfo.InvariantCulture,
            $"The search rebuild ran {elapsed.TotalHours:F1} h, too close to the change table's retention of {retention.TotalHours:F1} h ({reason}): changes made during its scan may have been swept. It was not swapped; the previous index stays current. Raise Yanki:Search:ChangeRetentionHours above the rebuild's duration."))
    {
    }
}
