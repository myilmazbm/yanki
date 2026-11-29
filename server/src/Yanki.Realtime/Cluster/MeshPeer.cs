namespace Yanki.Realtime.Cluster;

/// <summary>
/// What this node knows about one peer node: its registry row, its current incarnation and link, the sending
/// counter, the catch-up bookkeeping and the measured clock skew. Every mutable field is guarded by
/// <see cref="Gate"/>; <see cref="MeshNode"/> owns the logic.
/// </summary>
internal sealed class MeshPeer(string nodeId, bool isDialer)
{
    /// <summary>The peer's node id.</summary>
    public string NodeId { get; } = nodeId;

    /// <summary>Whether this node dials the peer (the lower node id of the pair dials; one stream per pair).</summary>
    public bool IsDialer { get; } = isDialer;

    /// <summary>Guards every field below.</summary>
    public Lock Gate { get; } = new();

    /// <summary>Serialises link attachment (two streams of one peer never attach at the same time).</summary>
    public SemaphoreSlim AttachLock { get; } = new(1, 1);

    /// <summary>
    /// The last <c>link_seq</c> this incarnation numbered for the peer. Continues across links; nothing is numbered
    /// while no link is up.
    /// </summary>
    public ulong LastLinkSeq;

    /// <summary>The link that is up, or null.</summary>
    public MeshLink? Link;

    /// <summary>Alive in <c>cluster_nodes</c> at the last membership refresh.</summary>
    public bool Alive;

    /// <summary>Where to dial (from <c>cluster_nodes</c>; an address, never an identity).</summary>
    public string? HostName;

    /// <summary>The peer's mesh port.</summary>
    public int Port;

    /// <summary><c>cluster_nodes.started_at</c> of the row at the last refresh.</summary>
    public DateTime RowStartedAt;

    /// <summary>When this node first saw the peer alive (its first try to reach it); 0 until then.</summary>
    public long FirstSeenMs;

    /// <summary>The peer incarnation of the current or last link, or null before the first link.</summary>
    public string? Incarnation;

    /// <summary>The current incarnation said <c>NodeBye</c> and its link ended.</summary>
    public bool IncarnationSaidBye;

    /// <summary><see cref="Contracts.IClusterReceiver.OnPeerGone"/> was raised for the current incarnation.</summary>
    public bool GoneRaised;

    /// <summary>The catch-up bound of the link that dropped uncontrolled, for the next <c>Restored</c>.</summary>
    public long? RestoreBoundMs;

    /// <summary>The peer said <c>NodeBye</c>: no periodic catch-up until its row is replaced or disappears.</summary>
    public bool Departed;

    /// <summary><see cref="RowStartedAt"/> when the peer departed.</summary>
    public DateTime DepartedRowStartedAt;

    /// <summary>
    /// The row's <c>last_seen_at</c> at the first refresh after the peer departed (the departed process no longer
    /// heartbeats); a later value means another process heartbeats under the node id. Null until that refresh.
    /// </summary>
    public DateTime? DepartedRowLastSeenAt;

    /// <summary>
    /// The upper bound (this node's time) of the last catch-up run of a link loss or an unreachable tick: the moment the
    /// run started reading (<see cref="MeshNode.CatchUpRunStarted"/>); until then, the moment its event was raised.
    /// </summary>
    public long? LastRunUpperMs;

    /// <summary>The event of that run while it has not started yet (its start replaces the provisional bound).</summary>
    public Contracts.ClusterLinkEvent? RunAwaitingStart;

    /// <summary>The last measured clock skew to the peer, absolute, in milliseconds.</summary>
    public long AbsSkewMs;

    /// <summary>Whether <see cref="AbsSkewMs"/> is above the allowed skew (logged on the transition).</summary>
    public bool SkewExceeded;

    /// <summary>Cancels the dial loop; null when none runs.</summary>
    public CancellationTokenSource? DialCts;
}
