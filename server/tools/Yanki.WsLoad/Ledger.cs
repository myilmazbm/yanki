namespace Yanki.WsLoad;

/// <summary>
/// What one client received in one conversation: every seq in <c>(W0, Contig]</c> and the ones in
/// <see cref="Above"/>. <c>W0</c> comes from the client's first <c>/sync</c>; seqs up to it are history.
/// Separately, <see cref="ProtocolWatermark"/> is the contiguous watermark of the protocol (docs/protocol.md
/// "bitişik su işareti"): an authoritative read raises it even over seqs the client did not receive, so the
/// resume cursor stays correct, while the received set stays what actually arrived (what the audit compares).
/// Guarded by the owning client's lock.
/// </summary>
internal sealed class ConversationLedger(long w0)
{
    public long W0 { get; } = w0;

    public long Contig { get; private set; } = w0;

    public HashSet<long>? Above { get; private set; }

    public long ProtocolWatermark { get; private set; } = w0;

    public long MaxSeen { get; private set; } = w0;

    /// <summary>When the protocol watermark first stopped below <see cref="MaxSeen"/> (Stopwatch ticks); 0 without a hole.</summary>
    public long HoleSince { get; private set; }

    /// <summary>Last time anything arrived here (Stopwatch ticks); orders the resume set.</summary>
    public long LastReceipt { get; private set; }

    /// <summary>Records an arrival; true when it is the first arrival of <paramref name="seq"/> for this client.</summary>
    public bool Arrive(long seq, long now)
    {
        LastReceipt = now;
        if (seq <= W0)
        {
            return false;
        }

        bool first;
        if (seq <= Contig || (Above?.Contains(seq) ?? false))
        {
            first = false;
        }
        else if (seq == Contig + 1)
        {
            Contig = seq;
            while (Above is { Count: > 0 } && Above.Remove(Contig + 1))
            {
                Contig++;
            }

            first = true;
        }
        else
        {
            (Above ??= []).Add(seq);
            first = true;
        }

        MaxSeen = Math.Max(MaxSeen, seq);
        AdvanceProtocol(Math.Max(ProtocolWatermark, Contig), now);
        return first;
    }

    /// <summary>An authoritative read covered <c>(from − 1, through]</c> (replay end, HTTP page range).</summary>
    public void Authoritative(long from, long through, long now)
    {
        if (from <= ProtocolWatermark + 1)
        {
            MaxSeen = Math.Max(MaxSeen, through);
            AdvanceProtocol(Math.Max(ProtocolWatermark, through), now);
        }
    }

    /// <summary>The server reported a higher last seq than this client has (from <c>/sync</c>).</summary>
    public void Known(long lastSeq, long now)
    {
        if (lastSeq > MaxSeen)
        {
            MaxSeen = lastSeq;
            AdvanceProtocol(ProtocolWatermark, now);
        }
    }

    public bool HasHole => ProtocolWatermark < MaxSeen;

    private void AdvanceProtocol(long watermark, long now)
    {
        // Received seqs just above the (possibly authoritative) bound extend the contiguous watermark too.
        long w = Math.Max(watermark, Contig);
        while (Above is { Count: > 0 } && Above.Contains(w + 1))
        {
            w++;
        }

        ProtocolWatermark = w;
        if (ProtocolWatermark >= MaxSeen)
        {
            HoleSince = 0;
        }
        else if (HoleSince == 0)
        {
            HoleSince = now;
        }
    }
}

/// <summary>
/// One message as the whole run saw it (shared by all clients): its id (one per <c>(conversation, seq)</c>, or the
/// run reports a mismatch), first arrivals per path summed over recipients, the first and the last first-arrival
/// time, and the slowest live recipient's latency.
/// </summary>
internal sealed class MessageRecord(Guid id)
{
    public Guid Id { get; } = id;

    public long[] Paths { get; } = new long[DeliveryPaths.Count];

    private long _first = long.MaxValue;
    private long _last;
    private long _lastScoped;
    private long _lastExempt;
    private long _exempt;
    private long _maxLiveLatency = -1;

    /// <summary>Intended send time when the message is one of this run's (0 otherwise).</summary>
    public long Intended { get; set; }

    /// <summary>True when <see cref="Intended"/> lies in the steady-state window.</summary>
    public bool Steady { get; set; }

    public long First => Interlocked.Read(ref _first);

    public long Last => Interlocked.Read(ref _last);

    /// <summary>The last first arrival at a recipient the 10 s rule binds (0 when none): every arrival but the exempt ones.</summary>
    public long LastScoped => Interlocked.Read(ref _lastScoped);

    /// <summary>The last first arrival exempt from the 10 s rule (a reconnected client, outside its resume set; 0 when none).</summary>
    public long LastExempt => Interlocked.Read(ref _lastExempt);

    /// <summary>First arrivals exempt from the 10 s rule.</summary>
    public long Exempt => Interlocked.Read(ref _exempt);

    public long MaxLiveLatency => Interlocked.Read(ref _maxLiveLatency);

    public void FirstArrival(int path, long now, bool exempt = false)
    {
        Interlocked.Increment(ref Paths[path]);
        if (exempt)
        {
            Interlocked.Increment(ref _exempt);
            Raise(ref _lastExempt, now);
        }
        else
        {
            Raise(ref _lastScoped, now);
        }

        long seen = Interlocked.Read(ref _first);
        while (now < seen)
        {
            long previous = Interlocked.CompareExchange(ref _first, now, seen);
            if (previous == seen)
            {
                break;
            }

            seen = previous;
        }

        seen = Interlocked.Read(ref _last);
        while (now > seen)
        {
            long previous = Interlocked.CompareExchange(ref _last, now, seen);
            if (previous == seen)
            {
                break;
            }

            seen = previous;
        }
    }

    public void LiveLatency(long ticks) => Raise(ref _maxLiveLatency, ticks);

    private static void Raise(ref long field, long value)
    {
        long seen = Interlocked.Read(ref field);
        while (value > seen)
        {
            long previous = Interlocked.CompareExchange(ref field, value, seen);
            if (previous == seen)
            {
                return;
            }

            seen = previous;
        }
    }
}
