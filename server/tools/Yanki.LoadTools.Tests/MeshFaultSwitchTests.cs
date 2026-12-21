using System.Reflection;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The test node's mesh fault switch (<c>--testnode-mesh-faults</c>, m5-measure-drill) and the mesh probe reach internal
/// members of <c>Yanki.Realtime</c> by reflection. A rename there would only show when a drill runs; this pins the members
/// they use, so the rename fails here instead.
/// </summary>
public sealed class MeshFaultSwitchTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public void The_mesh_members_the_switch_reflects_exist()
    {
        Assembly realtime = typeof(Yanki.Realtime.Contracts.IClusterBus).Assembly;
        Type node = realtime.GetType("Yanki.Realtime.Cluster.MeshNode", throwOnError: true)!;
        Type faults = realtime.GetType("Yanki.Realtime.Cluster.MeshFaults", throwOnError: true)!;
        Type peer = realtime.GetType("Yanki.Realtime.Cluster.MeshPeer", throwOnError: true)!;

        Assert.NotNull(node.GetField("_peerArray", Instance));
        Assert.NotNull(node.GetProperty("Faults", Instance));
        Assert.NotNull(faults.GetMethod("Partition", Instance, [typeof(string)]));
        Assert.NotNull(faults.GetMethod("Heal", Instance, [typeof(string)]));
        Assert.NotNull(peer.GetProperty("NodeId", Instance));
        Assert.NotNull(peer.GetField("Link", Instance));
        Assert.NotNull(Activator.CreateInstance(faults, nonPublic: true));
    }
}
