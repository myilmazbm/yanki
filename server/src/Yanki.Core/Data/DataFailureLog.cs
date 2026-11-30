using Microsoft.Extensions.Logging;

namespace Yanki.Core.Data;

/// <summary>
/// Lets one log line through per interval and counts the rest, so that a burst of failures (a few hundred requests
/// answered from the same pool error in one millisecond) costs one line, and the next line says how many were not
/// written. Thread-safe; one gate per place that answers a failure.
/// </summary>
public sealed class LogRateGate
{
    private readonly long _intervalTicks;
    private long _nextAllowed = long.MinValue;
    private long _suppressed;

    /// <param name="interval">At most one line per this interval.</param>
    /// <param name="timeProvider">The clock (its timestamp, not wall time).</param>
    public LogRateGate(TimeSpan interval, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        Time = timeProvider;
        _intervalTicks = (long)(interval.TotalSeconds * timeProvider.TimestampFrequency);
    }

    /// <summary>The clock of the gate.</summary>
    public TimeProvider Time { get; }

    /// <summary>
    /// True when a line may be written now; <paramref name="suppressed"/> is then the number of occurrences not written
    /// since the last line. False counts this occurrence as suppressed.
    /// </summary>
    public bool TryEnter(out long suppressed)
    {
        long now = Time.GetTimestamp();
        long next = Interlocked.Read(ref _nextAllowed);
        if (now >= next && Interlocked.CompareExchange(ref _nextAllowed, now + _intervalTicks, next) == next)
        {
            suppressed = Interlocked.Exchange(ref _suppressed, 0);
            return true;
        }

        Interlocked.Increment(ref _suppressed);
        suppressed = 0;
        return false;
    }
}

/// <summary>
/// The log line of a request or a background read answered "unavailable" because of a transient backend failure
/// (<see cref="DataUnavailableException"/>): where, and the <see cref="DataFailure"/> fields. No token, no connection
/// string, no SQL text, no provider message (it can carry server, database and login names), no user or conversation.
/// </summary>
public static partial class DataFailureLog
{
    /// <summary>The default interval of a <see cref="LogRateGate"/> for these lines.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>Writes the line through <paramref name="gate"/>.</summary>
    /// <param name="logger">The logger.</param>
    /// <param name="gate">The gate of <paramref name="site"/>.</param>
    /// <param name="site">A fixed name of the place, e.g. <c>GET /api/v1/sync</c> or <c>ws send</c>.</param>
    /// <param name="exception">The failure.</param>
    /// <param name="outcome">What the caller did, e.g. <c>answered 503</c>.</param>
    public static void Unavailable(ILogger logger, LogRateGate gate, string site, DataUnavailableException exception, string outcome)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(exception);
        if (!logger.IsEnabled(LogLevel.Warning) || !gate.TryEnter(out long suppressed))
        {
            return;
        }

        DataFailure f = exception.Failure;
        Write(logger, site, outcome, f.StageName, f.Kind, f.ErrorNumber, f.ErrorClass, f.ElapsedMs, suppressed);
    }

    [LoggerMessage(EventId = 1091, Level = LogLevel.Warning,
        Message = "{Site}: the backend is unavailable, {Outcome}. Stage {Stage}, kind {Kind}, SQL error {ErrorNumber} class {ErrorClass}, after {ElapsedMs} ms; {Suppressed} more since the last line.")]
    private static partial void Write(
        ILogger logger, string site, string outcome, string stage, string kind, int errorNumber, int errorClass, double elapsedMs, long suppressed);
}
