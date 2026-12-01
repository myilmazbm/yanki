using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// An M3 hint crossing the mesh (P5, T3 "Benim tepkim" source 2): the user-scoped <c>OwnReactionsUpdated</c> made on one
/// node reaches the user's connection on another node and no one else's there, while the conversation's
/// <c>MessageChanged</c> reaches every member. Real composition roots and mesh (<see cref="SeamCluster"/>).
/// </summary>
public sealed class M3MeshSeamTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    [RequiresSqlServerFact]
    public async Task A_users_own_reaction_hint_crosses_the_mesh_to_that_user_only()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(2, "seam-m3-", ct);
        (Guid alice, Guid bob) = (users[0], users[1]);

        await using SeamCluster cluster = await SeamCluster.StartAsync(fixture.ConnectionString, 2);
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob], ct);

        // alice on both nodes; bob on node 1 only.
        await using RealtimeTestClient aliceOnA = await cluster.ConnectAsync(0, aliceToken, ct);
        await using RealtimeTestClient aliceOnB = await cluster.ConnectAsync(1, aliceToken, ct);
        await using RealtimeTestClient bobOnB = await cluster.ConnectAsync(1, await cluster.IssueTokenAsync(bob, ct), ct);

        // Until the link is up a message may arrive by catch-up: wait for one that crosses live.
        string message = await WarmUpAsync(aliceOnA, conversation, [aliceOnB, bobOnB], ct);

        string rid = Guid.NewGuid().ToString("D");
        await aliceOnA.SendAsync(
            new ClientFrame { Rid = rid, AddReaction = new AddReaction { ConversationId = conversation.ToString("D"), MessageId = message, Emoji = "👍" } },
            ct);

        // alice's other connection, on the other node: the state and her own emojis.
        bool changed = false;
        OwnReactionsUpdated? own = null;
        while (!changed || own is null)
        {
            ServerFrame frame = await aliceOnB.ExpectFrameAsync(ct);
            changed |= frame.BodyCase == ServerFrame.BodyOneofCase.MessageChanged && frame.MessageChanged.Message.Id == message;
            own ??= frame.BodyCase == ServerFrame.BodyOneofCase.OwnReactionsUpdated ? frame.OwnReactionsUpdated : null;
        }

        Assert.Equal((conversation.ToString("D"), message), (own.ConversationId, own.MessageId));
        Assert.Equal(["👍"], own.Emojis);

        // bob on the same node: the state, never alice's hint.
        ServerFrame bobs;
        do
        {
            bobs = await bobOnB.ExpectFrameAsync(ct);
            Assert.NotEqual(ServerFrame.BodyOneofCase.OwnReactionsUpdated, bobs.BodyCase);
        }
        while (!(bobs.BodyCase == ServerFrame.BodyOneofCase.MessageChanged && bobs.MessageChanged.Message.Id == message));

        Assert.Equal(own.Rev, bobs.MessageChanged.Message.Rev);
        Assert.DoesNotContain(await SeamCluster.BarrierAsync(bobOnB, ct), static f => f.BodyCase == ServerFrame.BodyOneofCase.OwnReactionsUpdated);
    }

    /// <summary>Sends until a message reaches every receiver on the live path; returns its id.</summary>
    private static async Task<string> WarmUpAsync(RealtimeTestClient sender, Guid conversation, RealtimeTestClient[] receivers, CancellationToken ct)
    {
        while (true)
        {
            Ack probe = await SeamCluster.SendAsync(sender, conversation, "warm-up", ct);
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
                return probe.Id;
            }

            await Task.Delay(200, ct);
        }
    }
}
