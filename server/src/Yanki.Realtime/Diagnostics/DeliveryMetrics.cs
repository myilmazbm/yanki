using System.Diagnostics;
using System.Diagnostics.Metrics;
using Yanki.Cluster.V1;
using Yanki.Core.Diagnostics;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;

namespace Yanki.Realtime.Diagnostics;

/// <summary>
/// Instruments of local delivery (<see cref="YankiInstruments.Delivery"/>), on the <c>Yanki.Realtime</c> meter.
/// Diagnostic only (docs/m2-plan.md section 6): no exit number is read from them. Every tag value comes from
/// the closed sets of <see cref="YankiInstruments.Tags"/>; counts are added once per event, never per recipient.
/// </summary>
public sealed class DeliveryMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly Counter<long> _encodes;
    private readonly Counter<long> _deliveries;
    private readonly Histogram<double> _fanOutDuration;
    private readonly Counter<long> _queueOverflows;
    private readonly Counter<long> _resyncRequired;
    private readonly Counter<long> _gapFills;
    private readonly Counter<long> _catchUpRuns;
    private readonly Counter<long> _catchUpMessages;
    private readonly Counter<long> _memberCacheLoads;
    private readonly Histogram<double> _memberLoadDuration;

    /// <summary>Creates the instruments from the host's meter factory.</summary>
    public DeliveryMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(YankiInstruments.Meters.Realtime);

        _encodes = _meter.CreateCounter<long>(YankiInstruments.Delivery.Encodes, "{encode}",
            "Event frames encoded (one per event and node when delivery is right).");
        _deliveries = _meter.CreateCounter<long>(YankiInstruments.Delivery.Deliveries, "{frame}",
            "Event frames queued to local connections.");
        _fanOutDuration = _meter.CreateHistogram<double>(YankiInstruments.Delivery.FanOutDuration, "ms",
            "From accepting an event (sink or bus) to the last local enqueue.");
        _queueOverflows = _meter.CreateCounter<long>(YankiInstruments.Delivery.QueueOverflows, "{overflow}",
            "Outbound queue overflows.");
        _resyncRequired = _meter.CreateCounter<long>(YankiInstruments.Delivery.ResyncRequired, "{frame}",
            "ResyncRequired frames sent by delivery.");
        _gapFills = _meter.CreateCounter<long>(YankiInstruments.Delivery.GapFills, "{fill}",
            "Sequencer gap fills from SQL (T2).");
        _catchUpRuns = _meter.CreateCounter<long>(YankiInstruments.Delivery.CatchUpRuns, "{run}",
            "Server-side catch-up runs (T3 i).");
        _catchUpMessages = _meter.CreateCounter<long>(YankiInstruments.Delivery.CatchUpMessages, "{message}",
            "Messages read by catch-up.");
        _memberCacheLoads = _meter.CreateCounter<long>(YankiInstruments.Delivery.MemberCacheLoads, "{reload}",
            "Member cache loads.");
        _memberLoadDuration = _meter.CreateHistogram<double>(YankiInstruments.Delivery.MemberLoadDuration, "ms",
            "One member cache load, the SQL read included.");
    }

    /// <summary>One event frame was encoded.</summary>
    public void Encoded(string kind) => _encodes.Add(1, Tag(YankiInstruments.Tags.Kind, kind));

    /// <summary><paramref name="count"/> local enqueues of one event.</summary>
    public void Delivered(string kind, string path, long count)
    {
        if (count > 0)
        {
            _deliveries.Add(count, Tag(YankiInstruments.Tags.Kind, kind), Tag(YankiInstruments.Tags.Path, path));
        }
    }

    /// <summary>The fan-out of one event finished; <paramref name="startTimestamp"/> is a <see cref="Stopwatch"/> timestamp.</summary>
    public void FanOutFinished(string kind, long startTimestamp) =>
        _fanOutDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, Tag(YankiInstruments.Tags.Kind, kind));

    /// <summary>An outbound queue overflowed (<c>conversation</c> or <c>full</c>).</summary>
    public void QueueOverflow(string scope) => _queueOverflows.Add(1, Tag(YankiInstruments.Tags.Scope, scope));

    /// <summary>
    /// <paramref name="count"/> <c>ResyncRequired</c> frames were queued for <paramref name="reason"/>, one of
    /// <see cref="YankiInstruments.ResyncReasons"/> (P14 a: every path that sends one counts it here, once per frame,
    /// never per message).
    /// </summary>
    public void Resync(string reason, long count = 1)
    {
        if (count > 0)
        {
            _resyncRequired.Add(count, Tag(YankiInstruments.Tags.Reason, reason));
        }
    }

    /// <summary>A gap fill finished.</summary>
    public void GapFill(bool ok) => _gapFills.Add(1, Tag(YankiInstruments.Tags.Result, ok ? Values.Ok : Values.Failed));

    /// <summary>A catch-up run started.</summary>
    public void CatchUpRun(string trigger) => _catchUpRuns.Add(1, Tag(YankiInstruments.Tags.Trigger, trigger));

    /// <summary>Catch-up read <paramref name="count"/> messages.</summary>
    public void CatchUpRead(long count)
    {
        if (count > 0)
        {
            _catchUpMessages.Add(count);
        }
    }

    /// <summary>A member cache load started.</summary>
    public void MemberCacheLoad(string trigger) => _memberCacheLoads.Add(1, Tag(YankiInstruments.Tags.Trigger, trigger));

    /// <summary>A member cache load took <paramref name="milliseconds"/>.</summary>
    public void MemberLoadFinished(string trigger, double milliseconds) =>
        _memberLoadDuration.Record(milliseconds, Tag(YankiInstruments.Tags.Trigger, trigger));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();

    private static KeyValuePair<string, object?> Tag(string key, string value) => new(key, value);

    /// <summary>The closed tag values delivery uses.</summary>
    internal static class Values
    {
        public const string MessageAppended = "message_appended";
        public const string MessageChanged = "message_changed";
        public const string MembershipChanged = "membership_changed";
        public const string ReadUpdated = "read_updated";
        public const string OwnReactionsUpdated = "own_reactions_updated";
        public const string ConversationUpdated = "conversation_updated";
        public const string TeamUpdated = "team_updated";
        public const string Typing = "typing";
        public const string Presence = "presence";
        public const string Control = "control";

        public const string Live = "live";
        public const string GapFill = "gap_fill";
        public const string CatchUp = "catch_up";
        public const string Replay = "replay";
        public const string Rebroadcast = "rebroadcast";

        public const string ScopeConversation = "conversation";
        public const string ScopeFull = "full";

        // ResyncRequired reasons (P14 a): the closed set of YankiInstruments.ResyncReasons, every value produced.
        public const string QueueOverflow = YankiInstruments.ResyncReasons.QueueOverflow;
        public const string ReplayPlan = YankiInstruments.ResyncReasons.ReplayPlan;
        public const string ReplayBuffer = YankiInstruments.ResyncReasons.ReplayBuffer;
        public const string ReplayAbandoned = YankiInstruments.ResyncReasons.ReplayAbandoned;
        public const string ReplayBudget = YankiInstruments.ResyncReasons.ReplayBudget;
        public const string Inbound = YankiInstruments.ResyncReasons.Inbound;
        public const string GapFillFailed = YankiInstruments.ResyncReasons.GapFillFailed;
        public const string GapTooLarge = YankiInstruments.ResyncReasons.GapTooLarge;
        public const string MemberLoadFailed = YankiInstruments.ResyncReasons.MemberLoadFailed;

        public const string Ok = "ok";
        public const string Failed = "failed";

        public const string Miss = "miss";
        public const string Expired = "expired";
        public const string MembersRev = "members_rev";
        public const string Hint = "hint";

        public static string Kind(EventKind kind) => kind switch
        {
            EventKind.MessageAppended => MessageAppended,
            EventKind.MessageChanged => MessageChanged,
            EventKind.MembershipChanged => MembershipChanged,
            EventKind.ReadUpdated => ReadUpdated,
            EventKind.Typing => Typing,
            _ => Control,
        };

        /// <summary>The <c>kind</c> tag of a hint frame from its <c>ServerFrames.TypeTag</c>.</summary>
        public static string HintKind(string typeTag) => typeTag switch
        {
            "ownReactionsUpdated" => OwnReactionsUpdated,
            "conversationUpdated" => ConversationUpdated,
            "teamUpdated" => TeamUpdated,
            _ => Control,
        };

        public static string Path(DeliveryPath path) => path switch
        {
            DeliveryPath.GapFill => GapFill,
            DeliveryPath.CatchUp => CatchUp,
            DeliveryPath.Replay => Replay,
            DeliveryPath.Rebroadcast => Rebroadcast,
            _ => Live,
        };

        public static string Trigger(ClusterLinkEventKind kind) => kind switch
        {
            ClusterLinkEventKind.Established => "link_established",
            ClusterLinkEventKind.LostUncontrolled => "link_lost",
            ClusterLinkEventKind.Gap => "link_gap",
            ClusterLinkEventKind.Restored => "link_restored",
            _ => "peer_unreachable",
        };
    }
}
