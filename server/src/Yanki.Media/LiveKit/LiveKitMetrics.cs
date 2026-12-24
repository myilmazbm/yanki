using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;
using Yanki.Media.Nodes;

namespace Yanki.Media.LiveKit;

/// <summary>
/// The LiveKit integration's instruments, on the media module's meter (<c>Yanki.Media</c>, shared with the signalling
/// proxy). Every tag comes from a closed set: <c>method</c> (<see cref="LiveKitRoomService"/>'s method names),
/// <c>result</c>, <c>event</c> and <c>reason</c> below. No node name, room, identity or address is ever a tag.
/// </summary>
public sealed class LiveKitMetrics : IDisposable
{
    /// <summary>The media module's meter name (the proxy's too).</summary>
    public const string MeterName = Core.Diagnostics.YankiInstruments.Meters.Media;

    /// <summary>Observable gauge, <c>{node}</c>: configured media nodes healthy now (this node's probe). No measurement while none is configured: calls are off, which is not an outage.</summary>
    public const string NodesHealthy = "yanki.media.nodes.healthy";

    /// <summary>Counter, <c>{call}</c>: room service calls by <c>method</c> and <c>result</c> (<c>ok</c>, <c>not_found</c>, <c>unreachable</c>, <c>key_refused</c>, <c>key_missing</c>, <c>server_error</c>, <c>not_livekit</c>, <c>failed</c>).</summary>
    public const string RoomServiceCalls = "yanki.media.room_service.calls";

    /// <summary>Counter, <c>{event}</c>: verified webhook events taken, by <c>event</c>.</summary>
    public const string WebhookEvents = "yanki.media.webhook.events";

    /// <summary>Counter, <c>{request}</c>: webhook requests refused or not taken, by <c>reason</c>.</summary>
    public const string WebhookRefused = "yanki.media.webhook.refused";

    /// <summary>Counter, <c>{event}</c>: webhook events seen before (same event id), answered 200 and dropped.</summary>
    public const string WebhookDuplicates = "yanki.media.webhook.duplicates";

    /// <summary>Counter, <c>{call}</c>: room placements by <c>result</c> (<c>placed</c>, <c>moved</c>, <c>none</c>).</summary>
    public const string Placements = "yanki.media.placements";

    private const string MethodTag = "method";
    private const string EventTag = "event";

    private readonly Meter _meter;
    private readonly Counter<long> _calls;
    private readonly Counter<long> _events;
    private readonly Counter<long> _refused;
    private readonly Counter<long> _duplicates;
    private readonly Counter<long> _placements;

    /// <summary>Creates the instruments; the gauge reads <paramref name="registry"/>.</summary>
    public LiveKitMetrics(IMeterFactory meterFactory, MediaNodeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(registry);
        _meter = meterFactory.Create(MeterName);
        _meter.CreateObservableGauge(NodesHealthy, () => HealthyNodes(registry), "{node}", "Configured media nodes this node's probe finds healthy.");
        _calls = _meter.CreateCounter<long>(RoomServiceCalls, "{call}", "Room service calls to media nodes, by method and result.");
        _events = _meter.CreateCounter<long>(WebhookEvents, "{event}", "Verified media webhook events taken, by event.");
        _refused = _meter.CreateCounter<long>(WebhookRefused, "{request}", "Media webhook requests refused or not taken, by reason.");
        _duplicates = _meter.CreateCounter<long>(WebhookDuplicates, "{event}", "Media webhook events seen before and dropped.");
        _placements = _meter.CreateCounter<long>(Placements, "{call}", "Call room placements, by result.");
    }

    /// <summary>One room service call ended.</summary>
    public void Call(string method, string result) =>
        _calls.Add(1, new KeyValuePair<string, object?>(MethodTag, method), new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));

    /// <summary>A verified event was taken.</summary>
    public void Event(string eventName) => _events.Add(1, new KeyValuePair<string, object?>(EventTag, eventName));

    /// <summary>A webhook request was refused or not taken.</summary>
    public void Refused(string reason) => _refused.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Reason, reason));

    /// <summary>A webhook event was a repeat.</summary>
    public void Duplicate() => _duplicates.Add(1);

    /// <summary>A placement ended.</summary>
    public void Placement(string result) => _placements.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();

    private static Measurement<int>[] HealthyNodes(MediaNodeRegistry registry) =>
        registry.AnyConfigured ? [new Measurement<int>(registry.HealthyNames().Count)] : [];

    /// <summary>A node failure's name in logs, tags and <c>doctor</c>.</summary>
    public static string Name(MediaNodeFailure failure) => failure switch
    {
        MediaNodeFailure.Unreachable => "unreachable",
        MediaNodeFailure.KeyRefused => "key_refused",
        MediaNodeFailure.KeyMissing => "key_missing",
        MediaNodeFailure.ServerError => "server_error",
        MediaNodeFailure.NotLiveKit => "not_livekit",
        _ => "failed",
    };
}
