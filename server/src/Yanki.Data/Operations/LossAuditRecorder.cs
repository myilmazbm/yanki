using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Operations;

namespace Yanki.Data.Operations;

/// <summary>
/// The loss audit's recorder (T12, P17 c, P18 a; docs/data-model.md "loss_audits"). Every method only enqueues, in
/// constant time, never awaiting, never throwing; <see cref="LossAuditWriter"/> folds the queue into one change per
/// session-day and writes it in batches, so a reconnect wave of a thousand <c>/sync</c>s becomes a few statements, not a
/// thousand single-row writes. A session-day's first sighting is queued at most once per node (the set of session-days
/// this node already queued); later ones are counted as coalesced and cost one dictionary probe.
/// </summary>
/// <remarks>
/// With <see cref="OperationsOptions.LossAuditEnabled"/> off (the default) <see cref="Enabled"/> is false, the callers
/// make no call, nothing is allocated here and the writer returns at once: the feature adds no work to any path.
/// </remarks>
public sealed class LossAuditRecorder : ILossAuditRecorder
{
    /// <summary>Events waiting for the writer; above this a sighting is dropped (and its session-day may be queued again).</summary>
    internal const int QueueCapacity = 65_536;

    private readonly Channel<LossAuditEvent>? _queue;
    private readonly ConcurrentDictionary<SessionDay, byte>? _queued;

    /// <summary>Creates the recorder; with the option off it holds nothing.</summary>
    public LossAuditRecorder(IOptions<OperationsOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Enabled = options.Value.LossAuditEnabled;
        if (Enabled)
        {
            _queue = Channel.CreateBounded<LossAuditEvent>(new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
            _queued = new ConcurrentDictionary<SessionDay, byte>();
        }
    }

    /// <inheritdoc />
    public bool Enabled { get; }

    /// <summary>The writer's side of the queue (null when off).</summary>
    internal ChannelReader<LossAuditEvent>? Reader => _queue?.Reader;

    /// <inheritdoc />
    public void Synced(LossAuditSighting sighting)
    {
        if (_queue is null || _queued is null)
        {
            return;
        }

        var key = new SessionDay(DateOnly.FromDateTime(sighting.At), sighting.SessionId);
        if (!_queued.TryAdd(key, 0))
        {
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Synced, OperationsMetrics.LossAuditResults.Coalesced);
            return;
        }

        if (!_queue.Writer.TryWrite(new LossAuditEvent(LossAuditEventType.Synced, key, sighting.UserId, sighting.At, null)))
        {
            // Not recorded: the session's next /sync may try again.
            _queued.TryRemove(key, out _);
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Synced, OperationsMetrics.LossAuditResults.Dropped);
        }
    }

    /// <inheritdoc />
    public void DigestRequested(LossAuditSighting sighting)
    {
        if (_queue is null)
        {
            return;
        }

        var key = new SessionDay(DateOnly.FromDateTime(sighting.At), sighting.SessionId);
        if (!_queue.Writer.TryWrite(new LossAuditEvent(LossAuditEventType.Digest, key, sighting.UserId, sighting.At, null)))
        {
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Digest, OperationsMetrics.LossAuditResults.Dropped);
        }
    }

    /// <inheritdoc />
    public void Completed(LossAuditCompletion completion)
    {
        ArgumentNullException.ThrowIfNull(completion);
        if (_queue is null)
        {
            return;
        }

        LossAuditSighting sighting = completion.Sighting;
        var key = new SessionDay(DateOnly.FromDateTime(sighting.At), sighting.SessionId);
        if (!_queue.Writer.TryWrite(new LossAuditEvent(LossAuditEventType.Completed, key, sighting.UserId, sighting.At, completion)))
        {
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Completed, OperationsMetrics.LossAuditResults.Dropped);
        }
    }

    /// <summary>Forgets the session-days before <paramref name="today"/> (their first sighting can no longer come).</summary>
    internal void ForgetBefore(DateOnly today)
    {
        if (_queued is null)
        {
            return;
        }

        foreach (KeyValuePair<SessionDay, byte> entry in _queued)
        {
            if (entry.Key.Day < today)
            {
                _queued.TryRemove(entry);
            }
        }
    }

    /// <summary>
    /// Forgets session-days whose pending changes the writer gave up, so that the session's next <c>/sync</c> on this
    /// node queues its row again (otherwise a dropped first sighting would leave the session-day without a row all day).
    /// </summary>
    internal void Forget(IEnumerable<SessionDay> keys)
    {
        if (_queued is null)
        {
            return;
        }

        foreach (SessionDay key in keys)
        {
            _queued.TryRemove(key, out _);
        }
    }

    /// <summary>Events waiting for the writer (diagnostics and tests; 0 when off).</summary>
    public int QueuedEvents => _queue?.Reader.Count ?? 0;
}

/// <summary>A (UTC day, session): the unit of the loss audit report.</summary>
internal readonly record struct SessionDay(DateOnly Day, Guid SessionId);

/// <summary>What the recorder saw.</summary>
internal enum LossAuditEventType
{
    Synced,
    Digest,
    Completed,
}

/// <summary>One queued recording.</summary>
internal sealed record LossAuditEvent(LossAuditEventType Type, SessionDay Key, Guid UserId, DateTime At, LossAuditCompletion? Completion);

/// <summary>
/// Writes the recorder's queue to <c>loss_audits</c> (api nodes, while the loss audit is on): waits for the first
/// event, lets the queue gather for <see cref="GatherDelay"/>, folds everything queued into one change per session-day and
/// writes the changes in statements of up to <see cref="SqlOperationsStore.MaxRowsPerStatement"/>. A transient failure
/// keeps the folded changes for the next round (up to <see cref="MaxPending"/> session-days); on stop, what is queued is
/// written once more within a short limit.
/// </summary>
public sealed class LossAuditWriter(
    LossAuditRecorder recorder,
    SqlOperationsStore store,
    TimeProvider time,
    ILogger<LossAuditWriter> logger) : BackgroundService
{
    /// <summary>How long a round lets the queue gather before it writes.</summary>
    internal static readonly TimeSpan GatherDelay = TimeSpan.FromSeconds(2);

    /// <summary>Wait after a failed write.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>Session-days kept while SQL fails; above it the pending changes are dropped.</summary>
    internal const int MaxPending = 100_000;

    private static readonly TimeSpan FinalFlushLimit = TimeSpan.FromSeconds(5);

    private readonly Dictionary<SessionDay, Pending> _pending = [];
    private DateOnly _lastDay;

    /// <summary>Folds everything queued now into the pending changes and writes them. Returns the session-days written.</summary>
    public async Task<int> FlushOnceAsync(CancellationToken cancellationToken)
    {
        ChannelReader<LossAuditEvent>? reader = recorder.Reader;
        if (reader is null)
        {
            return 0;
        }

        while (reader.TryRead(out LossAuditEvent? item))
        {
            Fold(item);
        }

        DateOnly today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (today != _lastDay)
        {
            recorder.ForgetBefore(today);
            _lastDay = today;
        }

        if (_pending.Count == 0)
        {
            return 0;
        }

        int written = 0;
        foreach (KeyValuePair<SessionDay, Pending>[] chunk in _pending.ToArray().Chunk(SqlOperationsStore.MaxRowsPerStatement))
        {
            var changes = new List<LossAuditChange>(chunk.Length);
            foreach ((SessionDay key, Pending pending) in chunk)
            {
                changes.Add(pending.ToChange(key));
            }

            try
            {
                await store.WriteLossAuditsAsync(changes, cancellationToken);
            }
            catch (Core.Data.DataUnavailableException ex)
            {
                OperationsLog.WriteFailed(logger, "loss audit rows", changes.Count, ex);
                DropIfTooMany();
                throw;
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                // Not transient: a retry would fail the same way.
                OperationsLog.WriteFailed(logger, "loss audit rows", changes.Count, ex);
                foreach ((SessionDay key, Pending pending) in chunk)
                {
                    _pending.Remove(key);
                    pending.Count(OperationsMetrics.LossAuditResults.Failed);
                }

                recorder.Forget(chunk.Select(static entry => entry.Key));
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                string error = ex.GetType().Name;
                OperationsLog.WriteKept(logger, changes.Count, "loss audit rows", error);
                DropIfTooMany();
                throw;
            }

            foreach ((SessionDay key, Pending pending) in chunk)
            {
                _pending.Remove(key);
                pending.Count(OperationsMetrics.LossAuditResults.Written);
            }

            written += changes.Count;
        }

        return written;
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed round keeps its changes for the next one; the writer must not stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ChannelReader<LossAuditEvent>? reader = recorder.Reader;
        if (reader is null)
        {
            return; // The loss audit is off: no loop, no timer.
        }

        OperationsLog.LossAuditOn(logger);
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                await Task.Delay(GatherDelay, time, stoppingToken);
                try
                {
                    await FlushOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(RetryDelay, time, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: one last round below.
        }

        using var last = new CancellationTokenSource(FinalFlushLimit, time);
        try
        {
            await FlushOnceAsync(last.Token);
        }
        catch (Exception)
        {
            OperationsLog.Dropped(logger, _pending.Count, "loss audit rows", "the node stopped before they could be written");
            recorder.Forget(_pending.Keys);
            _pending.Clear();
        }
    }

    private void Fold(LossAuditEvent item)
    {
        if (!_pending.TryGetValue(item.Key, out Pending? pending))
        {
            pending = new Pending(item.UserId, item.At);
            _pending.Add(item.Key, pending);
        }

        pending.Add(item);
    }

    private void DropIfTooMany()
    {
        if (_pending.Count <= MaxPending)
        {
            return;
        }

        OperationsLog.Dropped(logger, _pending.Count, "loss audit rows", "the database stayed unavailable");
        foreach (Pending pending in _pending.Values)
        {
            pending.Count(OperationsMetrics.LossAuditResults.Dropped);
        }

        recorder.Forget(_pending.Keys);
        _pending.Clear();
    }

    /// <summary>One session-day's folded events.</summary>
    private sealed class Pending(Guid userId, DateTime firstSeenAt)
    {
        private int _synced;
        private int _digests;
        private int _completions;
        private DevicePlatform _platform;
        private string? _appVersion;
        private DateTime _firstSeenAt = firstSeenAt;
        private DateTime? _lastCompletedAt;
        private int _checked;
        private int _mismatches;
        private int? _failedOperations;

        public void Add(LossAuditEvent item)
        {
            if (item.At < _firstSeenAt)
            {
                _firstSeenAt = item.At;
            }

            switch (item.Type)
            {
                case LossAuditEventType.Synced:
                    _synced++;
                    break;
                case LossAuditEventType.Digest:
                    _digests = Saturating(_digests, 1);
                    break;
                case LossAuditEventType.Completed when item.Completion is { } completion:
                    _completions = Saturating(_completions, 1);
                    _checked = Saturating(_checked, Math.Max(0, completion.ConversationsChecked));
                    _mismatches = Saturating(_mismatches, Math.Max(0, completion.Mismatches));
                    if (_lastCompletedAt is null || item.At >= _lastCompletedAt)
                    {
                        _lastCompletedAt = item.At;
                        _failedOperations = Math.Max(0, completion.FailedOperations);
                        if (completion.Platform != DevicePlatform.Unknown)
                        {
                            _platform = completion.Platform;
                        }

                        _appVersion = completion.AppVersion ?? _appVersion;
                    }

                    break;
            }
        }

        public LossAuditChange ToChange(SessionDay key) => new(
            key.Day,
            key.SessionId,
            userId,
            _platform,
            _appVersion,
            Truncate(_firstSeenAt),
            _digests,
            _completions,
            _lastCompletedAt is { } at ? Truncate(at) : null,
            _checked,
            _mismatches,
            _failedOperations);

        public void Count(string result)
        {
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Synced, result, _synced);
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Digest, result, _digests);
            OperationsMetrics.LossAudit(OperationsMetrics.LossAuditTypes.Completed, result, _completions);
        }

        private static int Saturating(int value, int add) => (int)Math.Min(int.MaxValue, (long)value + add);

        private static DateTime Truncate(DateTime value) =>
            new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }
}
