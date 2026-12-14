using System.Reflection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Sinks.EventLog;
using Yanki.Server.Logging;

namespace Yanki.UnitTests.Operations;

/// <summary>
/// M4 (m4-lab-findings (d)): the Windows Application log carries the node's own event ids. The test stays at the sink's
/// seam (<see cref="IEventIdProvider"/>): events go through the same Microsoft.Extensions.Logging to Serilog bridge as on
/// the node, into a sink that only keeps them; nothing is written to a real event log.
/// </summary>
public sealed partial class EventLogEventIdTests
{
    [Fact]
    public void A_node_event_keeps_its_own_id_and_every_other_event_gets_one_above_the_node_range()
    {
        var provider = new NodeEventIdProvider();
        LogEvent failed = Capture("Yanki.Server.Diagnostics.Metrics.HostExitMonitor", static l => LogNodeEvent(l, "FaultDrillService", 4));
        LogEvent framework = Capture("Microsoft.Extensions.Hosting.Internal.Host", static l => LogFrameworkEvent(l));
        LogEvent withoutId = Capture("yanki", static l => l.LogWarning("Serving the web application from {WebRoot}.", "web"));

        Assert.Equal(3851, provider.ComputeEventId(failed));
        Assert.InRange(provider.ComputeEventId(framework), NodeEventIdProvider.FirstOtherId, ushort.MaxValue);
        Assert.InRange(provider.ComputeEventId(withoutId), NodeEventIdProvider.FirstOtherId, ushort.MaxValue);

        // The same text gets the same id in every process (an operator can still filter one framework line).
        Assert.Equal(provider.ComputeEventId(framework), provider.ComputeEventId(Capture("Microsoft.Other", static l => LogFrameworkEvent(l))));
    }

    [Fact]
    public void Every_logged_event_id_of_the_node_fits_the_node_range()
    {
        var outOfRange = new List<string>();
        foreach ((string method, int id) in LoggerMessageIds())
        {
            if (id is < 1 or > NodeEventIdProvider.LastNodeId)
            {
                outOfRange.Add($"{method}: {id}");
            }
        }

        Assert.Empty(outOfRange);
    }

    [Fact]
    public void No_event_id_is_shared_by_two_different_events()
    {
        // An operator's monitoring rule names one id (docs/operations.md 12.5), so one id is one event across the node.
        // M4 (m4-event-ids) moved the M0-M2 pairs: the migration runner 1001-1005 to 1094-1098, the session close's
        // connection line 1101 to 1109, the hub's inbound lines 2101 and 2103-2105 to 3401-3404.
        var shared = LoggerMessageIds()
            .GroupBy(static e => e.Id)
            .Where(static g => g.Select(static e => e.Method).Distinct(StringComparer.Ordinal).Count() > 1)
            .OrderBy(static g => g.Key)
            .Select(static g => $"{g.Key}: {string.Join(", ", g.Select(static e => e.Method).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}")
            .ToList();

        Assert.True(shared.Count == 0, $"Event ids shared by different events: {string.Join("; ", shared)}");
    }

    [Fact]
    public void Every_M5_event_id_is_in_the_range_of_the_package_that_logs_it()
    {
        // The lead's P6 ranges (YankiLogEventIds): an id of 5000-5799 is logged only by the code of the range's package, so
        // the ranges do not overlap and an operator reads the area from the number (m5-integration).
        (int First, string[] Owners)[] ranges =
        [
            (Yanki.Core.Diagnostics.YankiLogEventIds.CallsFirst, ["Yanki.Data.Calls.", "Yanki.Realtime.Hub.Delivery.Call", "Yanki.Realtime.Hub.Inbound.Call", "Yanki.Server.Endpoints.Calls."]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.CallJobsFirst, ["Yanki.Server.CallJobs."]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.MeetingsFirst, ["Yanki.Server.Endpoints.Meetings."]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.LiveKitFirst, ["Yanki.Media.LiveKit.", "Yanki.Media.Nodes.", "Yanki.Media.Rooms.", "Yanki.Media.Webhook.", "Yanki.Server.Endpoints.Media."]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.MediaProxyFirst, ["Yanki.Media.Proxy."]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.PushFirst, ["Yanki.Push.Rule.", "Yanki.Push.Sender.", "Yanki.Push.Keys.", "Yanki.Push.Notification.", "Yanki.Push.Push", "Yanki.Server.Endpoints.Push."]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.PushRelayFirst, ["Yanki.Push.Relay.", "Yanki.Realtime.Cluster.PushRelay", "Yanki.Server.Hosting.PushRelay", "Yanki.Server.Diagnostics.PushRelay"]),
            (Yanki.Core.Diagnostics.YankiLogEventIds.AdminMediaFirst, ["Yanki.Server.Endpoints.Admin."]),
        ];

        var misplaced = new List<string>();
        foreach ((string method, int id) in LoggerMessageIds())
        {
            if (id is < 5000 or >= 5800)
            {
                continue;
            }

            (int First, string[] Owners) range = ranges.Single(r => id >= r.First && id < r.First + Yanki.Core.Diagnostics.YankiLogEventIds.RangeSize);
            if (!range.Owners.Any(owner => method.StartsWith(owner, StringComparison.Ordinal)))
            {
                misplaced.Add($"{method}: {id}");
            }
        }

        Assert.True(misplaced.Count == 0, $"M5 event ids outside their package's range: {string.Join("; ", misplaced)}");
    }

    /// <summary>Every <c>[LoggerMessage]</c> method with an explicit id in the node's assemblies.</summary>
    private static List<(string Method, int Id)> LoggerMessageIds()
    {
        var assemblies = new Dictionary<string, Assembly>(StringComparer.Ordinal);
        var pending = new Stack<Assembly>([typeof(NodeEventIdProvider).Assembly]);
        while (pending.TryPop(out Assembly? assembly))
        {
            if (!assemblies.TryAdd(assembly.GetName().Name!, assembly))
            {
                continue;
            }

            foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name!.StartsWith("Yanki", StringComparison.Ordinal) && !assemblies.ContainsKey(reference.Name))
                {
                    pending.Push(Assembly.Load(reference));
                }
            }
        }

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var ids = new List<(string, int)>();
        foreach (Assembly assembly in assemblies.Values)
        {
            foreach (Type type in assembly.GetTypes())
            {
                foreach (MethodInfo method in type.GetMethods(all))
                {
                    if (method.GetCustomAttribute<LoggerMessageAttribute>() is { EventId: not -1 } attribute)
                    {
                        ids.Add(($"{type.FullName}.{method.Name}", attribute.EventId));
                    }
                }
            }
        }

        Assert.NotEmpty(ids);
        return ids;
    }

    private static LogEvent Capture(string category, Action<Microsoft.Extensions.Logging.ILogger> log)
    {
        var sink = new KeepSink();
        using Logger serilog = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        using var factory = new SerilogLoggerFactory(serilog);
        log(factory.CreateLogger(category));
        return Assert.Single(sink.Events);
    }

    // The node's own line, with its real id and text (HostExitMonitor.LogServiceFailed).
    [LoggerMessage(EventId = 3851, Level = LogLevel.Critical,
        Message = "The host stops because {Service} failed; the process ends with exit code {ExitCode} so that the service manager restarts it.")]
    private static partial void LogNodeEvent(Microsoft.Extensions.Logging.ILogger logger, string service, int exitCode);

    // A framework line with a small id of its own (the generic host numbers its events from 1).
    [LoggerMessage(EventId = 11, Level = LogLevel.Error, Message = "Hosting failed to start")]
    private static partial void LogFrameworkEvent(Microsoft.Extensions.Logging.ILogger logger);

    private sealed class KeepSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
