using System.Diagnostics;
using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;
using Yanki.Protocol.V1;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The inbound pipeline's instruments (<see cref="YankiInstruments.Inbound"/>), on the
/// <see cref="YankiInstruments.Meters.Realtime"/> meter. Diagnostic only; tag values come from closed sets.
/// </summary>
internal sealed class InboundMetrics : IDisposable
{
    private readonly Meter _meter;
    private readonly Counter<long> _requests;
    private readonly Histogram<double> _requestDuration;
    private readonly Counter<long> _rateLimited;
    private readonly Counter<long> _replayFrames;
    private readonly Histogram<double> _replayDuration;
    private readonly Histogram<long> _replayRoundTrips;
    private readonly Histogram<double> _concurrencyWait;
    private readonly Histogram<double> _catchUpWait;
    private readonly Histogram<int> _catchUpInFlight;
    private readonly Histogram<int> _catchUpQueued;
    private readonly Counter<long> _catchUpRejected;

    public InboundMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(YankiInstruments.Meters.Realtime);
        _requests = _meter.CreateCounter<long>(YankiInstruments.Inbound.Requests, "{request}", "Requests answered, by client frame type and reply code.");
        _requestDuration = _meter.CreateHistogram<double>(YankiInstruments.Inbound.RequestDuration, "ms", "From reading a request off the socket to queueing its reply.");
        _rateLimited = _meter.CreateCounter<long>(YankiInstruments.Inbound.RateLimited, "{request}", "RATE_LIMITED replies, by budget.");
        _replayFrames = _meter.CreateCounter<long>(YankiInstruments.Inbound.ReplayFrames, "{frame}", "Replay frames sent, by kind.");
        _replayDuration = _meter.CreateHistogram<double>(YankiInstruments.Inbound.ReplayDuration, "ms", "From Welcome to ReplayComplete.");
        _replayRoundTrips = _meter.CreateHistogram<long>(YankiInstruments.Inbound.ReplayRoundTrips, "{roundtrip}", "Replay SQL round trips from Welcome to ReplayComplete.");
        _concurrencyWait = _meter.CreateHistogram<double>(YankiInstruments.Inbound.ConcurrencyWait, "ms", "Time a Hello waited for the node's concurrency limit.");
        _catchUpWait = _meter.CreateHistogram<double>(YankiInstruments.Inbound.CatchUpWait, "ms", "Time an admitted catch-up read waited for the node's catch-up admission, by kind.");
        _catchUpInFlight = _meter.CreateHistogram<int>(YankiInstruments.Inbound.CatchUpInFlight, "{read}", "Catch-up reads running when one is admitted, itself included.");
        _catchUpQueued = _meter.CreateHistogram<int>(YankiInstruments.Inbound.CatchUpQueued, "{read}", "Catch-up reads waiting when one starts to wait, itself included.");
        _catchUpRejected = _meter.CreateCounter<long>(YankiInstruments.Inbound.CatchUpRejected, "{request}", "HTTP catch-up reads answered 429 because the admission's queue was full or the user had 16 waiting or running, by kind.");
    }

    /// <summary>The <c>kind</c> tag value of a catch-up read (a closed set).</summary>
    internal static string KindTag(CatchUpKind kind) => kind switch
    {
        CatchUpKind.Resume => "resume",
        CatchUpKind.Sync => "sync",
        CatchUpKind.Changes => "changes",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public void CatchUpAdmitted(CatchUpKind kind, TimeSpan wait, int inFlight)
    {
        _catchUpWait.Record(wait.TotalMilliseconds, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, KindTag(kind)));
        _catchUpInFlight.Record(inFlight);
    }

    public void CatchUpQueued(int queued) => _catchUpQueued.Record(queued);

    public void CatchUpRejected(CatchUpKind kind) =>
        _catchUpRejected.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, KindTag(kind)));

    public void RequestAnswered(string type, ErrorCode? code, long receivedTimestamp)
    {
        var typeTag = new KeyValuePair<string, object?>(YankiInstruments.Tags.Type, type);
        _requests.Add(1, typeTag, new KeyValuePair<string, object?>(YankiInstruments.Tags.Code, code is { } c ? c.ToString() : "ok"));
        _requestDuration.Record(Stopwatch.GetElapsedTime(receivedTimestamp).TotalMilliseconds, typeTag);
    }

    public void RateLimited(string budget) =>
        _rateLimited.Add(1, new KeyValuePair<string, object?>(YankiInstruments.Tags.Budget, budget));

    public void ReplayFrames(string kind, int count)
    {
        if (count > 0)
        {
            _replayFrames.Add(count, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind));
        }
    }

    public void ReplayFinished(TimeSpan duration, int roundTrips)
    {
        _replayDuration.Record(duration.TotalMilliseconds);
        _replayRoundTrips.Record(roundTrips);
    }

    public void ConcurrencyWaited(TimeSpan wait) => _concurrencyWait.Record(wait.TotalMilliseconds);

    public void Dispose() => _meter.Dispose();
}
