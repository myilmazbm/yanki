using System.Diagnostics.Metrics;
using Yanki.Push.Sender;

namespace Yanki.Push;

/// <summary>
/// The instruments of push, on the meter <see cref="MeterName"/>. Tags come from closed sets only (the kind, the
/// outcome): never an address, a host, a person or a conversation.
/// </summary>
public sealed class PushMetrics : IDisposable
{
    /// <summary>The meter's name (m5-integration adds it to the shared list of instruments).</summary>
    public const string MeterName = Core.Diagnostics.YankiInstruments.Meters.Push;

    /// <summary><c>yanki.push.attempts</c>: one per request handed to the transport, or dropped before it, by outcome.</summary>
    public const string AttemptsName = "yanki.push.attempts";

    /// <summary><c>yanki.push.delay</c> (ms): from the message's write (its id's time) or the call's transition to the request leaving.</summary>
    public const string DelayName = "yanki.push.delay";

    /// <summary><c>yanki.push.rule.candidates</c>: recipients the rule considered, by decision.</summary>
    public const string DecisionsName = "yanki.push.rule.decisions";

    private readonly Meter _meter;
    private readonly Counter<long> _attempts;
    private readonly Histogram<double> _delay;
    private readonly Counter<long> _decisions;

    /// <summary>Creates the instruments.</summary>
    public PushMetrics(IMeterFactory? meterFactory = null)
    {
        _meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _attempts = _meter.CreateCounter<long>(AttemptsName, description: "Push requests by kind and outcome.");
        _delay = _meter.CreateHistogram<double>(DelayName, unit: "ms", description: "From the write (or the call's transition) to the push request leaving.");
        _decisions = _meter.CreateCounter<long>(DecisionsName, description: "Push rule decisions per device by kind and decision.");
    }

    /// <summary>The outcomes of <see cref="AttemptsName"/>.</summary>
    public static class Outcomes
    {
        public const string Accepted = "accepted";
        public const string Gone = "gone";
        public const string Retry = "retry";
        public const string RetryExhausted = "retry_exhausted";
        public const string Rejected = "rejected";
        public const string Refused = "refused";
        public const string Expired = "expired";
        public const string Overflow = "overflow";
        public const string NotOperable = "not_operable";
        public const string BadSubscription = "bad_subscription";
        public const string NotRinging = "not_ringing";
    }

    /// <summary>The decisions of <see cref="DecisionsName"/>.</summary>
    public static class Decisions
    {
        public const string Now = "now";
        public const string Delayed = "delayed";
        public const string Connected = "connected";
        public const string ReadMeanwhile = "read_meanwhile";
        public const string SessionEnded = "session_ended";

        /// <summary>Counts messages, not devices: one the late read found after the eager read had passed it.</summary>
        public const string Late = "late";
    }

    internal void Attempt(PushPayloadKind kind, string outcome) =>
        _attempts.Add(1, new KeyValuePair<string, object?>("kind", WebPushPayload.KindName(kind)), new KeyValuePair<string, object?>("outcome", outcome));

    internal void Delay(PushPayloadKind kind, double milliseconds) =>
        _delay.Record(milliseconds, new KeyValuePair<string, object?>("kind", WebPushPayload.KindName(kind)));

    internal void Decision(PushPayloadKind kind, string decision) =>
        _decisions.Add(1, new KeyValuePair<string, object?>("kind", WebPushPayload.KindName(kind)), new KeyValuePair<string, object?>("decision", decision));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();
}
