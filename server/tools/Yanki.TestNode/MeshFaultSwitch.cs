using System.Globalization;
using System.Reflection;

namespace Yanki.TestNode;

/// <summary>
/// M5 (m5-measure-drill, exit line 4 d): a mesh link dropped on purpose, from outside the node:
/// <c>--testnode-mesh-faults &lt;folder&gt;</c>. The product's mesh has a test seam for fault injection
/// (<c>MeshFaults</c>; null in production) whose partition refuses and drops the links to a peer: the node's housekeeping
/// drops a partitioned link at its next tick and the dialler does not dial it again (the integration tests' way). The
/// switch installs it and watches the folder every 100 ms: while a file named <c>partition</c> exists every peer is
/// partitioned, when it is gone every peer is healed. The node writes <c>partitioned-&lt;pid&gt;</c> into the folder once it
/// holds the partition and every peer's link is gone (removed on heal), so a driver knows the links are really down. The seam is internal to
/// <c>Yanki.Realtime</c>; it is reached by reflection, as <see cref="MeshMeasurement"/> does. Off unless the option is given;
/// it cannot be combined with <c>--testnode-mesh-dump</c> (one seam, one owner).
/// </summary>
internal sealed class MeshFaultSwitch(string folder)
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);
    private object? _faults;
    private MethodInfo? _partition;
    private MethodInfo? _heal;
    private object? _node;
    private FieldInfo? _peerArray;
    private PropertyInfo? _peerId;
    private FieldInfo? _peerLink;

    /// <summary>The marker this node writes while it holds the partition.</summary>
    private string Marker => Path.Combine(folder, "partitioned-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

    /// <summary>Adds the hosted service that installs the seam once the mesh exists and watches the folder.</summary>
    public void Register(IServiceCollection services) =>
        services.AddHostedService(sp => new Watch(this, sp));

    private bool Attach(IServiceProvider services)
    {
        Type? meshNodeType = typeof(Yanki.Realtime.Contracts.IClusterBus).Assembly.GetType("Yanki.Realtime.Cluster.MeshNode");
        _node = meshNodeType is null ? null : services.GetService(meshNodeType);
        if (_node is null)
        {
            return false;
        }

        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assembly realtime = _node.GetType().Assembly;
        Type faultsType = realtime.GetType("Yanki.Realtime.Cluster.MeshFaults", throwOnError: true)!;
        _faults = Activator.CreateInstance(faultsType, nonPublic: true)!;
        _partition = faultsType.GetMethod("Partition", Instance)!;
        _heal = faultsType.GetMethod("Heal", Instance)!;
        _peerArray = _node.GetType().GetField("_peerArray", Instance)!;
        Type peerType = realtime.GetType("Yanki.Realtime.Cluster.MeshPeer", throwOnError: true)!;
        _peerId = peerType.GetProperty("NodeId", Instance)!;
        _peerLink = peerType.GetField("Link", Instance)!;
        _node.GetType().GetProperty("Faults", Instance)!.SetValue(_node, _faults);
        return true;
    }

    /// <summary>True when no peer holds a link (read without the peer's lock: a diagnostic read, repeated every poll).</summary>
    private bool LinksGone() =>
        _peerArray!.GetValue(_node) is not Array peers || peers.Cast<object?>().All(p => p is null || _peerLink!.GetValue(p) is null);

    private List<string> Peers()
    {
        var ids = new List<string>();
        if (_peerArray!.GetValue(_node) is Array peers)
        {
            foreach (object? peer in peers)
            {
                if (peer is not null && _peerId!.GetValue(peer) is string id)
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    private async Task RunAsync(IServiceProvider services, CancellationToken stoppingToken)
    {
        if (!Attach(services))
        {
            await Console.Error.WriteLineAsync("--testnode-mesh-faults: no mesh on this node (Yanki:Cluster:Enabled is false).").ConfigureAwait(false);
            return;
        }

        bool held = false;
        bool marked = false;
        using var timer = new PeriodicTimer(Poll);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            bool wanted = File.Exists(Path.Combine(folder, "partition"));
            if (wanted != held)
            {
                foreach (string peer in Peers())
                {
                    (wanted ? _partition : _heal)!.Invoke(_faults, [peer]);
                }

                held = wanted;
                if (!held && marked)
                {
                    File.Delete(Marker);
                    marked = false;
                }
            }

            // The marker says the links are down, not only that the partition is set: housekeeping drops them at its next tick.
            if (held && !marked && LinksGone())
            {
                await File.WriteAllTextAsync(Marker, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), stoppingToken).ConfigureAwait(false);
                marked = true;
            }
        }
    }

    /// <summary>Installs the seam when the host starts and watches the folder until it stops.</summary>
    private sealed class Watch(MeshFaultSwitch owner, IServiceProvider services) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await owner.RunAsync(services, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Node stopping.
            }
        }
    }
}
