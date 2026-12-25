using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Realtime.Cluster;
using Yanki.Realtime.Contracts;

namespace Yanki.UnitTests.Realtime;

/// <summary>The mesh's periodic work: a peer that fails on every tick costs the other peers nothing.</summary>
public sealed class MeshMaintenanceTests
{
    [Fact]
    public void A_peer_that_fails_does_not_take_the_other_peers_turn()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new ClusterOptions();
        var log = new FailingForOnePeer();
        using var meters = new TestMeterFactory();
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        using var mesh = new MeshNode(
            Options.Create(options),
            NodeInfo.Create(new NodeOptions { Id = "node-z", Roles = "api" }, time),
            time,
            new MeshPeerCertificatePolicy(options, time),
            new MeshMetrics(meters),
            log,
            services);
        var receiver = new Receiver();
        using IDisposable subscription = mesh.Subscribe(receiver);
        mesh.Start();

        // Both ids sort before "node-z", so nothing is dialed: two unreachable peers, each due a periodic catch-up.
        DateTime now = time.GetUtcNow().UtcDateTime;
        mesh.UpdateMembership(
        [
            new ClusterNodeInfo("node-b", "app-02.corp.example", 9443, "1.0.0", NodeRole.Api, now, now),
            new ClusterNodeInfo("node-c", "app-03.corp.example", 9443, "1.0.0", NodeRole.Api, now, now),
        ]);

        for (int tick = 1; tick <= 3; tick++)
        {
            time.Advance(TimeSpan.FromMilliseconds(Math.Max(options.UnreachableCatchUpIntervalMs, options.ConnectTimeoutMs)));
            mesh.Maintain();
            Assert.Equal(tick, log.Refused); // whichever peer comes first fails, on every tick
            Assert.Equal(tick, receiver.LinkEvents.Count);
        }

        Assert.All(receiver.LinkEvents, e => Assert.NotEqual(log.Failing, e.PeerNodeId));
        Assert.Equal(1, log.MaintenanceLines); // one line a minute
    }

    /// <summary>Refuses the "unreachable" line of the first peer it sees, always: an exception inside that peer's turn.</summary>
    private sealed class FailingForOnePeer : ILogger<MeshNode>
    {
        public string? Failing { get; private set; }

        public int Refused { get; private set; }

        public int MaintenanceLines { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 1621)
            {
                MaintenanceLines++;
                Assert.Contains(Failing!, formatter(state, exception), StringComparison.Ordinal);
            }
            else if (eventId.Id == 1615)
            {
                string peer = (string)((IReadOnlyList<KeyValuePair<string, object?>>)state!).Single(p => p.Key == "PeerNodeId").Value!;
                Failing ??= peer;
                if (peer == Failing)
                {
                    Refused++;
                    throw new InvalidOperationException("odd");
                }
            }
        }
    }

    private sealed class Receiver : IClusterReceiver
    {
        public List<ClusterLinkEvent> LinkEvents { get; } = [];

        public void OnPeerEvent(string peerNodeId, ClusterEvent clusterEvent)
        {
        }

        public void OnPeerPresence(string peerIncarnation, bool snapshot, ClusterPresence presence)
        {
        }

        public void OnPeerGone(string peerIncarnation)
        {
        }

        public void OnLinkEvent(ClusterLinkEvent linkEvent) => LinkEvents.Add(linkEvent);

        public ClusterPresence GetLocalPresence() => ClusterPresence.Empty;
    }
}
