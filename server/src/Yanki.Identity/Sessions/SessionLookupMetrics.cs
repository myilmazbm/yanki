using System.Diagnostics;
using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The session lookup's instruments (<see cref="YankiInstruments.Identity"/>, meter
/// <see cref="YankiInstruments.Meters.Identity"/>). Per lookup on a cache miss: how long it took by result, how many hit
/// <c>LookupTimeoutMs</c> and at which stage, how many were in flight. Per batch statement
/// (<see cref="SessionLookupBatcher"/>): its size, the time to get its connection and its whole duration. Diagnostic
/// only (docs/m2-plan.md section 6; the reconnect wave of decision 6b). A cache hit records nothing. Also why a lookup
/// missed the cache, and every end poll's duration: the cache is used only while the end poll keeps up.
/// </summary>
internal sealed class SessionLookupMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _connectionWait;
    private readonly Counter<long> _timeouts;
    private readonly Histogram<long> _concurrency;
    private readonly Histogram<long> _batchSize;
    private readonly Histogram<double> _batchDuration;
    private readonly Counter<long> _cacheMisses;
    private readonly Histogram<double> _endPoll;
    private int _inFlight;

    public SessionLookupMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(YankiInstruments.Meters.Identity);
        _duration = _meter.CreateHistogram<double>(YankiInstruments.Identity.SessionLookupDuration, "ms", "One session lookup on a cache miss, queue, connection and statement, by result.");
        _connectionWait = _meter.CreateHistogram<double>(YankiInstruments.Identity.SessionLookupConnectionWait, "ms", "Of a session lookup batch, the time to get an open connection.");
        _timeouts = _meter.CreateCounter<long>(YankiInstruments.Identity.SessionLookupTimeouts, "{lookup}", "Session lookups that did not finish within LookupTimeoutMs, by stage.");
        _concurrency = _meter.CreateHistogram<long>(YankiInstruments.Identity.SessionLookupConcurrency, "{lookup}", "Session lookups in flight on the node when one starts, itself included.");
        _batchSize = _meter.CreateHistogram<long>(YankiInstruments.Identity.SessionLookupBatchSize, "{token}", "Distinct tokens one session lookup statement looked up.");
        _batchDuration = _meter.CreateHistogram<double>(YankiInstruments.Identity.SessionLookupBatchDuration, "ms", "One session lookup batch, connection and statement.");
        _cacheMisses = _meter.CreateCounter<long>(YankiInstruments.Identity.SessionLookupCacheMisses, "{lookup}", "Session lookups that went to SQL, by why the node-local cache did not answer.");
        _endPoll = _meter.CreateHistogram<double>(YankiInstruments.Identity.SessionEndPollDuration, "ms", "One session end poll, connection and statement, by result.");
    }

    /// <summary>A lookup goes to SQL: <c>absent</c> or <c>untrusted</c> (<see cref="YankiInstruments.Identity.SessionLookupCacheMisses"/>).</summary>
    public void CacheMiss(bool untrusted) =>
        _cacheMisses.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Reason, untrusted ? "untrusted" : "absent"));

    /// <summary>One end poll ended after <paramref name="elapsed"/>.</summary>
    public void EndPollFinished(TimeSpan elapsed, bool succeeded) =>
        _endPoll.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, succeeded ? "ok" : "failed"));

    /// <summary>Starts timing one lookup.</summary>
    public Lookup Start()
    {
        _concurrency.Record(Interlocked.Increment(ref _inFlight));
        return new Lookup(this, Stopwatch.GetTimestamp());
    }

    /// <summary>Starts timing one batch of <paramref name="size"/> tokens.</summary>
    public Batch StartBatch(int size)
    {
        _batchSize.Record(size);
        return new Batch(this, Stopwatch.GetTimestamp());
    }

    public void Dispose() => _meter.Dispose();

    /// <summary>Values of <see cref="YankiInstruments.Tags.Stage"/> on the timeout counter.</summary>
    internal static class Stages
    {
        /// <summary>Waiting in memory for a batch to take it.</summary>
        public const string Queue = "queue";

        /// <summary>Its batch was waiting for a connection.</summary>
        public const string Connection = "connection";

        /// <summary>Its batch's statement was running.</summary>
        public const string Statement = "statement";
    }

    /// <summary>One lookup in flight: <see cref="TimedOut"/> at most once, then <see cref="Finished"/> once.</summary>
    internal sealed class Lookup(SessionLookupMetrics owner, long started)
    {
        /// <summary>The lookup hit its time limit at <paramref name="stage"/> (<see cref="Stages"/>).</summary>
        public void TimedOut(string stage) =>
            owner._timeouts.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Stage, stage));

        /// <summary>The lookup ended: <c>found</c>, <c>none</c>, <c>timeout</c> or <c>failed</c>.</summary>
        public void Finished(string result)
        {
            Interlocked.Decrement(ref owner._inFlight);
            owner._duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));
        }
    }

    /// <summary>One batch: <see cref="ConnectionOpened"/> once the connection is open, <see cref="Finished"/> when its rows are read.</summary>
    internal sealed class Batch(SessionLookupMetrics owner, long started)
    {
        public void ConnectionOpened() =>
            owner._connectionWait.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        public void Finished() =>
            owner._batchDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
}
