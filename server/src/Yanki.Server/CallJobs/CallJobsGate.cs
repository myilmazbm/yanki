using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (m5-integration-merge): whether this node's call chains run. With a media node configured
/// (<c>Yanki:Media:Nodes</c>, read at start like every <c>Yanki:Media</c> setting) they always run. Without one calls answer
/// 503 and cannot start here, so the chains rest: no pass, no claim and no row in <c>jobs</c>; once every
/// <see cref="CheckInterval"/> the node asks SQL whether a call is still ringing or live (one seek of
/// <c>IX_calls_state</c> for one call). While one is (a call left from before the configuration changed, or one another
/// node placed), the chains run as with a media node: a ringing call rings out at its deadline and a call never placed
/// ends as failed after a minute; at the next check after its end they rest again. Not covered (open, for the lead): a
/// live call on a media node no longer configured is not listed by the reconciliation and its webhook is refused, so it
/// ends only when its seats leave or their sessions end, and the chains run until then. Both chains of a node share one
/// gate, so the node asks once per interval.
/// </summary>
internal sealed class CallJobsGate : IDisposable
{
    /// <summary>How often a resting node looks again for a ringing or live call.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly ICallStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _check = new(1, 1);
    private DateTimeOffset _nextCheck = DateTimeOffset.MinValue;
    private bool? _callsLive;

    /// <summary>Creates the gate of this node.</summary>
    public CallJobsGate(IOptions<MediaOptions> media, ICallStore store, TimeProvider time, ILogger<CallJobsGate> logger)
    {
        ArgumentNullException.ThrowIfNull(media);
        MediaConfigured = media.Value.Nodes is { Length: > 0 };
        _store = store;
        _time = time;
        _logger = logger;
    }

    /// <summary>Whether a media node is configured on this node (then the chains never rest).</summary>
    public bool MediaConfigured { get; }

    /// <summary>
    /// Whether the chains run now. Without a media node the answer is the last check's, renewed when
    /// <see cref="CheckInterval"/> has passed since it.
    /// </summary>
    public async ValueTask<bool> ShouldRunAsync(CancellationToken cancellationToken)
    {
        if (MediaConfigured)
        {
            return true;
        }

        await _check.WaitAsync(cancellationToken);
        try
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (_callsLive is { } known && now < _nextCheck)
            {
                return known;
            }

            IReadOnlyList<LiveCallRead> live = await _store.ReadLiveCallsAsync(null, 1, now.UtcDateTime, cancellationToken);
            bool callsLive = live.Count > 0;
            _nextCheck = now + CheckInterval;
            if (callsLive != _callsLive)
            {
                if (callsLive)
                {
                    CallJobsLog.RunningForLiveCalls(_logger);
                }
                else
                {
                    int checkSeconds = (int)CheckInterval.TotalSeconds;
                    CallJobsLog.Resting(_logger, checkSeconds);
                }
            }

            _callsLive = callsLive;
            return callsLive;
        }
        finally
        {
            _check.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _check.Dispose();
}
