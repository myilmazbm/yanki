using System.Diagnostics;
using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The session lookup's instruments (<see cref="YankiInstruments.Identity"/>, meter
/// <see cref="YankiInstruments.Meters.Identity"/>): how long a lookup on a cache miss took, how much of it was getting a
/// connection, how many hit <c>LookupTimeoutMs</c> and at which stage, and how many were in flight. Diagnostic only
/// (docs/m2-plan.md section 6; the reconnect wave of decision 6b). A cache hit records nothing.
/// </summary>
internal sealed class SessionLookupMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _connectionWait;
    private readonly Counter<long> _timeouts;
    private readonly Histogram<long> _concurrency;
    private int _inFlight;

    public SessionLookupMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(YankiInstruments.Meters.Identity);
        _duration = _meter.CreateHistogram<double>(YankiInstruments.Identity.SessionLookupDuration, "ms", "One session lookup on a cache miss, connection and statement, by result.");
        _connectionWait = _meter.CreateHistogram<double>(YankiInstruments.Identity.SessionLookupConnectionWait, "ms", "Of a session lookup, the time to get an open connection.");
        _timeouts = _meter.CreateCounter<long>(YankiInstruments.Identity.SessionLookupTimeouts, "{lookup}", "Session lookups that did not finish within LookupTimeoutMs, by stage.");
        _concurrency = _meter.CreateHistogram<long>(YankiInstruments.Identity.SessionLookupConcurrency, "{lookup}", "Session lookups in flight on the node when one starts, itself included.");
    }

    /// <summary>Starts timing one lookup.</summary>
    public Lookup Start()
    {
        _concurrency.Record(Interlocked.Increment(ref _inFlight));
        return new Lookup(this, Stopwatch.GetTimestamp());
    }

    public void Dispose() => _meter.Dispose();

    /// <summary>One lookup in flight: <see cref="ConnectionOpened"/> once the connection is open, then <see cref="Finished"/> once.</summary>
    internal sealed class Lookup(SessionLookupMetrics owner, long started)
    {
        private long _opened;

        /// <summary>The connection is open: records the wait for it.</summary>
        public void ConnectionOpened()
        {
            long now = Stopwatch.GetTimestamp();
            Volatile.Write(ref _opened, now);
            owner._connectionWait.Record(Stopwatch.GetElapsedTime(started, now).TotalMilliseconds);
        }

        /// <summary>The lookup ended: <c>found</c>, <c>none</c>, <c>timeout</c> or <c>failed</c>.</summary>
        public void Finished(string result)
        {
            Interlocked.Decrement(ref owner._inFlight);
            owner._duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));
            if (result == "timeout")
            {
                owner._timeouts.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Stage, Volatile.Read(ref _opened) == 0 ? "connection" : "statement"));
            }
        }
    }
}
