using System.Diagnostics.Metrics;
using Yanki.Cluster.V1;
using Yanki.Core.Diagnostics;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Cluster;

/// <summary>Instruments of the <c>Yanki.Cluster</c> meter (names frozen in <see cref="YankiInstruments.Cluster"/>).</summary>
internal sealed class MeshMetrics
{
    private readonly UpDownCounter<long> _links;
    private readonly Counter<long> _framesSent;
    private readonly Counter<long> _framesReceived;
    private readonly Counter<long> _framesDropped;
    private readonly Counter<long> _linkEvents;
    private readonly Histogram<double> _clockSkew;
    private readonly Histogram<double> _roundTrip;

    public MeshMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Meter meter = meterFactory.Create(YankiInstruments.Meters.Cluster);
        _links = meter.CreateUpDownCounter<long>(YankiInstruments.Cluster.Links, "{link}", "Established peer links.");
        _framesSent = meter.CreateCounter<long>(YankiInstruments.Cluster.FramesSent, "{frame}", "Mesh frames written to peers.");
        _framesReceived = meter.CreateCounter<long>(YankiInstruments.Cluster.FramesReceived, "{frame}", "Mesh frames received from peers.");
        _framesDropped = meter.CreateCounter<long>(YankiInstruments.Cluster.FramesDropped, "{frame}", "Mesh frames dropped by peer queue backpressure.");
        _linkEvents = meter.CreateCounter<long>(YankiInstruments.Cluster.LinkEvents, "{event}", "Link events that trigger catch-up.");
        _clockSkew = meter.CreateHistogram<double>(YankiInstruments.Cluster.ClockSkew, "ms", "Measured clock skew to peers (absolute).");
        _roundTrip = meter.CreateHistogram<double>(YankiInstruments.Cluster.RoundTrip, "ms", "Mesh heartbeat round trip.");
    }

    public void LinkUp() => _links.Add(1);

    public void LinkDown() => _links.Add(-1);

    public void FrameSent(string kind) => _framesSent.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));

    public void FrameReceived(string kind) => _framesReceived.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));

    public void FrameDropped(string kind) => _framesDropped.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));

    public void LinkEvent(ClusterLinkEventKind kind)
    {
        string? trigger = TriggerTag(kind);
        if (trigger is not null)
        {
            _linkEvents.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Trigger, trigger));
        }
    }

    public void ClockSkew(double absoluteMs) => _clockSkew.Record(absoluteMs);

    public void RoundTrip(double ms) => _roundTrip.Record(ms);

    /// <summary>The <c>kind</c> tag of a frame (closed set); an M3 hint is tagged with its frame type, read from the payload.</summary>
    public static string KindTag(MeshFrame frame) => frame.BodyCase switch
    {
        MeshFrame.BodyOneofCase.Publish when frame.Publish.Kind is EventKind.UserHint or EventKind.ConversationHint =>
            HintKindTag(ChatFrames.HintTypeTag(frame.Publish.Payload.Span)),
        MeshFrame.BodyOneofCase.Publish => KindTag(frame.Publish.Kind),
        MeshFrame.BodyOneofCase.Presence => "presence",
        _ => "control",
    };

    /// <summary>The <c>kind</c> tag of an M3 hint frame type (the closed set of <see cref="YankiInstruments.Tags.Kind"/>).</summary>
    private static string HintKindTag(string typeTag) => typeTag switch
    {
        "ownReactionsUpdated" => "own_reactions_updated",
        "conversationUpdated" => "conversation_updated",
        "teamUpdated" => "team_updated",
        _ => "control",
    };

    /// <summary>
    /// The <c>kind</c> tag of an event this node publishes (the tag of its sent and dropped frames): an M3 hint by the
    /// frame type its encoded frame already knows, so nothing is read from the payload; any other event by its kind.
    /// </summary>
    public static string KindTag(ClusterEvent clusterEvent)
    {
        ArgumentNullException.ThrowIfNull(clusterEvent);
        return clusterEvent.Kind is EventKind.UserHint or EventKind.ConversationHint
            ? HintKindTag(clusterEvent.Frame.TypeTag)
            : KindTag(clusterEvent.Kind);
    }

    /// <summary>
    /// The <c>kind</c> tag of an event kind (closed set). The M3 hint kinds carry several frame types and are
    /// <c>control</c> here; <see cref="KindTag(MeshFrame)"/> and <see cref="KindTag(ClusterEvent)"/> tag them by frame type.
    /// </summary>
    public static string KindTag(EventKind kind) => kind switch
    {
        EventKind.MessageAppended => "message_appended",
        EventKind.MessageChanged => "message_changed",
        EventKind.MembershipChanged => "membership_changed",
        EventKind.ReadUpdated => "read_updated",
        EventKind.Typing => "typing",
        _ => "control",
    };

    private static string? TriggerTag(ClusterLinkEventKind kind) => kind switch
    {
        ClusterLinkEventKind.Established => "link_established",
        ClusterLinkEventKind.LostUncontrolled => "link_lost",
        ClusterLinkEventKind.Gap => "link_gap",
        ClusterLinkEventKind.Restored => "link_restored",
        ClusterLinkEventKind.Unreachable => "peer_unreachable",
        _ => null,
    };
}
