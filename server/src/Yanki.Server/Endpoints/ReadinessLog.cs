using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Diagnostics;

namespace Yanki.Server.Endpoints;

/// <summary>
/// M4 (m4-lab2-findings, decision 3): a readiness probe's answer is not an event. The node writes one line when the set of
/// its failing readiness checks changes (<see cref="YankiLogEventIds.ReadinessNotReady"/>, which checks and their short
/// reasons as the answer gives them), one when it is ready again (<see cref="YankiLogEventIds.ReadinessReady"/>), and while
/// it stays not ready at most one reminder per <see cref="ReminderInterval"/> (<see cref="YankiLogEventIds.ReadinessStillNotReady"/>).
/// A load balancer that asks every second therefore writes a few lines per outage, not thousands per hour.
/// </summary>
/// <remarks>
/// <para>"Not ready" is the answer 503: at least one check is <see cref="HealthStatus.Unhealthy"/>. A degraded check
/// (the file share, a search index on an api node) leaves the node ready (200) and has its own lines. The set is compared
/// by the checks' names; a reason that changes while the same checks fail (a timing in it, say) writes nothing.</para>
/// <para>A check that flaps (failing at one probe, passing at the next) would change the set at every probe. A change is
/// therefore written at once only when the last change line is at least <see cref="ChangeSpacing"/> old; a change inside
/// that spacing is held, and the first probe after it writes the state it then finds, with the number of changes seen
/// since the last line (also when that state is the one the last line reported: a dip inside the spacing is still said).
/// So a flapping check writes at most one change line per minute, and each line says how often it changed.</para>
/// <para>The reasons are the checks' own descriptions, as the anonymous answer gives them: no account, server or database
/// name (m4-lab-findings (c)). A check that threw has the exception's message as its description; that message is not
/// written in the change line (it may name a server or an account), only the exception's type. The exception itself, with
/// its message and stack, is written once with the change line at Information (<see cref="YankiLogEventIds.ReadinessCheckThrew"/>:
/// the node's JSON log, never the Application log), so that an exception nobody expected can still be diagnosed.</para>
/// <para>A healthy answer while the node is known ready costs one volatile read; the lock is taken only while the node is
/// not ready or its state is changing.</para>
/// </remarks>
internal sealed partial class ReadinessLog(ILogger logger, TimeProvider time)
{
    /// <summary>The shortest time between two change lines; changes inside it are held and counted.</summary>
    public static readonly TimeSpan ChangeSpacing = TimeSpan.FromMinutes(1);

    /// <summary>How often a node that stays not ready is reported again.</summary>
    public static readonly TimeSpan ReminderInterval = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();

    // The set the last line reported ("" = ready; before any line the node counts as ready, so a node that starts not
    // ready says so once).
    private string _written = string.Empty;
    private string _seen = string.Empty;
    private int _changes;
    private DateTimeOffset? _changeLineAt;
    private DateTimeOffset _lineAt;
    private DateTimeOffset _notReadySince;
    private DateTimeOffset _stretchSince;

    // True while the last line said "ready" and the last probe was ready too: a healthy answer then has nothing to do.
    private volatile bool _settledReady = true;

    /// <summary>Takes one readiness answer.</summary>
    /// <param name="report">The report <c>/readyz</c> answers with.</param>
    public void Observe(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Status != HealthStatus.Unhealthy && _settledReady)
        {
            return;
        }

        string current = report.Status == HealthStatus.Unhealthy ? FailingNames(report) : string.Empty;
        DateTimeOffset now = time.GetUtcNow();
        lock (_gate)
        {
            if (!string.Equals(current, _seen, StringComparison.Ordinal))
            {
                if (_seen.Length == 0)
                {
                    _stretchSince = now;
                }

                _changes++;
                _seen = current;
            }

            bool spaced = _changeLineAt is not { } last || now - last >= ChangeSpacing;
            if (string.Equals(current, _written, StringComparison.Ordinal))
            {
                if (current.Length > 0)
                {
                    if (_changes > 0 && spaced)
                    {
                        // Not ready, as the last line said, but ready (or otherwise) in between, held inside the spacing:
                        // said once, with the number of changes.
                        string checks = Describe(report);
                        int changes = Changes();
                        LogNotReady(logger, checks, changes);
                        LogThrown(report);
                        _changeLineAt = now;
                        _lineAt = now;

                        // The node was ready in between: the reminder counts from the start of this stretch.
                        _notReadySince = _stretchSince;
                    }
                    else if (now - _lineAt >= ReminderInterval)
                    {
                        long minutes = (long)(now - _notReadySince).TotalMinutes;
                        string checks = Describe(report);
                        int changes = Changes();
                        LogStillNotReady(logger, minutes, checks, changes);
                        _lineAt = now;
                    }

                    return;
                }

                if (_changes == 0)
                {
                    _settledReady = true;
                }
                else if (spaced)
                {
                    // Ready, as the last line said, but not ready in between (held inside the spacing): said once.
                    long seconds = (long)(now - _stretchSince).TotalSeconds;
                    int changes = Changes();
                    LogReady(logger, seconds, changes);
                    _changeLineAt = now;
                    _lineAt = now;
                    _settledReady = true;
                }
                else
                {
                    _settledReady = false;
                }

                return;
            }

            if (!spaced)
            {
                // Held: the first probe after the spacing writes the state it then finds.
                _settledReady = false;
                return;
            }

            int changed = Changes();
            if (current.Length == 0)
            {
                long seconds = (long)(now - _stretchSince).TotalSeconds;
                LogReady(logger, seconds, changed);
            }
            else
            {
                if (_written.Length == 0)
                {
                    _notReadySince = now;
                }

                string checks = Describe(report);
                LogNotReady(logger, checks, changed);
                LogThrown(report);
            }

            _written = current;
            _changeLineAt = now;
            _lineAt = now;
            _settledReady = current.Length == 0;
        }
    }

    /// <summary>The changes seen since the last line (at least one when a change is written), and starts counting again.</summary>
    private int Changes()
    {
        int changes = _changes;
        _changes = 0;
        return changes;
    }

    /// <summary>
    /// Writes, with a change line, each failing check that threw, with its exception (at Information: the JSON log, not the
    /// Application log). The change line names only the exception's type and the framework's own per-check line is kept out
    /// of the log (<see cref="Logging.YankiLogging.IsProbeCheckLine"/>), so this is where the message and the stack of an
    /// exception nobody expected can be found; once per change, never per probe.
    /// </summary>
    private void LogThrown(HealthReport report)
    {
        foreach ((string name, HealthReportEntry entry) in report.Entries)
        {
            if (entry.Status == HealthStatus.Unhealthy && entry.Exception is { } thrown)
            {
                LogCheckThrew(logger, name, thrown);
            }
        }
    }

    private static string FailingNames(HealthReport report)
    {
        var names = new List<string>();
        foreach ((string name, HealthReportEntry entry) in report.Entries)
        {
            if (entry.Status == HealthStatus.Unhealthy)
            {
                names.Add(name);
            }
        }

        names.Sort(StringComparer.Ordinal);
        return string.Join(',', names);
    }

    /// <summary>"name: reason; name: reason" of the failing checks, in name order.</summary>
    private static string Describe(HealthReport report)
    {
        var parts = new List<string>();
        foreach ((string name, HealthReportEntry entry) in report.Entries.OrderBy(static e => e.Key, StringComparer.Ordinal))
        {
            if (entry.Status != HealthStatus.Unhealthy)
            {
                continue;
            }

            string reason = entry.Exception is { } thrown && (entry.Description is null || entry.Description == thrown.Message)
                ? $"the check failed with {thrown.GetType().Name}"
                : entry.Description ?? "no reason given";
            parts.Add($"{name}: {reason.TrimEnd('.', ' ')}");
        }

        return string.Join("; ", parts);
    }

    [LoggerMessage(EventId = YankiLogEventIds.ReadinessNotReady, Level = LogLevel.Warning,
        Message = "The node is not ready (/readyz answers 503): {Checks}. Changes of the failing checks since the last readiness line: {Changes}.")]
    private static partial void LogNotReady(ILogger logger, string checks, int changes);

    [LoggerMessage(EventId = YankiLogEventIds.ReadinessStillNotReady, Level = LogLevel.Warning,
        Message = "The node is still not ready after {Minutes} minutes (/readyz answers 503): {Checks}. Changes since the last readiness line: {Changes}.")]
    private static partial void LogStillNotReady(ILogger logger, long minutes, string checks, int changes);

    [LoggerMessage(EventId = YankiLogEventIds.ReadinessCheckThrew, Level = LogLevel.Information,
        Message = "The readiness check {Check} failed with an exception (the readiness line names only its type).")]
    private static partial void LogCheckThrew(ILogger logger, string check, Exception exception);

    [LoggerMessage(EventId = YankiLogEventIds.ReadinessReady, Level = LogLevel.Information,
        Message = "The node is ready again (/readyz answers 200), {Seconds} seconds after it last became not ready. Changes of the failing checks since the last readiness line: {Changes}.")]
    private static partial void LogReady(ILogger logger, long seconds, int changes);
}
