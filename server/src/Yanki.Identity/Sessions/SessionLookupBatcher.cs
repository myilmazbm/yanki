using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Turns the session lookups that are waiting at the same moment into one SQL statement on one connection
/// (<see cref="SqlSessionStore.FindActiveBatchAsync"/>). A lookup that finds no batch running starts one at once, so a
/// lone lookup waits for nothing; while <see cref="MaxConcurrentBatches"/> batches run, new lookups queue in memory and
/// the next batch takes all of them (up to <see cref="MaxBatchSize"/> distinct tokens).
/// </summary>
/// <remarks>
/// <para>Why: in a reconnect wave thousands of Hellos miss the cache of the node they land on at once. One statement
/// per lookup needs one pooled connection per lookup; when the pool has fewer idle connections than lookups, SqlClient
/// hands out the rest one at a time (async opens wait in a single queue, each new physical connection is a login),
/// so lookups waited for a connection until <see cref="SessionOptions.LookupTimeout"/>, failed after SQL had done the
/// work, and the refused clients came back with a new attempt elsewhere. Batched, the wave's lookups need at most
/// <see cref="MaxConcurrentBatches"/> connections and a few statements, whatever the size of the wave.</para>
/// <para>The batches run on the session-check pool (<see cref="Yanki.Data.SqlConnectionSource.OpenSessionCheckAsync"/>),
/// which nothing else draws from except the end poll, so a wave's demand on the node's main pool (replays, sends,
/// <c>/sync</c>) cannot make a lookup wait for a connection.</para>
/// <para>Every caller keeps its own bound: it waits at most <see cref="SessionOptions.LookupTimeout"/> from its call,
/// queue included, and gets <see cref="TimeoutException"/> after that (temporarily unavailable, never a rejection).
/// A batch is bounded by the same time; a batch that fails or times out fails every lookup in it.</para>
/// <para>Cost (not measured; docs/identity-sessions.md, "Doğrulama" 5): a queued lookup also waits for the batches
/// ahead of it, so when SQL answers a statement in L, a lookup that arrives just after both runners started needs about
/// 2L. One statement per lookup tolerated a statement of up to the full timeout; here the worst case tolerates about
/// half of it.</para>
/// </remarks>
internal sealed class SessionLookupBatcher
{
    /// <summary>Most distinct tokens one statement looks up (the realtime Hello limit's default, 256).</summary>
    internal const int MaxBatchSize = 256;

    /// <summary>Most batches in flight on a node, which is also the most connections the lookups hold.</summary>
    internal const int MaxConcurrentBatches = 2;

    private readonly SqlSessionStore _store;
    private readonly SessionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SessionLookupMetrics? _metrics;
    private readonly Lock _gate = new();
    private Dictionary<string, Pending> _queued = new(StringComparer.Ordinal);
    private int _running;
    private long _batches;

    public SessionLookupBatcher(SqlSessionStore store, IOptions<SessionOptions> options, TimeProvider timeProvider, SessionLookupMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options.Value;
        _timeProvider = timeProvider;
        _metrics = metrics;
    }

    /// <summary>Batch statements run so far (tests).</summary>
    internal long BatchCount => Interlocked.Read(ref _batches);

    /// <summary>
    /// The session behind <paramref name="tokenHash"/> when it can be used now, otherwise null. Throws
    /// <see cref="TimeoutException"/> when it took longer than <see cref="SessionOptions.LookupTimeout"/> and
    /// <see cref="SqlException"/> when its batch failed in SQL.
    /// </summary>
    public async Task<ActiveSessionRow?> FindAsync(string tokenHash, CancellationToken cancellationToken)
    {
        SessionLookupMetrics.Lookup? timing = _metrics?.Start();
        string result = "failed";
        Pending pending;
        bool start;
        lock (_gate)
        {
            if (!_queued.TryGetValue(tokenHash, out pending!))
            {
                pending = new Pending();
                _queued.Add(tokenHash, pending);
            }

            start = _running < MaxConcurrentBatches;
            if (start)
            {
                _running++;
            }
        }

        if (start)
        {
            _ = RunBatchesAsync();
        }

        try
        {
            ActiveSessionRow? row = await pending.Result.Task.WaitAsync(_options.LookupTimeout, _timeProvider, cancellationToken);
            result = row is null ? "none" : "found";
            return row;
        }
        catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
        {
            result = "timeout";
            timing?.TimedOut(pending.Stage);
            throw new TimeoutException($"The session lookup did not complete within {_options.LookupTimeoutMs} ms.");
        }
        finally
        {
            timing?.Finished(result);
        }
    }

    /// <summary>Runs batches until nothing is queued; one of at most <see cref="MaxConcurrentBatches"/> runners.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A runner is detached from its callers; any failure is handed to the lookups of its batch.")]
    private async Task RunBatchesAsync()
    {
        // Leave the caller's stack first: the caller awaits its own lookup, not the runner.
        await Task.Yield();
        while (true)
        {
            Dictionary<string, Pending> batch;
            lock (_gate)
            {
                if (_queued.Count == 0)
                {
                    _running--;
                    return;
                }

                if (_queued.Count <= MaxBatchSize)
                {
                    batch = _queued;
                    _queued = new Dictionary<string, Pending>(StringComparer.Ordinal);
                }
                else
                {
                    batch = new Dictionary<string, Pending>(MaxBatchSize, StringComparer.Ordinal);
                    foreach (KeyValuePair<string, Pending> entry in _queued)
                    {
                        batch.Add(entry.Key, entry.Value);
                        if (batch.Count == MaxBatchSize)
                        {
                            break;
                        }
                    }

                    foreach (string key in batch.Keys)
                    {
                        _queued.Remove(key);
                    }
                }
            }

            Interlocked.Increment(ref _batches);
            foreach (Pending pending in batch.Values)
            {
                pending.Stage = SessionLookupMetrics.Stages.Connection;
            }

            using var timeout = new CancellationTokenSource(_options.LookupTimeout, _timeProvider);
            try
            {
                DateTime now = IdentitySql.Truncate(_timeProvider.GetUtcNow());
                SessionLookupMetrics.Batch? timing = _metrics?.StartBatch(batch.Count);
                IReadOnlyDictionary<string, ActiveSessionRow> found = await _store.FindActiveBatchAsync(
                    batch.Keys,
                    now,
                    now - _options.AbsoluteLifetime,
                    () =>
                    {
                        timing?.ConnectionOpened();
                        foreach (Pending pending in batch.Values)
                        {
                            pending.Stage = SessionLookupMetrics.Stages.Statement;
                        }
                    },
                    timeout.Token);
                timing?.Finished();
                foreach (KeyValuePair<string, Pending> entry in batch)
                {
                    entry.Value.Result.TrySetResult(found.TryGetValue(entry.Key, out ActiveSessionRow? row) ? row : null);
                }
            }
            catch (Exception ex)
            {
                Exception failure = ex is OperationCanceledException || (ex is SqlException && timeout.IsCancellationRequested)
                    ? new TimeoutException($"The session lookup did not complete within {_options.LookupTimeoutMs} ms.", ex)
                    : ex;
                foreach (Pending pending in batch.Values)
                {
                    pending.Result.TrySetException(failure);

                    // Its callers may all have timed out already: observe it here so it is not reported as unobserved.
                    _ = pending.Result.Task.Exception;
                }
            }
        }
    }

    /// <summary>One token's lookup, shared by every caller that asked for it while it was queued.</summary>
    private sealed class Pending
    {
        public TaskCompletionSource<ActiveSessionRow?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Where the lookup is (for the timeout counter): queued, waiting for a connection, or in the statement.</summary>
        public volatile string Stage = SessionLookupMetrics.Stages.Queue;
    }
}
