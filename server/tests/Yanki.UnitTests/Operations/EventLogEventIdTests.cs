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
    public void No_new_event_id_is_shared_by_two_different_events()
    {
        // Pairs that existed before M4's lab findings (M0-M2 code: the migration runner and the realtime log both number
        // from 1001, the session close and the delivery log share 1101, the identity sessions and the hub's inbound log
        // both number from 2101). Renumbering them changes log lines of those areas and is the lead's decision (the
        // m4-lab-findings report); the list keeps a new collision from joining them.
        int[] known = [1001, 1002, 1004, 1005, 1101, 2101, 2103, 2104, 2105];

        var shared = LoggerMessageIds()
            .GroupBy(static e => e.Id)
            .Where(static g => g.Select(static e => e.Method).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(static g => g.Key)
            .Where(id => !known.Contains(id))
            .Order()
            .ToList();

        Assert.Empty(shared);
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
