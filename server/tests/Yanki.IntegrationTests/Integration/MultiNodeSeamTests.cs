using System.Collections.Concurrent;
using Xunit.Abstractions;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// The M2 seams with real implementations only: chat, data, delivery, inbound, mesh and hosting of three production
/// composition roots (<see cref="SeamCluster"/>) on one LocalDB database. What only the whole system can get wrong:
/// a message crosses nodes, a member removed on one node stops receiving on another, and concurrent senders spread
/// over the nodes leave one gapless order that every node delivers in sequence.
/// </summary>
public sealed class MultiNodeSeamTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    [RequiresSqlServerFact]
    public async Task A_message_crosses_nodes_and_a_member_removed_on_another_node_gets_nothing()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(4, "seam-x-", ct);
        (Guid sender, Guid peer, Guid removed, Guid witness) = (users[0], users[1], users[2], users[3]);

        await using SeamCluster cluster = await SeamCluster.StartAsync(fixture.ConnectionString, 3, output: output);
        string senderToken = await cluster.IssueTokenAsync(sender, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, senderToken, [peer, removed, witness], ct);

        // sender on node 0, peer on node 1, removed and witness on node 2.
        await using RealtimeTestClient onA = await cluster.ConnectAsync(0, senderToken, ct);
        string peerToken = await cluster.IssueTokenAsync(peer, ct);
        await using RealtimeTestClient onB = await cluster.ConnectAsync(1, peerToken, ct);
        await using RealtimeTestClient removedOnC = await cluster.ConnectAsync(2, await cluster.IssueTokenAsync(removed, ct), ct);
        await using RealtimeTestClient witnessOnC = await cluster.ConnectAsync(2, await cluster.IssueTokenAsync(witness, ct), ct);

        // Until every link of the three is up a message may arrive by catch-up, also one sent on node 0 after its own
        // links are up: while node 1 and node 2 are not linked yet, each runs the catch-up of a peer alive but unreached
        // (and then the one of the new link), which reads every message of its window whoever sent it, and can deliver
        // a message before the live frame does. Wait for a probe that crosses live from node 0 to both nodes, then for
        // one from node 1 (a second connection of the peer, read by nobody after this) that crosses live to node 2.
        await WarmUpAsync(onA, conversation, [onB, removedOnC, witnessOnC], ct);
        await using RealtimeTestClient probeOnB = await cluster.ConnectAsync(1, peerToken, ct);
        await WarmUpAsync(probeOnB, conversation, [onB, removedOnC, witnessOnC], ct);

        Ack first = await SeamCluster.SendAsync(onA, conversation, "first", ct, output);
        foreach (RealtimeTestClient receiver in new[] { onB, removedOnC, witnessOnC })
        {
            MessageAppended appended = await SeamCluster.NextAppendedAsync(receiver, conversation, ct);
            Assert.Equal(first.Seq, appended.Message.Seq);
            Assert.Equal("first", appended.Message.Body);
            Assert.Equal(DeliveryPath.Unspecified, appended.Path);
        }

        // The owner removes the member through node 1; the sender is on node 0, the removed member on node 2.
        using (var http = cluster.Http(1, senderToken))
        {
            using HttpResponseMessage response = await http.DeleteAsync(
                new Uri($"/api/v1/conversations/{conversation:D}/members/{removed:D}", UriKind.Relative), ct);
            Assert.True(response.IsSuccessStatusCode, $"remove member: {(int)response.StatusCode}");
        }

        Ack second = await SeamCluster.SendAsync(onA, conversation, "second", ct, output);
        Assert.Equal(first.Seq + 1, second.Seq);
        Assert.Equal(second.Seq, (await SeamCluster.NextAppendedAsync(onB, conversation, ct)).Message.Seq);

        // The witness shares node 2 with the removed member: once it has the message, node 2's fan-out for it is
        // done, and whatever it queued for the removed member precedes the Pong of the barrier.
        Assert.Equal(second.Seq, (await SeamCluster.NextAppendedAsync(witnessOnC, conversation, ct)).Message.Seq);
        List<ServerFrame> queued = await SeamCluster.BarrierAsync(removedOnC, ct);
        Assert.DoesNotContain(queued, static f => f.BodyCase is ServerFrame.BodyOneofCase.MessageAppended or ServerFrame.BodyOneofCase.MessageChanged);
    }

    /// <summary>Exit criterion §1.3 item 2, the server half: 100 concurrent senders, spread over three nodes.</summary>
    [RequiresSqlServerFact]
    public async Task Hundred_concurrent_senders_on_three_nodes_leave_seq_gapless_and_every_node_delivers_it_in_order()
    {
        const int senders = 100;
        const int perSender = 5;
        const int total = senders * perSender;
        using var cts = new CancellationTokenSource(Deadline * 2);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(senders + 3, "seam-c-", ct);
        Guid[] observers = users[senders..];

        await using SeamCluster cluster = await SeamCluster.StartAsync(fixture.ConnectionString, 3, output: output);
        string ownerToken = await cluster.IssueTokenAsync(users[0], ct);
        Guid conversation = await cluster.CreateGroupAsync(0, ownerToken, users[1..], ct);

        var watchers = new RealtimeTestClient[3];
        var connections = new RealtimeTestClient[senders];
        try
        {
            for (int node = 0; node < 3; node++)
            {
                watchers[node] = await cluster.ConnectAsync(node, await cluster.IssueTokenAsync(observers[node], ct), ct);
            }

            // Warm up the links with the first sender, before the counted traffic starts.
            connections[0] = await cluster.ConnectAsync(0, ownerToken, ct);
            long warmUp = await WarmUpAsync(connections[0], conversation, watchers, ct);
            for (int i = 1; i < senders; i++)
            {
                connections[i] = await cluster.ConnectAsync(i % 3, await cluster.IssueTokenAsync(users[i], ct), ct);
            }

            // Each watcher reads everything after the warm-up while the senders run.
            Task<List<long>>[] watching = [.. watchers.Select(w => CollectAsync(w, conversation, total, ct))];
            var acked = new ConcurrentBag<long>();
            using var start = new SemaphoreSlim(0, senders);
            Task[] sending = [.. connections.Select(c => Task.Run(
                async () =>
                {
                    await start.WaitAsync(ct);
                    for (int m = 0; m < perSender; m++)
                    {
                        acked.Add((await SeamCluster.SendAsync(c, conversation, "load", ct, output)).Seq);
                    }
                },
                ct))];
            start.Release(senders);
            await Task.WhenAll(sending);

            long[] expected = [.. Enumerable.Range(1, total).Select(i => warmUp + i)];
            Assert.Equal(expected, acked.Order());
            foreach (Task<List<long>> watcher in watching)
            {
                // Monotonic and gapless on every node, whatever path each event took.
                Assert.Equal(expected, await watcher);
            }
        }
        finally
        {
            foreach (RealtimeTestClient? client in watchers.Concat(connections))
            {
                if (client is not null)
                {
                    await client.DisposeAsync();
                }
            }
        }
    }

    /// <summary>
    /// K4, both directions: node 0 dials node 1 (lower id) and node 1 accepts node 0, but node 0 does not pin node 1.
    /// The dialler alone must refuse the link, so a message from node 1 reaches node 0 only by the periodic catch-up
    /// for an unreachable peer, never live.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_dialler_refuses_a_listening_peer_that_is_not_on_its_allow_list()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(2, "seam-k4-", ct);

        await using SeamCluster cluster = await SeamCluster.StartAsync(fixture.ConnectionString, 2, pins: static (node, peer) => node == 1 || peer == 0, output);
        string senderToken = await cluster.IssueTokenAsync(users[1], ct);
        Guid conversation = await cluster.CreateGroupAsync(1, senderToken, [users[0]], ct);
        await using RealtimeTestClient onDialler = await cluster.ConnectAsync(0, await cluster.IssueTokenAsync(users[0], ct), ct);
        await using RealtimeTestClient onListener = await cluster.ConnectAsync(1, senderToken, ct);

        // Long enough for several dial attempts.
        await Task.Delay(TimeSpan.FromSeconds(2), ct);
        Ack sent = await SeamCluster.SendAsync(onListener, conversation, "unlinked", ct, output);
        MessageAppended appended = await SeamCluster.NextAppendedAsync(onDialler, conversation, ct);
        Assert.Equal(sent.Seq, appended.Message.Seq);
        Assert.Equal(DeliveryPath.CatchUp, appended.Path);
    }

    /// <summary>
    /// Sends probes from <paramref name="sender"/> until one reaches every receiver on the live path (the mesh links
    /// are up); drains each receiver up to that probe and returns its seq.
    /// </summary>
    private async Task<long> WarmUpAsync(
        RealtimeTestClient sender,
        Guid conversation,
        IReadOnlyList<RealtimeTestClient> receivers,
        CancellationToken ct)
    {
        while (true)
        {
            Ack probe = await SeamCluster.SendAsync(sender, conversation, "probe", ct, output);
            bool live = true;
            foreach (RealtimeTestClient receiver in receivers)
            {
                MessageAppended appended;
                do
                {
                    appended = await SeamCluster.NextAppendedAsync(receiver, conversation, ct);
                }
                while (appended.Message.Seq < probe.Seq);

                live &= appended.Path == DeliveryPath.Unspecified;
            }

            if (live)
            {
                return probe.Seq;
            }

            await Task.Delay(200, ct);
        }
    }

    private static async Task<List<long>> CollectAsync(RealtimeTestClient client, Guid conversation, int count, CancellationToken ct)
    {
        var seqs = new List<long>(count);
        while (seqs.Count < count)
        {
            seqs.Add((await SeamCluster.NextAppendedAsync(client, conversation, ct)).Message.Seq);
        }

        return seqs;
    }
}
