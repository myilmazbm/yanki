using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Configuration;
using Yanki.Core.Ids;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.Search.Hosting;
using Yanki.Search.Index;
using Yanki.Search.Rebuild;

namespace Yanki.Search.Feed;

/// <summary>
/// Keeps one index current from SQL (T9). One instance per open index; not thread-safe (the owner calls
/// <see cref="PollAsync"/> and <see cref="CommitAsync"/> from one loop).
/// </summary>
/// <remarks>
/// <para><b>Positions.</b> Two cursors are kept. The <i>settled</i> message cursor advances only through the settle read:
/// every committed id up to SQL Server's clock minus the margin (M2's catch-up margin; the margin exceeds the time from
/// making an id to committing its row). The change cursor advances only over the gapless prefix of
/// <c>message_changes</c> (<see cref="ISearchFeedReader.ReadChangesAsync"/>). Only these two are committed with the
/// index, so a restart resumes where nothing behind it can be missing.</para>
/// <para><b>Latency.</b> Waiting a margin before indexing a new message would put the commit-to-searchable delay above
/// the margin. So a third, eager cursor reads committed messages up to the clock now and applies them at once; their ids
/// are remembered until the settle read passes them. The settle read then costs one range of the id index (keys only):
/// an id it finds that the eager read did not apply committed late and is read and applied then. Applying is idempotent
/// (a document replaces the one with the same id) and every read returns the message's current state, applied in read
/// order, so the last state read wins.</para>
/// <para><b>Repair.</b> A row whose commit came later than the margin after its id was made is below the settled cursor
/// before it is visible. <see cref="SeqGapTracker"/> finds it from the gapless seq, and the conversation's range is read
/// again; a periodic tail audit compares <c>conversations.last_seq</c> for recently active conversations, which finds a
/// missed last message.</para>
/// <para><b>Placeholders.</b> Every row a read returns is applied, a deleted one as a deletion (its placeholder, P20
/// (dz)): the index keeps one document per seq on every path (eager, settle, repair, changes).</para>
/// <para><b>Searchable.</b> Applying does not make a row searchable (P20 (ef)). <see cref="RefreshIfDue"/> refreshes the
/// index when something was applied (or a published value changed) and <see cref="SearchFeedSettings.RefreshInterval"/>
/// has passed since the last refresh, and <see cref="CommitAsync"/> refreshes before it returns, so a committed position
/// (and the safe point the node publishes with it) is searchable. Each refresh publishes, per conversation, the highest
/// seq applied and the seqs below it no read has applied yet (P20 (es); <see cref="SeqGapTracker.TakeSearchable"/>),
/// computed before it. A request sees what the value calls applied, so a row the feed applied is visible after one
/// refresh, and an open gap hides only its own seqs, never the newer messages. Commit to searchable is thus at most the
/// poll interval, a read, the refresh interval and one reopen, except for the row behind a gap itself: a row the eager
/// read skipped (a later id committed first and an eager read ran in between) becomes searchable when the settle read
/// reaches it (about the margin, 10 s by default); <see cref="SettleFound"/> counts them (P20 (et)).</para>
/// <para><b>Seq placeholders.</b> A seq the repair finds no row for gets a placeholder under a key derived from the
/// conversation and the seq (<see cref="IndexFields.SeqPlaceholder"/>), so every seq the tracker knows of keeps one
/// document and the conversation's count completes.</para>
/// </remarks>
public sealed class SearchFeed
{
    private readonly ISearchIndexHandle _handle;
    private readonly IServingIndex? _serving;
    private readonly ISearchFeedReader _reader;
    private readonly ISearchNodeSql _sql;
    private readonly SearchFeedSettings _settings;
    private readonly TimeProvider _time;
    private readonly SearchNodeMetrics? _metrics;
    private readonly ILogger _logger;
    private readonly SeqGapTracker _gaps;
    private readonly HashSet<Guid> _ahead = [];
    private readonly Dictionary<Guid, SearchDocument?> _changesApplied = [];
    private readonly List<PersistedGap> _repairedSinceCommit = [];
    private Guid? _settled;
    private Guid? _eager;
    private Guid? _recheck;
    private readonly Guid? _replayThrough;
    private long _changeCursor;
    private long _lastAudit;
    private long _lastRefresh;
    private DateTime _caughtUpAt;
    private SearchFeedPosition? _caughtUpPosition;
    private bool _dirty;

    /// <summary>Creates a feed for <paramref name="handle"/> starting at <paramref name="start"/>.</summary>
    public SearchFeed(
        ISearchIndexHandle handle,
        ISearchFeedReader reader,
        ISearchNodeSql sql,
        SearchFeedSettings settings,
        SearchFeedPosition start,
        TimeProvider time,
        SearchNodeMetrics? metrics = null,
        ILogger? logger = null,
        IEnumerable<PersistedGap>? openGaps = null,
        DateTime? safeAt = null)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(time);
        _handle = handle;
        _serving = handle as IServingIndex;
        _reader = reader;
        _sql = sql;
        _settings = settings;
        _time = time;
        _metrics = metrics;
        _logger = logger ?? NullLogger.Instance;
        _gaps = new SeqGapTracker(settings.TrackerCapacity);
        if (openGaps is not null)
        {
            _gaps.Restore(openGaps);
        }

        // The start replay: the settle read begins a window behind the committed cursor. Its keys are not in _ahead, so
        // every row there is read and applied again (idempotent) and the gap tracker learns those conversations' highest
        // seqs. Without it the first seq a new feed sees would become the highest with nothing below it checked, and a
        // message committed late just before a restart (or during the outage) would never be found (T9: the miss is not
        // left to a rebuild). The eager read resumes at the committed cursor.
        _settled = start.MessageId is { } committed && settings.StartReplay > TimeSpan.Zero
            ? SearchRebuilder.LargestIdAt(UuidV7.TimeOf(committed).UtcDateTime - settings.StartReplay)
            : start.MessageId;
        _replayThrough = _settled != start.MessageId ? start.MessageId : null;
        _eager = start.MessageId;
        _recheck = start.MessageId;
        _changeCursor = start.ChangeId;
        Committed = start;
        SafeAt = safeAt;
        _lastAudit = time.GetTimestamp();
        _lastRefresh = time.GetTimestamp();
    }

    /// <summary>The position the next commit stores: the settled message cursor and the change cursor.</summary>
    public SearchFeedPosition Position => new(_settled, _changeCursor);

    /// <summary>The position of the last commit (the start position before the first).</summary>
    public SearchFeedPosition Committed { get; private set; }

    /// <summary>Something was applied or a cursor moved since the last commit.</summary>
    public bool HasUncommitted => _dirty;

    /// <summary>The last measured delay from a new message's id time to applied, in milliseconds; null before the first.</summary>
    public int? LastLagMs { get; private set; }

    /// <summary>Messages the repair path found missed, since this feed was created.</summary>
    public long Repaired { get; private set; }

    /// <summary>
    /// Rows the settle read found that no earlier read had applied, since this feed was created, outside the start replay
    /// (rows that committed after a later id was read eagerly and after the recheck read passed them; P20 (et)). Exported
    /// as <c>yanki.search.feed_late_rows{kind=settle}</c>.
    /// </summary>
    public long SettleFound { get; private set; }

    /// <summary>
    /// Rows the recheck read found that the eager read had passed, since this feed was created (P20 (et); see
    /// <see cref="SearchFeedSettings.RecheckMargin"/>). Exported as <c>yanki.search.feed_late_rows{kind=recheck}</c>.
    /// </summary>
    public long RecheckFound { get; private set; }

    /// <summary>Seq placeholders the repair wrote, since this feed was created (<c>yanki.search.feed_seq_placeholders</c>, event 3623).</summary>
    public long SeqPlaceholders { get; private set; }

    /// <summary>
    /// SQL Server's clock at a moment the committed change cursor was caught up (see <see cref="Hosting.FeedState.SafeAt"/>);
    /// null when unknown. Moves on a commit right after a caught-up round, and on a caught-up round with nothing to commit.
    /// </summary>
    public DateTime? SafeAt { get; private set; }

    /// <summary>
    /// The gaps to persist next to the index: the open ones, and those repaired since the last commit (their repair is
    /// not durable until the commit). Persisted before each commit as well as after it, so a gap found in the rounds
    /// before a crash is not lost while the committed cursor has passed it.
    /// </summary>
    public IReadOnlyList<PersistedGap> OpenGaps =>
        _repairedSinceCommit.Count == 0 ? _gaps.Snapshot() : [.. _gaps.Snapshot(), .. _repairedSinceCommit];

    /// <summary>Number of open gaps.</summary>
    public int OpenGapCount => _gaps.OpenGaps;

    /// <summary>
    /// How long until <see cref="RefreshIfDue"/> refreshes the index (zero: now); null when nothing waits for a refresh.
    /// The owner's loop waits no longer than this between rounds.
    /// </summary>
    public TimeSpan? RefreshDueIn
    {
        get
        {
            if (!NeedsRefresh)
            {
                return null;
            }

            TimeSpan left = _settings.RefreshInterval - _time.GetElapsedTime(_lastRefresh);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    private bool NeedsRefresh => _serving is not null && (_serving.HasUnrefreshed || _gaps.HasChanged);

    /// <summary>
    /// Refreshes the index if something waits for it and <see cref="SearchFeedSettings.RefreshInterval"/> has passed since
    /// the last refresh (P20 (ef)). Blocks for the reopen. Call it from the loop that polls.
    /// </summary>
    /// <returns>Whether it refreshed.</returns>
    public bool RefreshIfDue()
    {
        if (_serving is null)
        {
            _gaps.ClearChanged();
            return false;
        }

        if (!NeedsRefresh || _time.GetElapsedTime(_lastRefresh) < _settings.RefreshInterval)
        {
            return false;
        }

        Refresh();
        return true;
    }

    /// <summary>
    /// One round: changes, the settle read (and what it finds missed), due repairs, the eager read, and now and then the
    /// tail audit. Each read is one short statement under RCSI; reads are applied in the order they were made.
    /// </summary>
    /// <returns>Whether the feed is caught up (no read returned a full page) and how many documents it applied.</returns>
    public async Task<FeedPollResult> PollAsync(CancellationToken cancellationToken)
    {
        int batch = _settings.BatchSize;
        int applied = 0;
        bool more = false;

        // 1. Edits and deletions. The cursor moves over the gapless prefix of the change table; rows past a gap that is
        // still waiting come back too and are applied at once (docs/data-model.md), but only once per state.
        SearchChangePage changes = await _reader.ReadChangesAsync(_changeCursor, _settings.Margin, batch, cancellationToken);
        applied += await ApplyChangesAsync(changes, cancellationToken);

        if (changes.LastChangeId - _changeCursor >= batch)
        {
            more = true;
        }

        if (changes.LastChangeId != _changeCursor)
        {
            _changeCursor = changes.LastChangeId;
            _dirty = true;
        }

        // 2. The settle read: every committed id up to the clock minus the margin, keys only.
        SettledKeysPage keys = await _sql.ReadSettledKeysAsync(_settled, _settings.Margin, batch, cancellationToken);
        List<MessageKey>? missed = null;
        foreach (MessageKey key in keys.Keys)
        {
            if (!_ahead.Remove(key.MessageId))
            {
                (missed ??= []).Add(key);
            }

            _gaps.Observe(key.ConversationId, key.Seq, keys.ReadAt);
        }

        if (missed is not null)
        {
            applied += await ApplyRowsAsync(ToRanges(missed), SearchNodeMetrics.Kinds.New, cancellationToken);

            // The start replay's rows (at or below the committed cursor) are not late: the previous process applied them.
            int late = 0;
            foreach (MessageKey key in missed)
            {
                if (_replayThrough is not { } replayed || MessageIdOrder.Compare(key.MessageId, replayed) > 0)
                {
                    late++;
                    LateLag(key.MessageId, SearchNodeMetrics.Kinds.Settle);
                }
            }

            SettleFound += late;
            _metrics?.LateRows(SearchNodeMetrics.Kinds.Settle, late);
        }

        if (keys.Keys.Count > 0)
        {
            _settled = keys.Keys[^1].MessageId;
            if (_eager is null || MessageIdOrder.Compare(_eager.Value, _settled.Value) < 0)
            {
                _eager = _settled;
            }

            _dirty = true;
        }

        bool settledCaughtUp = keys.Keys.Count < batch;
        if (!settledCaughtUp)
        {
            more = true;
        }
        else
        {
            // The settle read has caught up, so it has passed the committed cursor: the start replay is done and the
            // conversations restored from the persisted gaps know their highest seqs again (SeqGapTracker, after a restart).
            if (_gaps.HoldsRestored)
            {
                _gaps.ReleaseRestored();
            }

            // 3. Repairs: a gap found a margin before the start of this window (plus a margin for the id clock's skew)
            // would have been filled by now if its rows had ids above the settled cursor.
            IReadOnlyList<PersistedGap> due = _gaps.TakeDue(keys.BoundNow - (2 * _settings.Margin));
            if (due.Count > 0)
            {
                // Persisted with the open gaps until the commit that holds their repair (OpenGaps).
                _repairedSinceCommit.AddRange(due);
                (int found, int placeholders) = await RepairAsync(due, cancellationToken);
                applied += found + placeholders;
                Repaired += found;
                SeqPlaceholders += placeholders;
                _metrics?.Repaired(found);
                _metrics?.SeqPlaceholders(placeholders);
                if (found > 0)
                {
                    SearchNodeLog.Repaired(_logger, found, due.Count);
                }

                if (placeholders > 0)
                {
                    SearchNodeLog.SeqPlaceholders(_logger, placeholders);
                }
            }

            // 4. The eager read: committed messages up to the clock now.
            if (_ahead.Count < _settings.MaxAhead)
            {
                SearchFeedPage page = await _reader.ReadNewMessagesAsync(_eager, TimeSpan.Zero, batch, cancellationToken);
                if (page.Documents.Count + page.Deletions.Count > 0)
                {
                    await ApplyAsync(page.Documents, page.Deletions, cancellationToken);
                    _metrics?.Applied(SearchNodeMetrics.Kinds.New, page.Documents.Count);
                    _metrics?.Applied(SearchNodeMetrics.Kinds.Delete, page.Deletions.Count);
                    applied += page.Documents.Count + page.Deletions.Count;

                    // The tracker learns the applied seqs at once (what is searchable, SeqGapTracker); a seq below one of
                    // them that no read applied yet becomes a gap, found no earlier than this round's settle read, so its
                    // repair waits for the settle window like any other.
                    foreach (SearchDocument document in page.Documents)
                    {
                        _ahead.Add(document.MessageId);
                        _gaps.Observe(document.ConversationId, document.Seq, keys.ReadAt);
                    }

                    foreach (SearchDeletion deletion in page.Deletions)
                    {
                        _ahead.Add(deletion.MessageId);
                        _gaps.Observe(deletion.ConversationId, deletion.Seq, keys.ReadAt);
                    }

                    _dirty = true;
                }

                if (page.LastMessageId is { } last)
                {
                    _eager = last;
                }

                if (page.Documents.Count + page.Deletions.Count >= batch)
                {
                    more = true;
                }
                else
                {
                    if (page.Documents.Count > 0)
                    {
                        double lag = (_time.GetUtcNow() - UuidV7.TimeOf(page.Documents[^1].MessageId)).TotalMilliseconds;
                        LastLagMs = (int)Math.Clamp(lag, 0, int.MaxValue);
                        _metrics?.Lag(lag, SearchNodeMetrics.Kinds.New);
                    }

                    // 5. The recheck read, once the eager read is caught up.
                    if (_settings.RecheckMargin > TimeSpan.Zero && _settings.RecheckMargin < _settings.Margin)
                    {
                        (int found, bool full) = await RecheckAsync(batch, cancellationToken);
                        applied += found;
                        more |= full;
                    }
                }
            }

            // 6. The tail audit: a missed last message of a conversation has no later seq to reveal it.
            if (!more && _time.GetElapsedTime(_lastAudit) >= _settings.AuditInterval)
            {
                _lastAudit = _time.GetTimestamp();
                await AuditTailsAsync(keys.ReadAt, cancellationToken);
            }
        }

        if (!more)
        {
            // The change read came just before the settle read; a second covers the difference.
            _caughtUpAt = keys.BoundNow - TimeSpan.FromSeconds(1);
            _caughtUpPosition = Position;
            if (_caughtUpPosition == Committed)
            {
                SafeAt = _caughtUpAt;
            }
        }
        else
        {
            _caughtUpPosition = null;
        }

        return new FeedPollResult(!more, applied);
    }

    /// <summary>Commits the index with <see cref="Position"/>, then makes what it holds searchable (a refresh if one waits).</summary>
    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        SearchFeedPosition position = Position;
        await _handle.CommitAsync(position, cancellationToken);

        // The commit flushed every segment, so this reopen adds none; it makes the safe point below mean "searchable".
        if (NeedsRefresh)
        {
            Refresh();
        }

        Committed = position;
        _dirty = false;
        _repairedSinceCommit.Clear();
        if (_caughtUpPosition == position)
        {
            SafeAt = _caughtUpAt;
        }
    }

    /// <summary>
    /// Applies a change page, skipping what this feed already applied in the same state: while a gap holds the cursor,
    /// every round reads the rows past it again. <see cref="_changesApplied"/> remembers the state each message was last
    /// given by this path; any other path that applies the message forgets it, so a skip never hides a newer state.
    /// </summary>
    private async Task<int> ApplyChangesAsync(SearchChangePage changes, CancellationToken cancellationToken)
    {
        if (changes.Upserts.Count + changes.Deletions.Count == 0)
        {
            // Nothing past the cursor: nothing can be read again.
            _changesApplied.Clear();
            return 0;
        }

        if (_changesApplied.Count > _settings.MaxAhead)
        {
            _changesApplied.Clear();
        }

        var upserts = new List<SearchDocument>(changes.Upserts.Count);
        foreach (SearchDocument document in changes.Upserts)
        {
            if (!_changesApplied.TryGetValue(document.MessageId, out SearchDocument? before) || before != document)
            {
                upserts.Add(document);
            }
        }

        var deletions = new List<SearchDeletion>(changes.Deletions.Count);
        foreach (SearchDeletion deletion in changes.Deletions)
        {
            if (!_changesApplied.TryGetValue(deletion.MessageId, out SearchDocument? before) || before is not null)
            {
                deletions.Add(deletion);
            }
        }

        if (upserts.Count + deletions.Count == 0)
        {
            return 0;
        }

        _dirty = true;
        await _handle.ApplyAsync(new SearchIndexBatch(upserts, deletions), cancellationToken);

        // The change feed observes nothing (its rows are old seqs), but a row it applied fills a gap that holds its seq
        // (a late row edited or deleted before the settle read reached it): visible at the next refresh.
        foreach (SearchDocument document in upserts)
        {
            _changesApplied[document.MessageId] = document;
            _gaps.Filled(document.ConversationId, document.Seq);
        }

        foreach (SearchDeletion deletion in deletions)
        {
            _changesApplied[deletion.MessageId] = null;
            _gaps.Filled(deletion.ConversationId, deletion.Seq);
        }

        _metrics?.Applied(SearchNodeMetrics.Kinds.Edit, upserts.Count);
        _metrics?.Applied(SearchNodeMetrics.Kinds.Delete, deletions.Count);
        return upserts.Count + deletions.Count;
    }

    private async Task AuditTailsAsync(DateTime readAt, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> recent = _gaps.TakeForAudit(readAt - _settings.AuditWindow, _settings.AuditMaxConversations, readAt);
        if (recent.Count == 0)
        {
            return;
        }

        LastSeqRead read = await _sql.ReadLastSeqsAsync(recent, cancellationToken);
        foreach ((Guid conversationId, long lastSeq) in read.LastSeqs)
        {
            _gaps.ObserveLastSeq(conversationId, lastSeq, read.ReadAt);
        }
    }

    private async Task<int> ApplyRowsAsync(List<SeqRange> ranges, string kind, CancellationToken cancellationToken)
    {
        int found = 0;
        for (int i = 0; i < ranges.Count; i += _settings.RangesPerRead)
        {
            IReadOnlyList<SearchRow> rows = await _sql.ReadMessagesAsync(
                [.. ranges.Skip(i).Take(_settings.RangesPerRead)], cancellationToken);
            if (rows.Count == 0)
            {
                continue;
            }

            var documents = new List<SearchDocument>(rows.Count);
            var deletions = new List<SearchDeletion>();
            foreach (SearchRow row in rows)
            {
                if (row.Document is { } document)
                {
                    documents.Add(document);
                }
                else
                {
                    deletions.Add(row.AsDeletion());
                }
            }

            // Time order for the index (docs/m3-measurements.md §1.9 item 2).
            documents.Sort(static (a, b) => MessageIdOrder.Compare(a.MessageId, b.MessageId));
            await ApplyAsync(documents, deletions, cancellationToken);
            _metrics?.Applied(kind, documents.Count);
            _metrics?.Applied(SearchNodeMetrics.Kinds.Delete, deletions.Count);
            found += rows.Count;
            _dirty = true;
        }

        return found;
    }

    /// <summary>
    /// The recheck read (P20 (et)): the keys committed up to SQL Server's clock minus
    /// <see cref="SearchFeedSettings.RecheckMargin"/>, after the recheck cursor and up to the eager cursor (keys only, the
    /// settle read's statement). A key the eager read did not apply belongs to a row that committed after a later id was
    /// read eagerly: it is read and applied now, instead of a <see cref="SearchFeedSettings.Margin"/> later by the settle
    /// read, and remembered with the eager ids so the settle read does not apply it again. A row that commits later than
    /// the recheck margin after its id was made is still the settle read's (the backstop); one the recheck applied is
    /// never applied twice, one it passes is never lost.
    /// </summary>
    /// <returns>Rows applied, and whether the read was full (more to read in this round's sense).</returns>
    private async Task<(int Found, bool Full)> RecheckAsync(int batch, CancellationToken cancellationToken)
    {
        if (_eager is not { } eager)
        {
            return (0, false);
        }

        if (_recheck is null || (_settled is { } settled && MessageIdOrder.Compare(_recheck.Value, settled) < 0))
        {
            _recheck = _settled; // the settle read has passed it: what lies behind is the settle read's
        }

        SettledKeysPage recent = await _sql.ReadSettledKeysAsync(_recheck, _settings.RecheckMargin, batch, cancellationToken);
        List<MessageKey>? late = null;
        Guid? last = null;
        foreach (MessageKey key in recent.Keys)
        {
            if (MessageIdOrder.Compare(key.MessageId, eager) > 0)
            {
                break; // beyond the eager cursor: the eager read's to apply
            }

            last = key.MessageId;
            if (!_ahead.Contains(key.MessageId))
            {
                (late ??= []).Add(key);
            }
        }

        int found = 0;
        if (late is not null)
        {
            found = await ApplyRowsAsync(ToRanges(late), SearchNodeMetrics.Kinds.New, cancellationToken);
            foreach (MessageKey key in late)
            {
                _ahead.Add(key.MessageId);
                _gaps.Observe(key.ConversationId, key.Seq, recent.ReadAt);
                LateLag(key.MessageId, SearchNodeMetrics.Kinds.Recheck);
            }

            RecheckFound += late.Count;
            _metrics?.LateRows(SearchNodeMetrics.Kinds.Recheck, late.Count);
        }

        if (last is not null)
        {
            _recheck = last;
        }

        return (found, recent.Keys.Count >= batch && last == recent.Keys[^1].MessageId);
    }

    /// <summary>
    /// The repair: reads the due gaps' ranges again and applies what they hold; a seq with no row gets a seq placeholder
    /// (P20 (es)): the seq is below a committed one of its conversation, so the row was committed before the gap was found
    /// and SQL will not gain it later (rows are never inserted with an old seq).
    /// </summary>
    /// <returns>The rows found and the placeholders written.</returns>
    private async Task<(int Found, int Placeholders)> RepairAsync(IReadOnlyList<PersistedGap> due, CancellationToken cancellationToken)
    {
        var ranges = new List<(SeqRange Range, DateTime FoundAt)>();
        foreach (PersistedGap gap in due)
        {
            for (long from = gap.From; from <= gap.Through; from += SqlSearchNodeSql.MaxSeqsPerRange)
            {
                ranges.Add((new SeqRange(gap.ConversationId, from, Math.Min(gap.Through, from + SqlSearchNodeSql.MaxSeqsPerRange - 1)), gap.FoundAt));
            }
        }

        int found = 0;
        int placeholders = 0;
        for (int i = 0; i < ranges.Count; i += _settings.RangesPerRead)
        {
            List<(SeqRange Range, DateTime FoundAt)> part = [.. ranges.Skip(i).Take(_settings.RangesPerRead)];
            IReadOnlyList<SearchRow> rows = await _sql.ReadMessagesAsync([.. part.Select(p => p.Range)], cancellationToken);
            var documents = new List<SearchDocument>(rows.Count);
            var deletions = new List<SearchDeletion>();
            var seen = new HashSet<(Guid, long)>(rows.Count);
            foreach (SearchRow row in rows)
            {
                seen.Add((row.ConversationId, row.Seq));
                if (row.Document is { } document)
                {
                    documents.Add(document);
                }
                else
                {
                    deletions.Add(row.AsDeletion());
                }
            }

            int missing = 0;
            foreach ((SeqRange range, DateTime foundAt) in part)
            {
                for (long seq = range.FromSeq; seq <= range.ThroughSeq; seq++)
                {
                    if (!seen.Contains((range.ConversationId, seq)))
                    {
                        deletions.Add(IndexFields.SeqPlaceholder(range.ConversationId, seq, foundAt));
                        missing++;
                    }
                }
            }

            if (documents.Count + deletions.Count == 0)
            {
                continue;
            }

            // Time order for the index (docs/m3-measurements.md §1.9 item 2).
            documents.Sort(static (a, b) => MessageIdOrder.Compare(a.MessageId, b.MessageId));
            await ApplyAsync(documents, deletions, cancellationToken);
            _metrics?.Applied(SearchNodeMetrics.Kinds.Repair, documents.Count);
            _metrics?.Applied(SearchNodeMetrics.Kinds.Delete, deletions.Count - missing);
            found += rows.Count;
            placeholders += missing;
        }

        return (found, placeholders);
    }

    /// <summary>Applies what the message reads (eager, settle, repair) found; the change path's memory of those ids is dropped.</summary>
    private ValueTask ApplyAsync(IReadOnlyList<SearchDocument> upserts, IReadOnlyList<SearchDeletion> deletions, CancellationToken cancellationToken)
    {
        _dirty = true;
        if (_changesApplied.Count > 0)
        {
            foreach (SearchDocument document in upserts)
            {
                _changesApplied.Remove(document.MessageId);
            }

            foreach (SearchDeletion deletion in deletions)
            {
                _changesApplied.Remove(deletion.MessageId);
            }
        }

        return _handle.ApplyAsync(new SearchIndexBatch(upserts, deletions), cancellationToken);
    }

    /// <summary>
    /// One lag sample per late row (few; the eager read samples once per caught-up page): from its id time to applied, the
    /// same measure as the eager sample, tagged with the read that applied it.
    /// </summary>
    private void LateLag(Guid messageId, string kind)
    {
        if (_metrics is not null)
        {
            _metrics.Lag((_time.GetUtcNow() - UuidV7.TimeOf(messageId)).TotalMilliseconds, kind);
        }
    }

    /// <summary>One refresh: the values first (they count only what was applied before it), then the reopen and their publication.</summary>
    private void Refresh()
    {
        IReadOnlyList<SearchableUpdate> values = _gaps.TakeSearchable();
        _serving!.Refresh(values);
        _lastRefresh = _time.GetTimestamp();
    }

    private static List<SeqRange> ToRanges(List<MessageKey> keys)
    {
        // Keys arrive in id order; one range per key keeps the read a set of point seeks.
        var ranges = new List<SeqRange>(keys.Count);
        foreach (MessageKey key in keys)
        {
            ranges.Add(new SeqRange(key.ConversationId, key.Seq, key.Seq));
        }

        return ranges;
    }
}

/// <summary>Result of <see cref="SearchFeed.PollAsync"/>.</summary>
/// <param name="CaughtUp">No read returned a full page: the next round can wait for the poll interval.</param>
/// <param name="Applied">Documents and deletions applied.</param>
public readonly record struct FeedPollResult(bool CaughtUp, int Applied);

/// <summary>The feed's tuning (from <c>Yanki:Search</c> and constants).</summary>
/// <param name="Margin">The window margin on SQL Server's clock (<c>FeedMarginMs</c>).</param>
/// <param name="BatchSize">Most rows per read (<c>FeedBatchSize</c>).</param>
public sealed record SearchFeedSettings(TimeSpan Margin, int BatchSize)
{
    /// <summary>Most eagerly applied ids waiting for the settle read; above it the eager read pauses.</summary>
    public int MaxAhead { get; init; } = 100_000;

    /// <summary>Conversations the gap tracker holds.</summary>
    public int TrackerCapacity { get; init; } = 200_000;

    /// <summary>How often the tail audit runs.</summary>
    public TimeSpan AuditInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Conversations seen within this window are audited.</summary>
    public TimeSpan AuditWindow { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Most conversations one audit reads (the audit rotates through the recently seen ones).</summary>
    public int AuditMaxConversations { get; init; } = 5_000;

    /// <summary>
    /// How far behind its committed cursor a new feed (a start, a switch, a rebuild's catch-up) replays the new-message
    /// window: rows committed up to this long after their id was made are found across a restart. Zero turns it off.
    /// </summary>
    public TimeSpan StartReplay { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Most seq ranges one repair or settle read carries.</summary>
    public int RangesPerRead { get; init; } = 1_000;

    /// <summary>Least time between two refreshes of the index by <see cref="SearchFeed.RefreshIfDue"/> (<c>RefreshIntervalMs</c>, P20 (ef)).</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The recheck read's margin on SQL Server's clock (<c>FeedRecheckMarginMs</c>, P20 (et)): a row that commits after a
    /// later id was read eagerly is applied once its id is this far behind the clock, instead of after
    /// <see cref="Margin"/>. Zero (or a value not below <see cref="Margin"/>) turns the recheck read off. See
    /// <see cref="RecheckMarginProblem"/> for what it must exceed.
    /// </summary>
    public TimeSpan RecheckMargin { get; init; } = TimeSpan.FromMilliseconds(1_000);

    /// <summary>The settings of a search node's feed from <c>Yanki:Search</c>.</summary>
    public static SearchFeedSettings From(SearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(TimeSpan.FromMilliseconds(options.FeedMarginMs), options.FeedBatchSize)
        {
            RefreshInterval = TimeSpan.FromMilliseconds(options.RefreshIntervalMs),
            RecheckMargin = TimeSpan.FromMilliseconds(options.FeedRecheckMarginMs),
        };
    }

    /// <summary>
    /// What is wrong with <c>FeedRecheckMarginMs</c>, or null (P20 (et)). The recheck read passes an id once it is the margin
    /// behind SQL Server's clock; an api node whose clock is behind SQL Server's by up to <c>MaxClockSkewMs</c> makes ids
    /// that look that much older, so with a margin not above the skew (plus the commit time) such a row can be passed
    /// before it commits and waits for the settle read (about <c>FeedMarginMs</c>). A margin not below
    /// <c>FeedMarginMs</c> turns the read off. Zero is a deliberate off.
    /// </summary>
    public static string? RecheckMarginProblem(int recheckMarginMs, int feedMarginMs, int maxClockSkewMs)
    {
        if (recheckMarginMs <= 0)
        {
            return null;
        }

        if (recheckMarginMs >= feedMarginMs)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Yanki:Search:FeedRecheckMarginMs ({recheckMarginMs}) is not below Yanki:Search:FeedMarginMs ({feedMarginMs}): the recheck read is off, and a row that commits after a later id was read waits for the settle read.");
        }

        if (recheckMarginMs <= maxClockSkewMs)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Yanki:Search:FeedRecheckMarginMs ({recheckMarginMs}) is not above Yanki:Cluster:MaxClockSkewMs ({maxClockSkewMs}): a row from an api node whose clock is behind SQL Server's can be passed by the recheck read before it commits and waits for the settle read. Use at least the skew plus 500 ms.");
        }

        return null;
    }
}

/// <summary>The stored-id order of message ids (RFC byte order: time order), which <see cref="Guid.CompareTo(Guid)"/> is not.</summary>
public static class MessageIdOrder
{
    /// <summary>Compares two message ids by their stored bytes.</summary>
    public static int Compare(Guid a, Guid b)
    {
        Span<byte> x = stackalloc byte[16];
        Span<byte> y = stackalloc byte[16];
        a.TryWriteBytes(x, bigEndian: true, out _);
        b.TryWriteBytes(y, bigEndian: true, out _);
        return x.SequenceCompareTo(y);
    }
}
