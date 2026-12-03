using System.Collections.Concurrent;
using System.Diagnostics;

namespace Yanki.WsLoad;

/// <summary>
/// The phases of the <c>rev</c> traffic scenario (docs/m3-plan.md §6 "Sıcak yol"), by the intended time of a send or
/// change: the sustained reactions and edits on the hot channel, the reaction burst (every member reacts to one message
/// within the burst window) and the reconnect wave while the rev traffic goes on. Each phase is reported and judged on
/// its own; a phase with a failed check fails the run.
/// </summary>
internal static class RevPhase
{
    public const int Sustained = 0;
    public const int Burst = 1;
    public const int Wave = 2;
    public const int Count = 3;

    public static readonly string[] Names = ["sustained", "burst", "wave"];

    /// <summary>How long after its start the burst phase lasts beyond the burst window (its changes' deliveries settle).</summary>
    public static readonly TimeSpan BurstTail = TimeSpan.FromSeconds(20);

    /// <summary>How long the wave phase lasts from the wave (reconnects, replays and the recovery /sync and fills).</summary>
    public static readonly TimeSpan WaveSpan = TimeSpan.FromSeconds(60);
}

/// <summary>A change (edit or reaction) of this run: when it was intended, and its deliveries that came before its ack.</summary>
internal sealed class ChangeRecord
{
    private readonly Lock _gate = new();
    private List<long>? _early;
    private long _intended;

    public long Arrivals;

    /// <summary>Delivery latency of every recipient once the intended time is known; arrivals before it wait in a list.</summary>
    public void Arrive(long now, RevMetrics metrics, RunMetrics run)
    {
        Interlocked.Increment(ref Arrivals);
        long intended;
        lock (_gate)
        {
            intended = _intended;
            if (intended == 0)
            {
                (_early ??= []).Add(now);
                return;
            }
        }

        metrics.RecordDelivery(intended, now - intended, run);
    }

    /// <summary>Sets the intended time from the ack; false when it was already set (a repeat that changed nothing).</summary>
    public bool SetIntended(long intended, RevMetrics metrics, RunMetrics run)
    {
        List<long>? early;
        lock (_gate)
        {
            if (_intended != 0)
            {
                return false;
            }

            _intended = intended;
            early = _early;
            _early = null;
        }

        foreach (long at in early ?? [])
        {
            metrics.RecordDelivery(intended, at - intended, run);
        }

        return true;
    }
}

/// <summary>Counters and histograms of the rev scenario.</summary>
internal sealed class RevMetrics
{
    private long _burstFrom = long.MaxValue;
    private long _burstTo = long.MaxValue;
    private long _waveFrom = long.MaxValue;
    private long _waveTo = long.MaxValue;

    /// <summary>Per phase, the ack latency of each stream (index <see cref="StreamKind"/>).</summary>
    public Histogram[][] Ack { get; } = [.. Enumerable.Range(0, RevPhase.Count).Select(_ => Enumerable.Range(0, 4).Select(_ => new Histogram()).ToArray())];

    /// <summary>Per phase, the live delivery of the fan-out channel's messages (every recipient).</summary>
    public Histogram[] FanoutLive { get; } = [.. Enumerable.Range(0, RevPhase.Count).Select(_ => new Histogram())];

    /// <summary>Per phase, the chat stream's live deliveries.</summary>
    public Histogram[] ChatLive { get; } = [.. Enumerable.Range(0, RevPhase.Count).Select(_ => new Histogram())];

    /// <summary>Per phase, a change's delivery (intended time to the MessageChanged at each recipient, any path).</summary>
    public Histogram[] ChangeDelivery { get; } = [.. Enumerable.Range(0, RevPhase.Count).Select(_ => new Histogram())];

    /// <summary>
    /// Per phase, the generator's own scheduling lag (actual write - intended moment) of every send and change intended
    /// in it. Send→ack counts from the intended moment, so a phase in which the generator itself runs late (the reconnect
    /// wave: thousands of reconnects on its own processors) shows it here, next to the phase's ack percentiles (reported,
    /// not judged; m3-reconnect).
    /// </summary>
    public Histogram[] SchedulerLag { get; } = [.. Enumerable.Range(0, RevPhase.Count).Select(_ => new Histogram())];

    /// <summary>
    /// Per phase and stream (fan-out and chat sends only), send→ack counted from the moment the generator's write loop
    /// took the frame instead of the intended moment: what the node and the wire took, without the generator's own lag
    /// (reported, not judged; the judged ack stays the one from the intended moment).
    /// </summary>
    public Histogram[][] AckFromWrite { get; } = [.. Enumerable.Range(0, RevPhase.Count).Select(_ => new[] { new Histogram(), new Histogram() })];

    /// <summary>Per phase, sends acked (fan-out and chat) and changes acked, for the phase's rates.</summary>
    public long[] SendsAcked { get; } = new long[RevPhase.Count];

    public long[] ChangesAcked { get; } = new long[RevPhase.Count];

    /// <summary>Per phase, the <c>ResyncRequired</c>s received (by arrival time).</summary>
    public long[] Resyncs { get; } = new long[RevPhase.Count];

    /// <summary>
    /// WS <c>RATE_LIMITED</c> answers to a send or change whose intended moment lies in the burst phase, by stream kind
    /// (index <see cref="StreamKind"/>). The burst exceeds the channel's delivery budget by construction (docs/m3-plan.md
    /// P20 (hi) decision 1): these are counted and reported, not judged. They are also in <see cref="RunMetrics.WsRateLimited"/>.
    /// </summary>
    public long[] BurstRateLimited { get; } = new long[4];

    /// <summary>Changes acked with a new rev, by (message id, rev).</summary>
    public ConcurrentDictionary<(Guid Message, long Rev), ChangeRecord> Changes { get; } = new();

    /// <summary>Acks that carried a rev already registered (an idempotent repeat that changed nothing).</summary>
    public long RepeatAcks;

    /// <summary>MessageChanged frames received (any message, any path) and those of this run's changes.</summary>
    public long ChangeFrames;

    /// <summary><c>/changes</c> pages read after a reconnect or a <c>ResyncRequired</c>, their errors and their changes.</summary>
    public long ChangesRequests;

    public long ChangesErrors;

    public long ChangesMessages;

    public Histogram ChangesHttp { get; } = new();

    /// <summary>Burst members scheduled and the message they reacted to.</summary>
    public long BurstScheduled;

    public Guid BurstMessage;

    public long BurstFromTicks => Interlocked.Read(ref _burstFrom);

    public long BurstToTicks => Interlocked.Read(ref _burstTo);

    public long WaveFromTicks => Interlocked.Read(ref _waveFrom);

    public long WaveToTicks => Interlocked.Read(ref _waveTo);

    public void SetBurst(long from, long to)
    {
        Interlocked.Exchange(ref _burstFrom, from);
        Interlocked.Exchange(ref _burstTo, to);
    }

    public void SetWave(long from, long to)
    {
        Interlocked.Exchange(ref _waveFrom, from);
        Interlocked.Exchange(ref _waveTo, to);
    }

    public int PhaseOf(long ticks) =>
        ticks >= BurstFromTicks && ticks < BurstToTicks ? RevPhase.Burst
        : ticks >= WaveFromTicks && ticks < WaveToTicks ? RevPhase.Wave
        : RevPhase.Sustained;

    /// <summary>
    /// Whether a WS error answer is a refusal of the burst phase, counted and not judged (docs/m3-plan.md P20 (hi)
    /// decision 1): a <c>RATE_LIMITED</c> that the generator matched to its own request (<paramref name="matched"/>: the
    /// rid was pending) whose intended moment lies in <c>[burst, burst end)</c>. Anything else stays a failure.
    /// </summary>
    public bool IsBurstRefusal(bool matched, string code, long intended) =>
        matched && code == "ERROR_CODE_RATE_LIMITED" && PhaseOf(intended) == RevPhase.Burst;

    public void RecordDelivery(long intended, long latency, RunMetrics run)
    {
        if (run.InSteady(intended))
        {
            ChangeDelivery[PhaseOf(intended)].RecordTicks(latency);
        }
    }
}

/// <summary>The newest messages of the fan-out channel this process sent and got acked: targets of reactions and edits.</summary>
internal sealed class HotMessages
{
    public const int Capacity = 256;

    private readonly Lock _gate = new();
    private readonly (Guid Message, VirtualClient Sender)[] _ring = new (Guid, VirtualClient)[Capacity];
    private long _count;

    public void Add(Guid message, VirtualClient sender)
    {
        lock (_gate)
        {
            _ring[_count % Capacity] = (message, sender);
            _count++;
        }
    }

    /// <summary>A random one of the newest, or null before the first.</summary>
    public (Guid Message, VirtualClient Sender)? Random()
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                return null;
            }

            long n = Math.Min(_count, Capacity);
            return _ring[(_count - 1 - System.Random.Shared.NextInt64(n)) % Capacity];
        }
    }

    /// <summary>The newest, or null before the first.</summary>
    public (Guid Message, VirtualClient Sender)? Newest()
    {
        lock (_gate)
        {
            return _count == 0 ? null : _ring[(_count - 1) % Capacity];
        }
    }
}

/// <summary>Who has which reaction on which message (this process's clients): the next reaction toggles it.</summary>
internal sealed class ReactionState
{
    /// <summary>The emojis of the sustained stream (standard, distinct code points).</summary>
    public static readonly string[] Emojis = ["\U0001F44D", "❤️", "\U0001F602", "\U0001F389", "\U0001F680", "\U0001F440", "\U0001F64F", "✅"];

    /// <summary>The burst's emoji (no sustained reaction uses it, so every burst reaction is an add).</summary>
    public const string BurstEmoji = "\U0001F525";

    private readonly ConcurrentDictionary<(long Ordinal, Guid Message, int Emoji), byte> _on = new();

    /// <summary>True: add it now (it was off); false: remove it (it was on).</summary>
    public bool Toggle(long ordinal, Guid message, int emoji) =>
        _on.TryAdd((ordinal, message, emoji), 0) || !_on.TryRemove((ordinal, message, emoji), out _);
}

/// <summary>Ticks helper.</summary>
internal static class Ticks
{
    public static long Of(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);
}
