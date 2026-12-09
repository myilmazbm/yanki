using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Yanki.Core.Diagnostics;
using Yanki.Server.Endpoints;
using Yanki.Server.Logging;

namespace Yanki.UnitTests.Hosting;

/// <summary>
/// M4 (m4-lab2-findings, decision 3): readiness writes a line when the set of failing checks changes, one when the node is
/// ready again and at most one reminder per ten minutes; never one per probe, also for a check that flaps.
/// </summary>
public sealed class ReadinessLogTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private readonly KeepLogger _logger = new();

    [Fact]
    public void A_node_that_stays_not_ready_writes_one_line_and_a_reminder_per_ten_minutes_then_one_when_ready()
    {
        var log = AfterGrace();
        Probe(log, Healthy(), times: 60);
        Assert.Empty(_logger.Lines);

        // An hour of probes once a second, the reason's wording changing on the way: one line, then a reminder per 10 min.
        for (int second = 0; second < 3600; second++)
        {
            log.Observe(Report(("sql", HealthStatus.Unhealthy, $"SQL Server is not reachable ({second % 7} ms)."), ("sessions", HealthStatus.Healthy, "ok")));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(
            [YankiLogEventIds.ReadinessNotReady, .. Enumerable.Repeat(YankiLogEventIds.ReadinessStillNotReady, 5)],
            _logger.Lines.Select(static l => l.Id));
        Assert.Contains("sql: SQL Server is not reachable (0 ms).", _logger.Lines[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("sessions", _logger.Lines[0].Text, StringComparison.Ordinal);

        Probe(log, Healthy(), times: 60);
        Assert.Equal(YankiLogEventIds.ReadinessReady, _logger.Lines[^1].Id);
        Assert.Equal(7, _logger.Lines.Count);
        Assert.All(_logger.Lines.Take(6), static l => Assert.Equal(LogLevel.Warning, l.Level));
    }

    [Fact]
    public void Another_failing_check_is_a_change_and_a_flapping_check_writes_at_most_one_line_a_minute()
    {
        var log = AfterGrace();
        log.Observe(Report(("sql", HealthStatus.Unhealthy, "down")));
        _time.Advance(TimeSpan.FromMinutes(2));
        log.Observe(Report(("sql", HealthStatus.Unhealthy, "down"), ("sessions", HealthStatus.Unhealthy, "not yet")));
        Assert.Equal(2, _logger.Lines.Count);
        Assert.Contains("sessions: not yet; sql: down", _logger.Lines[1].Text, StringComparison.Ordinal);
        _logger.Lines.Clear();

        // Ten minutes of a check that fails at one probe and passes at the next, probed every second.
        _time.Advance(TimeSpan.FromMinutes(2));
        for (int second = 0; second < 600; second++)
        {
            log.Observe(second % 2 == 0 ? Healthy() : Report(("sql", HealthStatus.Unhealthy, "down")));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.InRange(_logger.Lines.Count, 1, 11);
        Assert.All(_logger.Lines.Skip(1), static l => Assert.Contains("since the last readiness line: 60.", l.Text, StringComparison.Ordinal));

        // It settles ready: the held state is written once the spacing has passed, and then nothing more. Every minute's line
        // found the node ready again, so no Warning stands open: the ready line is the JSON log's, not 3857.
        Probe(log, Healthy(), times: 120);
        Assert.Equal(YankiLogEventIds.ReadinessReadyUnwarned, _logger.Lines[^1].Id);
        int count = _logger.Lines.Count;
        Probe(log, Healthy(), times: 600);
        Assert.Equal(count, _logger.Lines.Count);
    }

    [Fact]
    public void A_short_dip_inside_the_spacing_is_still_reported_and_a_degraded_check_is_ready()
    {
        var log = AfterGrace();
        log.Observe(Report(("sql", HealthStatus.Unhealthy, "down")));
        _time.Advance(ReadinessLog.ChangeSpacing);
        log.Observe(Healthy());
        Assert.Equal([YankiLogEventIds.ReadinessNotReady, YankiLogEventIds.ReadinessReady], _logger.Lines.Select(static l => l.Id));

        // Not ready for two probes, ten seconds after the last line: held, then said when the spacing has passed.
        _time.Advance(TimeSpan.FromSeconds(10));
        log.Observe(Report(("drain", HealthStatus.Unhealthy, "draining")));
        log.Observe(Healthy());
        Assert.Equal(2, _logger.Lines.Count);
        Probe(log, Report(("files-share", HealthStatus.Degraded, "uploads answer 503")), times: 70);
        Assert.Equal(3, _logger.Lines.Count);
        Assert.Equal(YankiLogEventIds.ReadinessReadyUnwarned, _logger.Lines[^1].Id);
        Assert.Contains("since the last readiness line: 2.", _logger.Lines[^1].Text, StringComparison.Ordinal);

        // Ready for one probe while the node stays not ready otherwise: said once the spacing has passed, not at the reminder.
        _time.Advance(ReadinessLog.ChangeSpacing);
        log.Observe(Report(("sql", HealthStatus.Unhealthy, "down")));
        _time.Advance(TimeSpan.FromSeconds(30));
        log.Observe(Healthy());
        Probe(log, Report(("sql", HealthStatus.Unhealthy, "down")), times: 70);
        Assert.Equal(
            [YankiLogEventIds.ReadinessNotReady, YankiLogEventIds.ReadinessNotReady],
            _logger.Lines.Skip(3).Select(static l => l.Id));
        Assert.Contains("since the last readiness line: 2.", _logger.Lines[^1].Text, StringComparison.Ordinal);

        // The reminder counts from the end of the dip (30 s after the first not-ready line), not from before it.
        Probe(log, Report(("sql", HealthStatus.Unhealthy, "down")), times: 600);
        Assert.Equal(YankiLogEventIds.ReadinessStillNotReady, _logger.Lines[^1].Id);
        Assert.Contains("still not ready after 10 minutes", _logger.Lines[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_that_threw_is_named_by_its_exception_type_not_its_message()
    {
        var log = AfterGrace();
        var thrown = new InvalidOperationException("Login failed for user 'CORP\\svc' on server sql01.corp.example.");
        log.Observe(new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["sql"] = new(HealthStatus.Unhealthy, thrown.Message, TimeSpan.Zero, thrown, null),
            },
            TimeSpan.Zero));

        Assert.Equal([YankiLogEventIds.ReadinessNotReady, YankiLogEventIds.ReadinessCheckThrew], _logger.Lines.Select(static l => l.Id));
        string text = _logger.Lines[0].Text;
        Assert.Contains("sql: the check failed with InvalidOperationException", text, StringComparison.Ordinal);
        Assert.DoesNotContain("corp", text, StringComparison.OrdinalIgnoreCase);

        // The exception itself is kept once, below Warning (the JSON log, not the Application log), so its cause can be found.
        Assert.Equal(LogLevel.Information, _logger.Lines[1].Level);
        Assert.Same(thrown, _logger.Lines[1].Exception);
        log.Observe(new HealthReport(
            new Dictionary<string, HealthReportEntry>
            {
                ["sql"] = new(HealthStatus.Unhealthy, thrown.Message, TimeSpan.Zero, thrown, null),
            },
            TimeSpan.Zero));
        Assert.Equal(2, _logger.Lines.Count);
    }

    [Fact]
    public void A_start_writes_no_warning_for_sixty_seconds_counted_from_the_nodes_start_and_writes_it_when_the_grace_ends()
    {
        // The node started 50 s before its first probe: the grace ends 10 s into the probes (the node's start counts, not
        // the first probe's).
        var log = new ReadinessLog(_logger, _time, _time.GetUtcNow() - TimeSpan.FromSeconds(50));
        HealthReport starting = Report(("sessions", HealthStatus.Unhealthy, "the first end poll has not run yet"));
        Probe(log, starting, times: 10);
        Assert.Equal([(YankiLogEventIds.ReadinessNotReadyExpected, LogLevel.Information)], _logger.Lines.Select(static l => (l.Id, l.Level)));

        // Still not ready when the grace ends: the Warning at the next probe, with its reasons, then the reminders as today.
        Probe(log, starting, times: 1);
        Assert.Equal((YankiLogEventIds.ReadinessNotReady, LogLevel.Warning), (_logger.Lines[^1].Id, _logger.Lines[^1].Level));
        Assert.Contains("sessions: the first end poll has not run yet", _logger.Lines[^1].Text, StringComparison.Ordinal);
        Probe(log, starting, times: 600);
        Assert.Equal(YankiLogEventIds.ReadinessStillNotReady, _logger.Lines[^1].Id);

        // Its end closes the Warning (3857).
        Probe(log, Healthy(), times: 1);
        Assert.Equal(
            [
                YankiLogEventIds.ReadinessNotReadyExpected, YankiLogEventIds.ReadinessNotReady,
                YankiLogEventIds.ReadinessStillNotReady, YankiLogEventIds.ReadinessReady,
            ],
            _logger.Lines.Select(static l => l.Id));
    }

    [Fact]
    public void A_start_that_becomes_ready_inside_its_grace_writes_no_warning_and_no_3857()
    {
        var log = new ReadinessLog(_logger, _time, _time.GetUtcNow());
        Probe(log, Report(("sessions", HealthStatus.Unhealthy, "not yet")), times: 20);
        Probe(log, Healthy(), times: 120);

        Assert.Equal(
            [YankiLogEventIds.ReadinessNotReadyExpected, YankiLogEventIds.ReadinessReadyUnwarned],
            _logger.Lines.Select(static l => l.Id));
        Assert.All(_logger.Lines, static l => Assert.Equal(LogLevel.Information, l.Level));
    }

    [Fact]
    public void A_drain_alone_writes_no_warning_and_no_reminder_but_a_check_failing_beside_it_does()
    {
        var log = AfterGrace();
        Probe(log, Healthy(), times: 5);

        // A requested stop that drains for half an hour: one line at Information, no reminder.
        HealthReport draining = Report(("drain", HealthStatus.Unhealthy, "The node is draining and no longer accepts new traffic."), ("sql", HealthStatus.Healthy, "ok"));
        Probe(log, draining, times: 1800);
        Assert.Equal([(YankiLogEventIds.ReadinessNotReadyExpected, LogLevel.Information)], _logger.Lines.Select(static l => (l.Id, l.Level)));

        // Anything failing beside the drain is the Warning it is today.
        log.Observe(Report(("drain", HealthStatus.Unhealthy, "draining"), ("sql", HealthStatus.Unhealthy, "down")));
        Assert.Equal((YankiLogEventIds.ReadinessNotReady, LogLevel.Warning), (_logger.Lines[^1].Id, _logger.Lines[^1].Level));
        Assert.Contains("drain: draining; sql: down", _logger.Lines[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_lost_check_on_a_node_that_was_ready_writes_the_warning_at_once_also_inside_the_start_grace()
    {
        var log = new ReadinessLog(_logger, _time, _time.GetUtcNow());
        Probe(log, Healthy(), times: 5);
        log.Observe(Report(("sql", HealthStatus.Unhealthy, "down")));

        Assert.Equal([(YankiLogEventIds.ReadinessNotReady, LogLevel.Warning)], _logger.Lines.Select(static l => (l.Id, l.Level)));
    }

    [Fact]
    public void The_application_log_gets_3857_exactly_when_a_3855_went_there_before_it()
    {
        // The node's own composition of the Application log's sink (YankiLogging.WriteToApplicationLog), with a sink that
        // keeps what the event log would get (at the lowest level the composition gives the event log); the node's other
        // sinks get everything.
        var applicationLog = new KeepSink();
        var everything = new KeepSink();
        Serilog.LoggerConfiguration configuration = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(everything);
        YankiLogging.WriteToApplicationLog(configuration.WriteTo, (sink, level) => sink.Sink(applicationLog, level));
        using Logger serilog = configuration.CreateLogger();
        using var factory = new SerilogLoggerFactory(serilog);
        var log = new ReadinessLog(factory.CreateLogger(typeof(ReadinessLog).FullName!), _time, _time.GetUtcNow());

        // A start that becomes ready inside its grace: nothing there.
        Probe(log, Report(("sessions", HealthStatus.Unhealthy, "not yet")), times: 20);
        Probe(log, Healthy(), times: 60);
        Assert.Empty(applicationLog.Events);

        // A lost check, with an exception (3858 stays in the JSON log), and its end: 3855, then 3857.
        _time.Advance(TimeSpan.FromMinutes(1));
        var thrown = new InvalidOperationException("refused");
        log.Observe(new HealthReport(
            new Dictionary<string, HealthReportEntry> { ["sql"] = new(HealthStatus.Unhealthy, thrown.Message, TimeSpan.Zero, thrown, null) },
            TimeSpan.Zero));
        Probe(log, Healthy(), times: 61);

        // A requested stop's drain: nothing there.
        Probe(log, Report(("drain", HealthStatus.Unhealthy, "draining")), times: 600);

        // The share monitor's lines: 4001 (after a 4000) is admitted by its id, its first check's 4003 is not.
        Microsoft.Extensions.Logging.ILogger share = factory.CreateLogger("Yanki.Files.FileShareMonitor");
        EventId atStart = YankiLogEventIds.FileShareAvailableAtStart;
        EventId again = YankiLogEventIds.FileShareAvailableAgain;
        share.Log(LogLevel.Information, atStart, "The file share is available.");
        share.Log(LogLevel.Information, again, "The file share is available again.");

        Assert.Equal(
            [
                (YankiLogEventIds.ReadinessNotReady, LogEventLevel.Warning),
                (YankiLogEventIds.ReadinessReady, LogEventLevel.Information),
                (YankiLogEventIds.FileShareAvailableAgain, LogEventLevel.Information),
            ],
            applicationLog.Events.Select(static e => (NodeEventIdProvider.NodeId(e) ?? 0, e.Level)));
        Assert.Equal(
            [
                YankiLogEventIds.ReadinessNotReadyExpected, YankiLogEventIds.ReadinessReadyUnwarned,
                YankiLogEventIds.ReadinessNotReady, YankiLogEventIds.ReadinessCheckThrew, YankiLogEventIds.ReadinessReady,
                YankiLogEventIds.ReadinessNotReadyExpected, YankiLogEventIds.FileShareAvailableAtStart, YankiLogEventIds.FileShareAvailableAgain,
            ],
            everything.Events.Select(static e => NodeEventIdProvider.NodeId(e) ?? 0));
    }

    private ReadinessLog AfterGrace() => new(_logger, _time, _time.GetUtcNow() - ReadinessLog.StartGrace);

    private void Probe(ReadinessLog log, HealthReport report, int times)
    {
        for (int i = 0; i < times; i++)
        {
            log.Observe(report);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    private static HealthReport Healthy() => Report(("sql", HealthStatus.Healthy, "ok"));

    private static HealthReport Report(params (string Name, HealthStatus Status, string Description)[] entries) =>
        new(entries.ToDictionary(static e => e.Name, static e => new HealthReportEntry(e.Status, e.Description, TimeSpan.Zero, null, null)), TimeSpan.Zero);

    private sealed class KeepSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class KeepLogger : ILogger
    {
        public List<(int Id, LogLevel Level, string Text, Exception? Exception)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((eventId.Id, logLevel, formatter(state, exception), exception));
    }
}
