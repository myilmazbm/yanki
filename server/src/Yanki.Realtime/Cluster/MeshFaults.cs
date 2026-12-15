using Yanki.Cluster.V1;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// Fault injection for the in-process mesh tests (frame loss, partition, slow peer). Null in production: the mesh
/// reads <see cref="MeshNode.Faults"/> once per frame and does nothing else with it.
/// </summary>
internal sealed class MeshFaults
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _partitioned = new(StringComparer.Ordinal);

    /// <summary>Called by the writer before a frame goes out; true drops it silently (it keeps its link_seq).</summary>
    public Func<string, MeshFrame, bool>? DropOutgoing { get; set; }

    /// <summary>Awaited by the reader before each frame from that peer (a paused reader is a slow peer).</summary>
    public Func<string, CancellationToken, Task>? BeforeReceive { get; set; }

    /// <summary>Called by the writer when a write to that peer failed, before the link waits for its reader (failure path only).</summary>
    public Action<string>? AfterWriteFailed { get; set; }

    /// <summary>Called when this node's leave has ended its links, before the leave grace (the leave's path only).</summary>
    public Action? AfterLeave { get; set; }

    /// <summary>Awaited by the dialler after it read the peer's NodeHello and before it attaches its link.</summary>
    public Func<string, CancellationToken, Task>? BeforeAttach { get; set; }

    /// <summary>Called after each read of the local lists for a presence snapshot to that peer, before the read is judged.</summary>
    public Action<string>? AfterSnapshotRead { get; set; }

    /// <summary>Whether links with the peer are refused and dropped.</summary>
    public bool IsPartitioned(string peerNodeId)
    {
        lock (_gate)
        {
            return _partitioned.Contains(peerNodeId);
        }
    }

    public void Partition(string peerNodeId)
    {
        lock (_gate)
        {
            _partitioned.Add(peerNodeId);
        }
    }

    public void Heal(string peerNodeId)
    {
        lock (_gate)
        {
            _partitioned.Remove(peerNodeId);
        }
    }
}
