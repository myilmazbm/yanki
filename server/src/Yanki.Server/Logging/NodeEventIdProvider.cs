using Serilog.Events;
using Serilog.Sinks.EventLog;

namespace Yanki.Server.Logging;

/// <summary>
/// The event id the Windows Application log gets for a node's log event (M4, m4-lab-findings (d)). The sink's default
/// derives the id from a hash of the message template, so the node's documented ids never appeared there (3851 was
/// 62525 in the laboratory). With this provider:
/// <list type="bullet">
/// <item>an event of the node's own code (category <c>Yanki…</c>) that carries an id in 1–<see cref="LastNodeId"/> gets
/// that id: the numbers <c>docs/operations.md</c> lists can be used in a monitoring rule;</item>
/// <item>every other event (a framework or library event, whose small ids overlap between libraries, or a node event
/// without an id) gets an id derived from its message template in <see cref="FirstOtherId"/>–65535: stable for the
/// same text, and never equal to a node id.</item>
/// </list>
/// The Windows event log holds ids 0–65535; node ids are below 5000 today, and the event id ranges of
/// <see cref="Core.Diagnostics.YankiLogEventIds"/> stay far below <see cref="FirstOtherId"/> (a test keeps every
/// <c>LoggerMessage</c> of the node's assemblies within 1–<see cref="LastNodeId"/>).
/// </summary>
internal sealed class NodeEventIdProvider : IEventIdProvider
{
    /// <summary>The highest id a node event may carry and keep in the Application log.</summary>
    public const int LastNodeId = 49_999;

    /// <summary>The first id of the range for every event that is not a node event with an id.</summary>
    public const int FirstOtherId = 50_000;

    /// <summary>The property Microsoft.Extensions.Logging's event id arrives in (a structure with <c>Id</c> and <c>Name</c>).</summary>
    private const string EventIdProperty = "EventId";

    /// <summary>The property holding the logger category.</summary>
    private const string SourceContextProperty = "SourceContext";

    /// <inheritdoc />
    public ushort ComputeEventId(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (NodeId(logEvent) is int id)
        {
            return (ushort)id;
        }

        return (ushort)(FirstOtherId + (Fnv1a(logEvent.MessageTemplate.Text) % (65_536u - FirstOtherId)));
    }

    /// <summary>The node's own event id of <paramref name="logEvent"/>, or null when it is not a node event with an id.</summary>
    internal static int? NodeId(LogEvent logEvent)
    {
        if (!logEvent.Properties.TryGetValue(SourceContextProperty, out LogEventPropertyValue? context) ||
            context is not ScalarValue { Value: string category } ||
            !category.StartsWith("Yanki", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!logEvent.Properties.TryGetValue(EventIdProperty, out LogEventPropertyValue? value) || value is not StructureValue structure)
        {
            return null;
        }

        foreach (LogEventProperty property in structure.Properties)
        {
            if (property.Name == "Id" && property.Value is ScalarValue { Value: int id } && id is >= 1 and <= LastNodeId)
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>32-bit FNV-1a of the template's UTF-16 code units: stable across processes, unlike string.GetHashCode.</summary>
    private static uint Fnv1a(string text)
    {
        uint hash = 2_166_136_261;
        foreach (char c in text)
        {
            hash = unchecked((hash ^ c) * 16_777_619);
        }

        return hash;
    }
}
