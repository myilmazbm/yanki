using System.Diagnostics;
using Xunit.Abstractions;
using Yanki.Core.Data;
using Yanki.IntegrationTests.Data;
using Yanki.Realtime.Contracts;

namespace Yanki.IntegrationTests.Cluster;

/// <summary>Runs only with <c>YANKI_MESH_MEASURE=1</c> (a measurement, not a check; docs/m2-plan.md §6: no timing claims in CI).</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class MeshMeasurementFactAttribute : FactAttribute
{
    public MeshMeasurementFactAttribute()
    {
        if (YankiDatabaseFixture.SkipDatabaseTests)
        {
            Skip = $"{YankiDatabaseFixture.SkipVariable}=1";
        }
        else if (!string.Equals(Environment.GetEnvironmentVariable("YANKI_MESH_MEASURE"), "1", StringComparison.Ordinal))
        {
            Skip = "Set YANKI_MESH_MEASURE=1 to run the mesh measurement.";
        }
    }
}

/// <summary>
/// The publish hot path of the mesh: the cost of <see cref="IClusterBus.Publish"/> on the caller's thread with two
/// linked peers, and the time from <c>Publish</c> to the peer's receiver over loopback mutual TLS at a steady rate.
/// </summary>
public sealed class MeshPublishMeasurement(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    [MeshMeasurementFact]
    public async Task Publish_cost_and_peer_latency()
    {
        await using var cluster = new MeshTestCluster(fixture.Resolve<IClusterNodeRegistry>(), output: null, "a", "b", "c");
        MeshTestNode a = await cluster.StartAsync("a");
        MeshTestNode b = await cluster.StartAsync("b");
        MeshTestNode c = await cluster.StartAsync("c");
        foreach (MeshTestNode peer in new[] { b, c })
        {
            Assert.True(await MeshTestCluster.EventuallyAsync(
                () => a.Receiver.LinkEvents.Any(e => e.Event.PeerNodeId == peer.NodeId) &&
                      peer.Receiver.LinkEvents.Any(e => e.Event.PeerNodeId == a.NodeId),
                TimeSpan.FromSeconds(10)));
        }

        // 1. Caller cost: batches below the queue capacity, timed around Publish only.
        const int Batches = 50;
        const int BatchSize = 2_000;
        var callNs = new List<double>(Batches * BatchSize);
        long allocated = 0;
        var stopwatch = new Stopwatch();
        for (int batch = 0; batch < Batches; batch++)
        {
            ClusterEvent[] events = Enumerable.Range(0, BatchSize).Select(_ => a.NewEvent()).ToArray();
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (ClusterEvent clusterEvent in events)
            {
                stopwatch.Restart();
                a.Mesh.Publish(clusterEvent);
                callNs.Add(stopwatch.Elapsed.TotalNanoseconds);
            }

            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            long target = (long)(batch + 1) * BatchSize;
            Assert.True(await MeshTestCluster.EventuallyAsync(() => b.Receiver.Delivered.Count >= target && c.Receiver.Delivered.Count >= target, TimeSpan.FromSeconds(10)));
        }

        // 2. Publish to peer receiver at 2 000 events/s for 5 s (open loop, one event per 0.5 ms tick on average).
        var sentAt = new Dictionary<long, long>();
        var latencies = new List<double>();
        var latencyGate = new Lock();
        b.Receiver.OnLive = e =>
        {
            long now = Stopwatch.GetTimestamp();
            lock (latencyGate)
            {
                if (sentAt.TryGetValue(e.Seq, out long start))
                {
                    latencies.Add(Stopwatch.GetElapsedTime(start, now).TotalMilliseconds);
                }
            }
        };

        const int Rate = 2_000;
        const int Seconds = 5;
        long origin = Stopwatch.GetTimestamp();
        for (int i = 0; i < Rate * Seconds; i++)
        {
            long due = origin + (long)(i * (Stopwatch.Frequency / (double)Rate));
            while (Stopwatch.GetTimestamp() < due)
            {
                Thread.SpinWait(50);
            }

            ClusterEvent clusterEvent = a.NewEvent();
            lock (latencyGate)
            {
                sentAt[clusterEvent.Seq] = Stopwatch.GetTimestamp();
            }

            a.Mesh.Publish(clusterEvent);
        }

        Assert.True(await MeshTestCluster.EventuallyAsync(() => { lock (latencyGate) { return latencies.Count >= Rate * Seconds; } }, TimeSpan.FromSeconds(10)));

        callNs.Sort();
        latencies.Sort();
        output.WriteLine($"Publish with 2 peers: p50 {P(callNs, 0.50):F0} ns, p99 {P(callNs, 0.99):F0} ns, p99.9 {P(callNs, 0.999):F0} ns, {allocated / (double)callNs.Count:F0} B/call");
        output.WriteLine($"Publish -> peer receiver at {Rate}/s: p50 {P(latencies, 0.50):F2} ms, p99 {P(latencies, 0.99):F2} ms, max {latencies[^1]:F2} ms, n={latencies.Count}");
    }

    private static double P(List<double> sorted, double q) => sorted[Math.Min(sorted.Count - 1, (int)(q * sorted.Count))];
}
