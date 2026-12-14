using System.Collections.Concurrent;
using Yanki.Core.Calls;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (P29, "where is my call" half): whether a live call's room is still on its node, asked once per call for a few
/// seconds. A media node that restarts between two health probes looks healthy but has lost its rooms; its clients are
/// refused by LiveKit and ask <c>locate</c> within seconds, all of them at once. The first request runs the check (one
/// single-room query to the node, and when the room is gone or another room than ours, the guarded placement); every
/// request for the same call within <see cref="Remember"/> awaits the same run and gets the same answer, so a burst of
/// clients costs the node one query and everyone is sent to the same place.
/// </summary>
/// <remarks>
/// <para>An entry is reused while it is younger than <see cref="Remember"/> and answers the placement the request read:
/// the placement it was run for, or the placement its run put in force (a client that read the call after the repair).
/// A request that read another placement runs its own check. The run is not the request's: it is bounded by
/// <see cref="RunLimit"/>, and a request that is cancelled stops waiting without stopping it.</para>
/// <para>Memory: one entry per call asked about in the last <see cref="Remember"/>; older entries are swept when the table
/// grows past <see cref="SweepAbove"/>.</para>
/// </remarks>
internal sealed class CallRoomCheck(TimeProvider time)
{
    /// <summary>How long one call's answer is reused.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromSeconds(3);

    /// <summary>The longest one run may take (the room service's own attempts are shorter).</summary>
    public static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(15);

    /// <summary>Entries above which the expired ones are swept.</summary>
    public const int SweepAbove = 1_024;

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    /// <summary>Entries held now (tests).</summary>
    internal int Count => _entries.Count;

    /// <summary>
    /// The verdict on <paramref name="callId"/>'s room as placed at <paramref name="basis"/>: reused when a fresh entry answers
    /// that placement, otherwise from a new run of <paramref name="verify"/>.
    /// </summary>
    public async Task<CallRoomVerdict> CheckAsync(
        Guid callId,
        CallPlacement basis,
        Func<CallPlacement, CancellationToken, Task<CallRoomVerdict>> verify,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(verify);
        long now = time.GetTimestamp();
        Entry entry;
        while (true)
        {
            if (_entries.TryGetValue(callId, out Entry? found) && IsFresh(found, now) && found.Answers(basis))
            {
                entry = found;
                break;
            }

            var mine = new Entry(basis, now, new Lazy<Task<CallRoomVerdict>>(() => RunAsync(verify, basis), LazyThreadSafetyMode.ExecutionAndPublication));
            if (found is null ? _entries.TryAdd(callId, mine) : _entries.TryUpdate(callId, mine, found))
            {
                entry = mine;
                Sweep(now);
                break;
            }
        }

        return await entry.Verdict.Value.WaitAsync(cancellationToken);
    }

    private async Task<CallRoomVerdict> RunAsync(Func<CallPlacement, CancellationToken, Task<CallRoomVerdict>> verify, CallPlacement basis)
    {
        await Task.Yield();
        using var limit = new CancellationTokenSource(RunLimit, time);
        try
        {
            return await verify(basis, limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return new CallRoomVerdict(CallRoomState.Unknown, basis);
        }
    }

    private bool IsFresh(Entry entry, long now) => time.GetElapsedTime(entry.At, now) < Remember;

    private void Sweep(long now)
    {
        if (_entries.Count <= SweepAbove)
        {
            return;
        }

        foreach (KeyValuePair<Guid, Entry> pair in _entries)
        {
            if (!IsFresh(pair.Value, now))
            {
                _entries.TryRemove(pair);
            }
        }
    }

    private sealed record Entry(CallPlacement Basis, long At, Lazy<Task<CallRoomVerdict>> Verdict)
    {
        /// <summary>Run for this placement, or its run put this placement in force.</summary>
        public bool Answers(CallPlacement placement) =>
            Basis == placement ||
            (Verdict.IsValueCreated && Verdict.Value.IsCompletedSuccessfully && Verdict.Value.Result is { State: CallRoomState.Present or CallRoomState.Replaced } verdict &&
             verdict.Placement == placement);
    }
}

/// <summary>What <see cref="CallRoomCheck"/> found.</summary>
internal enum CallRoomState
{
    /// <summary>The room is on its node with the recorded id.</summary>
    Present,

    /// <summary>The room was gone (or another room than ours) and the call is placed again: the placement is the new one.</summary>
    Replaced,

    /// <summary>The node did not answer: no verdict (the health probe's business); the request goes on as before P29.</summary>
    Unknown,

    /// <summary>The room was gone and no healthy node took it again.</summary>
    NoNode,

    /// <summary>The call ended meanwhile.</summary>
    Ended,
}

/// <summary>A check's verdict and the placement in force after it (null when ended or no node took the room).</summary>
/// <param name="State">The verdict.</param>
/// <param name="Placement">The placement to hand out.</param>
internal sealed record CallRoomVerdict(CallRoomState State, CallPlacement? Placement);
