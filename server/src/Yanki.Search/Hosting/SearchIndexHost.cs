using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.Search.Feed;
using Yanki.Search.Index;
using Yanki.Search.Rebuild;

namespace Yanki.Search.Hosting;

/// <summary>
/// The search node (role <c>search</c>, T9): opens the current index generation, keeps it current from SQL with a
/// <see cref="SearchFeed"/>, serves it through <see cref="ISearchIndexProvider"/> while it is ready, writes the node's
/// <c>search_nodes</c> row, rebuilds when there is no index or the node is behind the change table's retention, and
/// switches to a generation a <c>yanki search rebuild</c> made current.
/// </summary>
/// <remarks>
/// Ready means: an index is open and warmed up, the node is not behind retention, and the feed was caught up within the
/// last <see cref="ReadyWindow"/> (a node that cannot read SQL stops taking queries rather than serve deleted text). The
/// warm-up (P20 (ee)) runs before an opened index serves: at start, after the node's own rebuild, and before a switch to a
/// generation another process rebuilt (the old one keeps serving and its feed keeps running meanwhile). The feed commits at
/// most once per <see cref="CommitInterval"/> and refreshes the index on its own cadence (<see cref="SearchFeed.RefreshIfDue"/>);
/// a crash resumes from the last commit and re-applies idempotently.
/// </remarks>
public sealed class SearchIndexHost : BackgroundService, ISearchIndexProvider
{
    /// <summary>How recently the feed must have been caught up for the node to be ready.</summary>
    public static readonly TimeSpan ReadyWindow = TimeSpan.FromSeconds(30);

    /// <summary>Least time between two commits of the feed.</summary>
    public static readonly TimeSpan CommitInterval = TimeSpan.FromSeconds(1);

    /// <summary>How often the status row is written.</summary>
    public static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(5);

    /// <summary>How often a running node re-checks retention.</summary>
    public static readonly TimeSpan RetentionCheckInterval = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private readonly IServiceProvider _services;
    private readonly SearchOptions _options;
    private readonly INodeInfo _node;
    private readonly ISearchFeedReader _reader;
    private readonly ISearchNodeSql _sql;
    private readonly ISearchNodeStatusStore _status;
    private readonly TimeProvider _time;
    private readonly SearchNodeMetrics _metrics;
    private readonly ILogger<SearchIndexHost> _logger;
    private readonly DeletedTextSchedule _purgeSchedule = new();
    private Serving? _serving;
    private volatile string _state = SearchNodeStates.Starting;
    private long _lastCaughtUp; // 0: never
    private volatile SearchFeedPosition? _rebuildPosition;
    private SearchIndexRoot? _root;
    private Task? _purge;

    /// <summary>Creates the host; nothing runs until it is started on a <c>search</c> node.</summary>
    public SearchIndexHost(
        IServiceProvider services,
        IOptions<SearchOptions> options,
        INodeInfo node,
        ISearchFeedReader reader,
        ISearchNodeSql sql,
        ISearchNodeStatusStore status,
        TimeProvider time,
        SearchNodeMetrics metrics,
        ILogger<SearchIndexHost> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        _services = services;
        _options = options.Value;
        _node = node;
        _reader = reader;
        _sql = sql;
        _status = status;
        _time = time;
        _metrics = metrics;
        _logger = logger;
        _metrics.ObserveIndex(() => _serving?.Handle.DocumentCount ?? 0);
    }

    /// <inheritdoc />
    public ISearchIndexHandle? Current => IsReady ? Volatile.Read(ref _serving)?.Handle : null;

    /// <summary>The node takes queries.</summary>
    public bool IsReady =>
        Volatile.Read(ref _serving) is not null
        && _state == SearchNodeStates.Ready
        && Interlocked.Read(ref _lastCaughtUp) is not 0 and var caughtUp
        && _time.GetElapsedTime(caughtUp) <= ReadyWindow;

    /// <summary>What the node is doing (one of <see cref="SearchNodeStates"/>).</summary>
    public string State => IsReady ? SearchNodeStates.Ready : (_state == SearchNodeStates.Ready ? SearchNodeStates.CatchingUp : _state);

    /// <summary>The feed settings from <c>Yanki:Search</c>.</summary>
    public SearchFeedSettings Settings => SearchFeedSettings.From(_options);

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The node keeps retrying: a failed open or rebuild must not stop the host's other roles.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_services.GetService<ISearchIndexEngine>() is not { } engine)
        {
            _state = SearchNodeStates.NoEngine;
            SearchNodeLog.NoEngine(_logger);
            return;
        }

        if (SearchIndexRoot.Resolve(_options.IndexDirectory) is not { } path)
        {
            _state = SearchNodeStates.InvalidDirectory;
            return;
        }

        int maxClockSkewMs = _services.GetService<IOptions<ClusterOptions>>()?.Value.MaxClockSkewMs ?? new ClusterOptions().MaxClockSkewMs;
        if (SearchFeedSettings.RecheckMarginProblem(_options.FeedRecheckMarginMs, _options.FeedMarginMs, maxClockSkewMs) is { } problem)
        {
            SearchNodeLog.RecheckMargin(_logger, problem);
        }

        var root = new SearchIndexRoot(path);
        _root = root;
        Task<SearchNodeStatus?> statusLoop = WriteStatusLoopAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    root.EnsureCreated();
                    await RunAsync(engine, root, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SearchNodeLog.NodeFailed(_logger, (int)RetryDelay.TotalSeconds, ex);
                    _state = SearchNodeStates.Failed;
                    await CloseAsync(commit: false, root);
                    await Task.Delay(RetryDelay, _time, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
        finally
        {
            _state = SearchNodeStates.Stopped;
            Serving? serving = Volatile.Read(ref _serving);
            SearchNodeStatus? final = serving is null ? null : Snapshot(serving, null);
            await CloseAsync(commit: true, root);
            if (_purge is { } purge)
            {
                await purge; // The close aborted it; it never throws.
            }

            await WriteStoppedAsync(final ?? await statusLoop);
        }
    }

    /// <summary>The node stops taking queries now, not when its row goes stale; its position stays (it holds the sweep).</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Best effort at stop: a stale row is not ready either.")]
    private async Task WriteStoppedAsync(SearchNodeStatus? last)
    {
        if (last is null)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
            await _status.WriteAsync(last with { Ready = false }, timeout.Token);
        }
        catch (Exception ex)
        {
            SearchNodeLog.StatusFailed(_logger, ex);
        }
    }

    private async Task RunAsync(ISearchIndexEngine engine, SearchIndexRoot root, CancellationToken cancellationToken)
    {
        while (_serving is null)
        {
            string? generation = root.ReadCurrent();
            if (generation is null || !await OpenAsync(engine, root, generation, cancellationToken))
            {
                await RebuildAsync(engine, root, generation, cancellationToken);
            }
        }

        Serving serving = _serving;
        DeleteLeftovers(root);
        long lastCommit = _time.GetTimestamp();
        long lastRetentionCheck = _time.GetTimestamp();
        long lastPointerCheck = _time.GetTimestamp();
        DateTime? stateWrittenAt = null;
        Task<Prepared?>? switching = null;
        _state = SearchNodeStates.Ready;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (switching is null && _time.GetElapsedTime(lastPointerCheck) >= TimeSpan.FromSeconds(1))
                {
                    lastPointerCheck = _time.GetTimestamp();
                    if (root.ReadCurrent() is { } current && current != serving.Generation)
                    {
                        // Opened, warmed and caught up beside the serving index, whose feed keeps running; switched once ready.
                        switching = PrepareAsync(engine, root, current, cancellationToken);
                    }
                }

                if (switching is { IsCompleted: true })
                {
                    Prepared? prepared = await switching;
                    switching = null;
                    if (prepared is not null)
                    {
                        await SwitchAsync(root, prepared, cancellationToken);
                        serving = _serving!;
                        stateWrittenAt = null;
                        DeleteLeftovers(root);
                    }
                }

                FeedPollResult poll;
                try
                {
                    poll = await serving.Feed.PollAsync(cancellationToken);
                }
                catch (DataUnavailableException ex)
                {
                    SearchNodeLog.FeedUnavailable(_logger, ex);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(_options.FeedPollIntervalMs, 1_000)), _time, cancellationToken);
                    continue;
                }

                if (poll.CaughtUp)
                {
                    Interlocked.Exchange(ref _lastCaughtUp, _time.GetTimestamp());
                }

                if (serving.Feed.HasUncommitted && _time.GetElapsedTime(lastCommit) >= CommitInterval)
                {
                    await CommitAsync(root, serving, cancellationToken);
                    lastCommit = _time.GetTimestamp();
                    stateWrittenAt = serving.Feed.SafeAt;
                }

                else if (serving.Feed.SafeAt is { } safeAt && (stateWrittenAt is null || safeAt - stateWrittenAt.Value >= StatusInterval))
                {
                    // Idle: nothing to commit, but the safe point moves on (RetentionRule).
                    WriteFeedState(root, serving);
                    stateWrittenAt = safeAt;
                }

                // P20 (ef): what the rounds applied becomes searchable on the refresh cadence (a commit above already did).
                serving.Feed.RefreshIfDue();

                if (_time.GetElapsedTime(lastRetentionCheck) >= RetentionCheckInterval)
                {
                    lastRetentionCheck = _time.GetTimestamp();
                    RetentionState? retention = null;
                    try
                    {
                        retention = await _sql.ReadRetentionStateAsync(_node.NodeId, serving.Feed.Committed.ChangeId, cancellationToken);
                    }
                    catch (DataUnavailableException ex)
                    {
                        SearchNodeLog.FeedUnavailable(_logger, ex);
                    }

                    if (retention is not null
                        && RetentionRule.Behind(retention, Retention, Settings.Margin, serving.Feed.SafeAt) is { } reason)
                    {
                        SearchNodeLog.BehindRetention(_logger, reason);
                        _state = SearchNodeStates.BehindRetention;
                        await CloseAsync(commit: false, root);
                        return;
                    }

                    StartPurgeIfDue(serving, cancellationToken);
                }

                if (poll.CaughtUp)
                {
                    // No longer than until the next refresh is due, so a refresh is not held back by a poll interval.
                    TimeSpan wait = TimeSpan.FromMilliseconds(_options.FeedPollIntervalMs);
                    if (serving.Feed.RefreshDueIn is { } due && due < wait)
                    {
                        wait = due;
                    }

                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait, _time, cancellationToken);
                    }
                }
            }
        }
        finally
        {
            if (switching is not null)
            {
                await DiscardAsync(switching);
            }
        }
    }

    private TimeSpan Retention => TimeSpan.FromHours(_options.ChangeRetentionHours);

    private TimeSpan DeletedTextBound => TimeSpan.FromHours(_options.DeletedTextMaxAgeHours);

    /// <summary>
    /// P20 (w): starts the deleted-text purge of the serving index when <see cref="DeletedTextSchedule"/> says it is due. It
    /// runs beside the feed and the queries; a switch or close disposes the handle, which aborts it, and the next index
    /// carries its own schedule.
    /// </summary>
    private void StartPurgeIfDue(Serving serving, CancellationToken cancellationToken)
    {
        if (_purge is { IsCompleted: false } || serving.Handle is not IDeletedTextPurge purge)
        {
            return;
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        if (_purgeSchedule.Due(serving.Generation, purge, DeletedTextBound, now))
        {
            _purge = PurgeAsync(serving.Generation, purge, now - purge.DeletedTextSince!.Value, cancellationToken);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed purge is logged and retried later; it must not stop the feed.")]
    private async Task PurgeAsync(string generation, IDeletedTextPurge purge, TimeSpan age, CancellationToken cancellationToken)
    {
        await Task.Yield();
        long started = _time.GetTimestamp();
        SearchNodeLog.PurgeStarted(_logger, generation, age.TotalHours);
        try
        {
            if (await purge.PurgeDeletedTextAsync(cancellationToken))
            {
                double seconds = _time.GetElapsedTime(started).TotalSeconds;
                SearchNodeLog.PurgeCompleted(_logger, generation, seconds);
            }
            else if (!cancellationToken.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _serving)?.Handle, purge))
            {
                // Still serving, so not cut short by a close or a switch: a segment stayed unrewritten.
                TimeSpan wait = _purgeSchedule.Missed(generation, purge.LastPurgeDuration, DeletedTextBound, _time.GetUtcNow().UtcDateTime);
                SearchNodeLog.PurgeIncomplete(_logger, generation, wait.TotalHours);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping.
        }
        catch (Exception ex)
        {
            TimeSpan wait = _purgeSchedule.Missed(generation, purge.LastPurgeDuration, DeletedTextBound, _time.GetUtcNow().UtcDateTime);
            SearchNodeLog.PurgeFailed(_logger, generation, wait.TotalHours, ex);
        }
    }

    private async Task<bool> OpenAsync(ISearchIndexEngine engine, SearchIndexRoot root, string generation, CancellationToken cancellationToken)
    {
        _state = SearchNodeStates.Opening;
        IDisposable hold = await HoldAsync(root, generation, cancellationToken);
        ISearchIndexHandle? handle = null;
        bool opened = false;
        try
        {
            try
            {
                handle = await engine.OpenAsync(root.GenerationPath(generation), cancellationToken);
            }
            catch (InvalidDataException ex)
            {
                // Another format (an older or newer version wrote it) or a damaged index: it is a cache, so rebuild it
                // rather than fail and retry the same open for ever.
                SearchNodeLog.Unreadable(_logger, generation, ex);
                return false;
            }

            if (handle.CommittedPosition is not { } position)
            {
                SearchNodeLog.BehindRetention(_logger, SearchNodeStates.NoCommit);
                return false;
            }

            FeedState? state = root.ReadFeedState(generation);
            RetentionState retention = await _sql.ReadRetentionStateAsync(_node.NodeId, position.ChangeId, cancellationToken);
            if (RetentionRule.Behind(retention, Retention, Settings.Margin, state?.SafeAt) is { } reason)
            {
                SearchNodeLog.BehindRetention(_logger, reason);
                _state = SearchNodeStates.BehindRetention;
                return false;
            }

            // An earlier process reported this index under another (generated) node id: its row would hold the sweep.
            if (state?.NodeId is { } previous && previous != _node.NodeId)
            {
                await _sql.DeleteStatusAsync(previous, cancellationToken);
            }

            // Not ready before the warm-up: the first queries must not pay the disk or compute a time summary (P20 (ee)).
            _state = SearchNodeStates.WarmingUp;
            await WarmUpAsync(handle, generation, cancellationToken);

            var feed = new SearchFeed(handle, _reader, _sql, Settings, position, _time, _metrics, _logger, state?.Gaps, state?.SafeAt);
            var serving = new Serving(generation, handle, hold, feed);
            WriteFeedState(root, serving);
            Install(serving);
            SearchNodeLog.Opened(_logger, generation, handle.DocumentCount, position.ChangeId);
            opened = true;
            return true;
        }
        finally
        {
            if (!opened)
            {
                if (handle is not null)
                {
                    await handle.DisposeAsync();
                }

                hold.Dispose();
            }
        }
    }

    /// <summary>
    /// Commits the feed. The feed state is written twice: before the index commit with the gaps found so far (and the
    /// safe point of the previous commit), so that a crash right after the commit cannot lose a gap the committed cursor
    /// has passed; and after it with the new safe point, which must not be persisted before the commit it describes.
    /// </summary>
    private async Task CommitAsync(SearchIndexRoot root, Serving serving, CancellationToken cancellationToken)
    {
        WriteFeedState(root, serving);
        await serving.Feed.CommitAsync(cancellationToken);
        WriteFeedState(root, serving);
    }

    private void WriteFeedState(SearchIndexRoot root, Serving serving) =>
        root.WriteFeedState(serving.Generation, new FeedState(serving.Feed.SafeAt, _node.NodeId, serving.Feed.OpenGaps));

    /// <summary>
    /// Opens and warms up <paramref name="generation"/> (made current by another process) while the serving index keeps
    /// serving, then runs its own feed until it has caught up once and what it applied is searchable; null when it cannot
    /// be taken yet (the rebuild still lets go of it) or has no commit.
    /// </summary>
    /// <remarks>
    /// The new feed starts from the rebuild's commit, which the warm-up has made minutes old (time summaries, then up to
    /// <c>WarmUpLimitSeconds</c> of reading). Switching before it caught up would serve, for as long as the catch-up takes,
    /// an index without the recent messages and with the old text of messages edited or deleted meanwhile, while the node
    /// still reports ready on the old feed's caught-up time. Catching up here, beside the serving feed, keeps the switch
    /// as short as before the warm-up and the node ready throughout. The feed is touched only by this task until it
    /// completes; the loop then owns it.
    /// </remarks>
    private async Task<Prepared?> PrepareAsync(ISearchIndexEngine engine, SearchIndexRoot root, string generation, CancellationToken cancellationToken)
    {
        IDisposable hold;
        try
        {
            hold = root.HoldOpen(generation);
        }
        catch (IOException)
        {
            return null; // The rebuild is still letting go of it; next round.
        }

        ISearchIndexHandle? handle = null;
        try
        {
            handle = await engine.OpenAsync(root.GenerationPath(generation), cancellationToken);
            if (handle.CommittedPosition is not { } position)
            {
                await handle.DisposeAsync();
                hold.Dispose();
                return null;
            }

            await WarmUpAsync(handle, generation, cancellationToken);
            FeedState? state = root.ReadFeedState(generation);
            var feed = new SearchFeed(handle, _reader, _sql, Settings, position, _time, _metrics, _logger, state?.Gaps, state?.SafeAt);
            long caughtUp = await CatchUpAsync(feed, cancellationToken);
            return new Prepared(generation, handle, hold, feed, caughtUp);
        }
        catch
        {
            if (handle is not null)
            {
                await handle.DisposeAsync();
            }

            hold.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Polls a feed that does not serve yet until a round finds it caught up, then waits for the refresh that makes what
    /// it applied searchable. Returns the timestamp of that caught-up round.
    /// </summary>
    private async Task<long> CatchUpAsync(SearchFeed feed, CancellationToken cancellationToken)
    {
        while (true)
        {
            FeedPollResult poll;
            try
            {
                poll = await feed.PollAsync(cancellationToken);
            }
            catch (DataUnavailableException ex)
            {
                SearchNodeLog.FeedUnavailable(_logger, ex);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(_options.FeedPollIntervalMs, 1_000)), _time, cancellationToken);
                continue;
            }

            if (!poll.CaughtUp)
            {
                feed.RefreshIfDue();
                continue;
            }

            long caughtUp = _time.GetTimestamp();
            while (feed.RefreshDueIn is { } due)
            {
                if (due > TimeSpan.Zero)
                {
                    await Task.Delay(due, _time, cancellationToken);
                }

                feed.RefreshIfDue();
            }

            return caughtUp;
        }
    }

    /// <summary>Makes a prepared generation the serving one; the old handle is disposed once its queries end.</summary>
    private async Task SwitchAsync(SearchIndexRoot root, Prepared prepared, CancellationToken cancellationToken)
    {
        Serving old = _serving!;
        try
        {
            if (old.Feed.HasUncommitted)
            {
                await old.Feed.CommitAsync(cancellationToken);
            }
        }
        catch
        {
            await prepared.Handle.DisposeAsync();
            prepared.Hold.Dispose();
            throw;
        }

        string generation = prepared.Generation;
        var serving = new Serving(generation, prepared.Handle, prepared.Hold, prepared.Feed);
        WriteFeedState(root, serving);
        Install(serving, prepared.CaughtUp);
        SearchNodeLog.Switched(_logger, old.Generation, generation);

        // Disposing waits for the queries still running on the old handle.
        await old.Handle.DisposeAsync();
        old.Hold.Dispose();
        DeleteOld(root, old.Generation);
    }

    /// <summary>
    /// Makes <paramref name="serving"/> the serving index with its own feed's caught-up time (0: not yet, so not ready
    /// until its first caught-up round). A feed starts from its index's commit, which can be minutes old (an index
    /// reopened after a failure, a rebuilt generation): the caught-up time a previous feed left must not make that index
    /// ready, or it would serve without recent messages and with the old text of messages edited or deleted since (the
    /// 30 s rule of <see cref="IsReady"/>). Set before the index is published, so no reader sees the new index with the
    /// old time.
    /// </summary>
    private void Install(Serving serving, long caughtUp = 0)
    {
        Interlocked.Exchange(ref _lastCaughtUp, caughtUp);
        Volatile.Write(ref _serving, serving);
    }

    /// <summary>Drops a preparation the loop no longer waits for (a stop or a failure): its handle and hold are released.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The loop is already ending; a failed or cancelled preparation has nothing left to release.")]
    private static async Task DiscardAsync(Task<Prepared?> switching)
    {
        try
        {
            if (await switching is { } prepared)
            {
                await prepared.Handle.DisposeAsync();
                prepared.Hold.Dispose();
            }
        }
        catch (Exception)
        {
            // PrepareAsync released what it had opened before it threw.
        }
    }

    /// <summary>Warms <paramref name="handle"/> up (P20 (ee)): summaries always, the reading within <c>WarmUpLimitSeconds</c>.</summary>
    private async Task WarmUpAsync(ISearchIndexHandle handle, string generation, CancellationToken cancellationToken)
    {
        if (handle is not IServingIndex index)
        {
            return;
        }

        IndexWarmUpResult result = await index.WarmUpAsync(TimeSpan.FromSeconds(_options.WarmUpLimitSeconds), cancellationToken);
        if (result.LimitReached && _options.WarmUpLimitSeconds > 0)
        {
            SearchNodeLog.WarmUpLimited(_logger, generation, result.SegmentsRead, result.Segments, result.SummarySeconds, result.ReadSeconds, _options.WarmUpLimitSeconds);
        }
        else
        {
            SearchNodeLog.WarmedUp(_logger, generation, result.Segments, result.Documents, result.SummarySeconds, result.ReadSeconds);
        }
    }

    private async Task RebuildAsync(ISearchIndexEngine engine, SearchIndexRoot root, string? replacing, CancellationToken cancellationToken)
    {
        _state = SearchNodeStates.Rebuilding;
        bool reported = false;
        while (true)
        {
            using IDisposable? rebuildLock = root.TryLockRebuild();
            if (rebuildLock is null)
            {
                // yanki search rebuild runs in another process; when it swaps, the pointer names its generation.
                if (!reported)
                {
                    SearchNodeLog.RebuildBusy(_logger);
                    reported = true;
                }

                await Task.Delay(TimeSpan.FromSeconds(5), _time, cancellationToken);
                if (root.ReadCurrent() != replacing)
                {
                    return;
                }

                continue;
            }

            var rebuilder = new SearchRebuilder(engine, _reader, _sql, _time, _metrics, _services.GetService<ILogger<SearchRebuilder>>())
            {
                ChangeStartObserved = changeStart => _rebuildPosition = new SearchFeedPosition(null, changeStart),
                RowsPerSecond = _options.RebuildRowsPerSecond,
            };
            try
            {
                await rebuilder.RebuildAsync(root, rebuildLock, Settings, Retention, progress: null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                SearchNodeLog.RebuildFailed(_logger, ex);
                throw;
            }
            finally
            {
                _rebuildPosition = null;
            }

            return;
        }
    }

    private async Task<IDisposable> HoldAsync(SearchIndexRoot root, string generation, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return root.HoldOpen(generation);
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _time, cancellationToken);
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Closing is best effort: the last commit stays, the next start resumes from it.")]
    private async Task CloseAsync(bool commit, SearchIndexRoot root)
    {
        Serving? serving = Interlocked.Exchange(ref _serving, null);
        if (serving is null)
        {
            return;
        }

        try
        {
            if (commit && serving.Feed.HasUncommitted)
            {
                await CommitAsync(root, serving, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            SearchNodeLog.NodeFailed(_logger, 0, ex);
        }

        // Also called from the loop's own catch: a failure here must not end the loop.
        try
        {
            await serving.Handle.DisposeAsync();
        }
        catch (Exception ex)
        {
            SearchNodeLog.NodeFailed(_logger, 0, ex);
        }
        finally
        {
            serving.Hold.Dispose();
        }
    }

    private void DeleteOld(SearchIndexRoot root, string generation)
    {
        if (!root.TryDeleteGeneration(generation))
        {
            SearchNodeLog.DeleteFailed(_logger, generation, null);
        }
    }

    /// <summary>
    /// Deletes every generation that is not current and not held open, after an open and after a switch: an unfinished
    /// rebuild (a crash before its swap), or the old index of a swap the deleting step never reached (a crash after it, or
    /// a <c>yanki search rebuild</c> that swapped while the service was stopped). Their files hold message text, including
    /// text deleted since (T9). Done under the rebuild lock so that a running rebuild's files are never touched; when
    /// another process holds the lock, that rebuild deletes the leftovers itself when it starts, and the next switch
    /// here deletes what remains.
    /// </summary>
    private void DeleteLeftovers(SearchIndexRoot root)
    {
        try
        {
            using IDisposable? rebuildLock = root.TryLockRebuild();
            if (rebuildLock is null)
            {
                return;
            }

            foreach (string generation in root.DeleteLeftovers(keep: null))
            {
                SearchNodeLog.DeleteFailed(_logger, generation, null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SearchNodeLog.DeleteFailed(_logger, "(leftovers)", ex);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed status write is retried at the next interval.")]
    private async Task<SearchNodeStatus?> WriteStatusLoopAsync(CancellationToken cancellationToken)
    {
        bool failing = false;
        long lastMeasured = 0;
        long? indexBytes = null;
        SearchNodeStatus? last = null;
        using var timer = new PeriodicTimer(StatusInterval, _time);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Serving? serving = Volatile.Read(ref _serving);
                if (serving is not null && (lastMeasured == 0 || _time.GetElapsedTime(lastMeasured) >= TimeSpan.FromMinutes(1)))
                {
                    indexBytes = _root?.MeasureBytes(serving.Generation);
                    lastMeasured = _time.GetTimestamp();
                }

                SearchNodeStatus snapshot = Snapshot(serving, serving is null ? null : indexBytes);
                if (serving is not null || last is null || snapshot.Position.ChangeId > 0)
                {
                    last = snapshot;
                }

                await _status.WriteAsync(snapshot, cancellationToken);
                failing = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!failing)
                {
                    SearchNodeLog.StatusFailed(_logger, ex);
                }

                failing = true;
            }

            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return last;
    }

    private SearchNodeStatus Snapshot(Serving? serving, long? indexBytes)
    {
        RebuildRecord? rebuild = _root?.ReadRebuildRecord();
        SearchFeedPosition position = serving?.Feed.Committed ?? _rebuildPosition ?? new SearchFeedPosition(null, 0);
        return new SearchNodeStatus(
            _node.NodeId,
            IsReady,
            serving?.Handle.DocumentCount ?? 0,
            position,
            serving?.Feed.LastLagMs,
            indexBytes,
            rebuild?.StartedAt,
            rebuild?.CompletedAt,
            rebuild?.DocumentCount,
            default);
    }

    private sealed record Serving(string Generation, ISearchIndexHandle Handle, IDisposable Hold, SearchFeed Feed);

    private sealed record Prepared(string Generation, ISearchIndexHandle Handle, IDisposable Hold, SearchFeed Feed, long CaughtUp);
}

/// <summary>What a search node is doing (closed set; <see cref="SearchIndexHost.State"/>).</summary>
public static class SearchNodeStates
{
    /// <summary>Not started yet.</summary>
    public const string Starting = "starting";

    /// <summary>Takes queries.</summary>
    public const string Ready = "ready";

    /// <summary>Open, but the feed has not been caught up recently (just opened, or SQL is unreachable).</summary>
    public const string CatchingUp = "catching_up";

    /// <summary>Opening the current generation.</summary>
    public const string Opening = "opening";

    /// <summary>Reading the opened index into memory before it serves (P20 (ee)).</summary>
    public const string WarmingUp = "warming_up";

    /// <summary>Building a new index (no usable index to serve).</summary>
    public const string Rebuilding = "rebuilding";

    /// <summary>Behind the change table's retention; a rebuild follows.</summary>
    public const string BehindRetention = "behind_retention";

    /// <summary>The current generation has no commit.</summary>
    public const string NoCommit = "no_commit";

    /// <summary>No index engine is registered in this build.</summary>
    public const string NoEngine = "no_engine";

    /// <summary><c>Yanki:Search:IndexDirectory</c> is not a fully qualified path.</summary>
    public const string InvalidDirectory = "invalid_directory";

    /// <summary>The last attempt failed; it is retried.</summary>
    public const string Failed = "failed";

    /// <summary>The host is stopping.</summary>
    public const string Stopped = "stopped";
}
