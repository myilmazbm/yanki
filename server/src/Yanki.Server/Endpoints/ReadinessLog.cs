using Microsoft.Extensions.Diagnostics.HealthChecks;
using Yanki.Core.Diagnostics;
using Yanki.Server.Hosting;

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
/// <para>A Warning means a node that should be ready is not (the lead's decision after the review). Two not-ready states
/// are expected and are written at Information instead (<see cref="YankiLogEventIds.ReadinessNotReadyExpected"/>, the JSON
/// log only): a node that has not been ready once yet, within <see cref="StartGrace"/> of the node's start (not of the first
/// probe), and a set that is only the drain check (a requested stop). A node still not ready when the grace ends writes the
/// Warning at the first probe after it, with its reminders. The rule an administrator builds on (the lead's decision after
/// the second review): a Warning 3855 of a node is closed by that node's next 3857, which the Application log admits by its
/// id. A process cannot know what the process before it wrote, so 3857 is written at the process's first ready answer (once
/// per start, at once, not held by the spacing) and after that whenever the node is ready again after a stretch for which a
/// Warning was written; any other stretch ends with <see cref="YankiLogEventIds.ReadinessReadyUnwarned"/> (the JSON log
/// only). An ordinary start therefore writes one 3857 and nothing at Warning; a node stopped while a Warning is open leaves
/// it open until its next start's 3857.</para>
/// <para>A check that flaps (failing at one probe, passing at the next) would change the set at every probe. A change is
/// therefore written at once only when the last change line is at least <see cref="ChangeSpacing"/> old; a change inside
/// that spacing is held, and the first probe after it writes the state it then finds, with the number of changes seen
/// since the last line (also when that state is the one the last line reported: a dip inside the spacing is still said).
/// So a flapping check writes at most one change line per minute, and each line says how often it changed. The one
/// exception: an expected stretch that stops being expected (the grace ended, a check failed beside the drain) writes its
/// Warning at once, once per stretch. A held minute that contained a not-ready set that was not expected, while no Warning
/// stood, is written as one Warning 3855 (the checks that failed in it and the changes) also when the probe that ends the
/// minute finds the node ready; the 3857 that closes it follows at once. A node that flaps for an hour thus writes at most
/// one Warning and one closing line a minute; a held minute of expected sets only stays in the JSON log.</para>
/// <para>The reasons are the checks' own descriptions, as the anonymous answer gives them: no account, server or database
/// name (m4-lab-findings (c)). A check that threw has the exception's message as its description; that message is not
/// written in the change line (it may name a server or an account), only the exception's type. The exception itself, with
/// its message and stack, is written once with the change line at Information (<see cref="YankiLogEventIds.ReadinessCheckThrew"/>:
/// the node's JSON log, never the Application log), so that an exception nobody expected can still be diagnosed.</para>
/// <para>A healthy answer while the node is known ready costs one volatile read; the lock is taken only while the node is
/// not ready or its state is changing, and once at the first healthy probe (which records that the node has been ready and
/// writes the start's 3857).</para>
/// </remarks>
internal sealed partial class ReadinessLog(ILogger logger, TimeProvider time, DateTimeOffset startedAt)
{
    /// <summary>The shortest time between two change lines; changes inside it are held and counted.</summary>
    public static readonly TimeSpan ChangeSpacing = TimeSpan.FromMinutes(1);

    /// <summary>How often a node that stays not ready is reported again.</summary>
    public static readonly TimeSpan ReminderInterval = TimeSpan.FromMinutes(10);

    /// <summary>From the node's start, how long a node that has not been ready yet is not ready without a Warning.</summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(60);

    // The two moments a 3857 counts its seconds from (a closed set).
    private const string SinceStart = "the process started (its first ready answer)";
    private const string SinceNotReady = "it last became not ready";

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

    // A Warning 3855 was written for the current not-ready stretch: its end is said by 3857, which the Application log takes.
    private bool _warned;

    // A probe has found the node ready once; until then (and within the grace) not ready is expected. The first ready probe
    // of the process writes 3857 (once per start), so a Warning an earlier process left open is closed.
    private bool _everReady;

    // The failing checks ("name: reason" by name) of the not-ready sets that were not expected and were held inside the
    // spacing while no Warning stood: the next line writes them as one 3855 for that minute, also when it finds the node ready.
    private readonly SortedDictionary<string, string> _held = new(StringComparer.Ordinal);

    // True while the last line said "ready" and the last probe was ready too: a healthy answer then has nothing to do. False
    // at first, so the first healthy probe records that the node has been ready.
    private volatile bool _settledReady;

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
            // The process's first ready probe writes 3857 at once (not held by the spacing): it closes a Warning that an
            // earlier process of this node left open.
            bool firstReady = current.Length == 0 && !_everReady;
            if (current.Length == 0)
            {
                _everReady = true;
            }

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
                    bool expected = IsExpected(current, now);
                    if (_changes > 0 && spaced)
                    {
                        // Not ready, as the last line said, but ready (or otherwise) in between, held inside the spacing:
                        // said once, with the number of changes.
                        WriteNotReady(report, current, now, Changes());

                        // The node was ready in between: the reminder counts from the start of this stretch.
                        _notReadySince = _stretchSince;
                    }
                    else if (!_warned)
                    {
                        if (!expected)
                        {
                            // The stretch was expected (a start inside its grace) and is no longer: the Warning now.
                            WriteNotReady(report, current, now, Changes());
                        }
                    }
                    else if (!expected && now - _lineAt >= ReminderInterval)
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
                    if (firstReady)
                    {
                        // A start that is ready at its first probe: the start's 3857. It is not a change, so it does not
                        // hold a change right after it.
                        long seconds = (long)(now - startedAt).TotalSeconds;
                        LogReady(logger, seconds, SinceStart, 0);
                        _warned = false;
                    }

                    _settledReady = true;
                }
                else if (spaced || firstReady)
                {
                    // Ready, as the last line said, but not ready in between (held inside the spacing): said once. A held
                    // set that was not expected is the minute's Warning first, which the ready line then closes.
                    int changes = WriteHeldWarning(Changes());
                    WriteReady(now, changes, firstReady);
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

            // An expected stretch that stops being expected writes its Warning at once (once per stretch: it sets _warned).
            bool escalates = current.Length > 0 && _written.Length > 0 && !_warned && !IsExpected(current, now);
            if (!spaced && !escalates && !firstReady)
            {
                // Held: the first probe after the spacing writes the state it then finds. A set held while no Warning
                // stands that is not expected (a node that was ready flaps) is kept for that line: the node is seen.
                if (current.Length > 0 && !_warned && !IsExpected(current, now))
                {
                    Hold(report);
                }

                _settledReady = false;
                return;
            }

            int changed = Changes();
            if (current.Length == 0)
            {
                changed = WriteHeldWarning(changed);
                WriteReady(now, changed, firstReady);
            }
            else
            {
                if (_written.Length == 0)
                {
                    _notReadySince = now;
                }

                if (IsExpected(current, now))
                {
                    // Expected now (a drain), but the minute held a set that was not: that minute's Warning first.
                    changed = WriteHeldWarning(changed);
                }

                WriteNotReady(report, current, now, changed);
            }

            _written = current;
            _changeLineAt = now;
            _lineAt = now;
            _settledReady = current.Length == 0;
        }
    }

    /// <summary>
    /// True for a not-ready state that is not a fault: before the node was first ready, within <see cref="StartGrace"/> of
    /// its start; or a requested stop's drain alone.
    /// </summary>
    private bool IsExpected(string failing, DateTimeOffset now) =>
        string.Equals(failing, DrainingHealthCheck.Name, StringComparison.Ordinal) ||
        (!_everReady && now - startedAt < StartGrace);

    /// <summary>The change line of a not-ready state: a Warning, or Information when the state is expected.</summary>
    private void WriteNotReady(HealthReport report, string failing, DateTimeOffset now, int changes)
    {
        string checks = Describe(report);
        if (IsExpected(failing, now))
        {
            LogNotReadyExpected(logger, checks, changes);
        }
        else
        {
            LogNotReady(logger, checks, changes);
            _warned = true;
        }

        LogThrown(report);
        _held.Clear();
        _changeLineAt = now;
        _lineAt = now;
    }

    /// <summary>
    /// The ready line: 3857 at the process's first ready answer (once per start) and when a Warning was written for the
    /// stretch (it closes it); otherwise the JSON-only line.
    /// </summary>
    private void WriteReady(DateTimeOffset now, int changes, bool firstReady)
    {
        if (firstReady)
        {
            long sinceStart = (long)(now - startedAt).TotalSeconds;
            LogReady(logger, sinceStart, SinceStart, changes);
        }
        else if (_warned)
        {
            long seconds = (long)(now - _stretchSince).TotalSeconds;
            LogReady(logger, seconds, SinceNotReady, changes);
        }
        else
        {
            long seconds = (long)(now - _stretchSince).TotalSeconds;
            LogReadyUnwarned(logger, seconds, changes);
        }

        _held.Clear();
        _warned = false;
    }

    /// <summary>Keeps the failing checks of a held set that was not expected, for the minute's Warning.</summary>
    private void Hold(HealthReport report)
    {
        foreach ((string name, HealthReportEntry entry) in report.Entries)
        {
            if (entry.Status == HealthStatus.Unhealthy)
            {
                _held[name] = $"{name}: {Reason(entry)}";
            }
        }
    }

    /// <summary>
    /// Writes the Warning 3855 for a minute in which a set that was not expected was held while no Warning stood (a node
    /// that flaps), with the checks that failed in it and the changes; the line written after it closes it or carries the
    /// state found. Returns the changes left for that line (none once the Warning carried them).
    /// </summary>
    private int WriteHeldWarning(int changes)
    {
        if (_held.Count == 0 || _warned)
        {
            _held.Clear();
            return changes;
        }

        string checks = string.Join("; ", _held.Values);
        LogNotReady(logger, checks, changes);
        _warned = true;
        _held.Clear();
        return 0;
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

            parts.Add($"{name}: {Reason(entry)}");
        }

        return string.Join("; ", parts);
    }

    /// <summary>A failing check's short reason: its description, or only its exception's type when it threw.</summary>
    private static string Reason(HealthReportEntry entry)
    {
        string reason = entry.Exception is { } thrown && (entry.Description is null || entry.Description == thrown.Message)
            ? $"the check failed with {thrown.GetType().Name}"
            : entry.Description ?? "no reason given";
        return reason.TrimEnd('.', ' ');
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
        Message = "The node is ready (/readyz answers 200), {Seconds} seconds after {Since}. Changes of the failing checks since the last readiness line: {Changes}.")]
    private static partial void LogReady(ILogger logger, long seconds, string since, int changes);

    [LoggerMessage(EventId = YankiLogEventIds.ReadinessNotReadyExpected, Level = LogLevel.Information,
        Message = "The node is not ready yet or is draining (/readyz answers 503), as expected at a start or a requested stop: {Checks}. Changes of the failing checks since the last readiness line: {Changes}.")]
    private static partial void LogNotReadyExpected(ILogger logger, string checks, int changes);

    [LoggerMessage(EventId = YankiLogEventIds.ReadinessReadyUnwarned, Level = LogLevel.Information,
        Message = "The node is ready (/readyz answers 200), {Seconds} seconds after it became not ready; no readiness warning was written for that stretch. Changes of the failing checks since the last readiness line: {Changes}.")]
    private static partial void LogReadyUnwarned(ILogger logger, long seconds, int changes);
}
