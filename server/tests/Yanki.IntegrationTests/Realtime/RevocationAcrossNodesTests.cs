using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Realtime;

/// <summary>
/// The exit criterion of M1 for revocation (decision K4, docs/protocol.md "Oturumun sona ermesi"):
/// two nodes on one database, a session revoked through one of them, and its WebSocket on the other
/// closed with <c>Error{UNAUTHENTICATED}</c> (no rid) + 1008 in under one second. Real clock, real
/// poll: the measured time is an upper bound of what a client sees.
/// </summary>
public sealed class RevocationAcrossNodesTests(YankiDatabaseFixture fixture, ITestOutputHelper output)
    : IClassFixture<YankiDatabaseFixture>
{
    private const int Rounds = 10;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    [RequiresSqlServerFact]
    public async Task A_session_revoked_on_one_node_closes_on_the_other_in_under_one_second_and_only_that_session()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost nodeA = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        await using SessionNodeHost nodeB = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "revoke-x-", cts.Token))[0];

        var issuer = nodeA.Resolve<ISessionIssuer>();
        var revoker = nodeA.Resolve<ISessionRevoker>();

        // The same user keeps a second session open on node B the whole time; it must survive.
        IssuedSession survivor = await IssueAsync(issuer, userId, cts.Token);
        await using RealtimeTestClient survivorClient = await nodeB.ConnectAsync(cts.Token);
        await survivorClient.HandshakeAsync(survivor.Token, cts.Token);

        var elapsed = new List<double>();
        for (int round = 0; round < Rounds; round++)
        {
            IssuedSession session = await IssueAsync(issuer, userId, cts.Token);
            await using RealtimeTestClient client = await nodeB.ConnectAsync(cts.Token);
            await client.HandshakeAsync(session.Token, cts.Token);

            // Start reading before the revocation so the measurement does not include our own scheduling.
            Task<ServerMessage> error = client.ReceiveAsync(cts.Token);
            Assert.True(await revoker.RevokeSessionAsync(session.SessionId, SessionRevocationReason.Administrator, cts.Token));
            var stopwatch = Stopwatch.StartNew();

            ServerMessage message = await error;
            stopwatch.Stop();
            elapsed.Add(stopwatch.Elapsed.TotalMilliseconds);

            Assert.NotNull(message.Frame);
            Assert.Equal(ErrorCode.Unauthenticated, message.Frame.Error.Code);
            Assert.Equal(string.Empty, message.Frame.Error.Rid);
            Assert.Equal("The session has been revoked.", message.Frame.Error.Message);
            ServerMessage close = await client.ExpectCloseAsync(cts.Token);
            Assert.Equal(RealtimeCloseCodes.PolicyViolation, close.CloseStatus);

            // The revoked token does not come back on any node.
            await using RealtimeTestClient retry = await nodeA.ConnectAsync(cts.Token);
            await retry.SendAsync(RealtimeTestClient.HelloFrame(session.Token, rid: "retry"), cts.Token);
            ServerFrame refused = await retry.ExpectFrameAsync(cts.Token);
            Assert.Equal(ErrorCode.Unauthenticated, refused.Error.Code);
        }

        output.WriteLine($"revocation to close on the other node, ms: {string.Join(", ", elapsed.Select(e => e.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}; max {elapsed.Max():0}");
        Assert.True(elapsed.Max() < Limit.TotalMilliseconds, $"p100 was {elapsed.Max():0} ms.");

        await survivorClient.SendAsync(new ClientFrame { Ping = new Ping { Ts = 7 } }, cts.Token);
        Assert.Equal(ServerFrame.BodyOneofCase.Pong, (await survivorClient.ExpectFrameAsync(cts.Token)).BodyCase);
    }

    [RequiresSqlServerFact]
    public async Task Revoking_a_user_closes_every_connection_of_the_user_on_every_node()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost nodeA = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        await using SessionNodeHost nodeB = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        Guid[] users = await fixture.CreateUsersAsync(2, "revoke-user-", cts.Token);

        var issuer = nodeA.Resolve<ISessionIssuer>();
        IssuedSession first = await IssueAsync(issuer, users[0], cts.Token);
        IssuedSession second = await IssueAsync(issuer, users[0], cts.Token);
        IssuedSession other = await IssueAsync(issuer, users[1], cts.Token);

        await using RealtimeTestClient onA = await nodeA.ConnectAsync(cts.Token);
        await onA.HandshakeAsync(first.Token, cts.Token);
        await using RealtimeTestClient onB = await nodeB.ConnectAsync(cts.Token);
        await onB.HandshakeAsync(second.Token, cts.Token);
        await using RealtimeTestClient otherUser = await nodeB.ConnectAsync(cts.Token);
        await otherUser.HandshakeAsync(other.Token, cts.Token);

        // Through node B this time: the revoking node closes at once, the other one at its poll.
        Assert.Equal(2, await nodeB.Resolve<ISessionRevoker>().RevokeUserSessionsAsync(users[0], SessionRevocationReason.UserDisabled, cts.Token));

        foreach (RealtimeTestClient client in new[] { onA, onB })
        {
            ServerFrame error = await client.ExpectFrameAsync(cts.Token);
            Assert.Equal(ErrorCode.Unauthenticated, error.Error.Code);
            Assert.Equal(RealtimeCloseCodes.PolicyViolation, (await client.ExpectCloseAsync(cts.Token)).CloseStatus);
        }

        await otherUser.SendAsync(new ClientFrame { Ping = new Ping { Ts = 1 } }, cts.Token);
        Assert.Equal(ServerFrame.BodyOneofCase.Pong, (await otherUser.ExpectFrameAsync(cts.Token)).BodyCase);
    }

    [RequiresSqlServerFact]
    public async Task An_open_connection_is_closed_when_its_session_expires()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost node = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        Guid userId = (await fixture.CreateUsersAsync(1, "expire-ws-", cts.Token))[0];

        IssuedSession session = await IssueAsync(node.Resolve<ISessionIssuer>(), userId, cts.Token);
        await using RealtimeTestClient client = await node.ConnectAsync(cts.Token);
        await client.HandshakeAsync(session.Token, cts.Token);

        // As if the sliding window ran out a moment from now (the node judges expiry on its own clock).
        DateTime soon = DateTime.UtcNow.AddMilliseconds(1_500);
        await using (SqlConnection connection = await fixture.OpenAsync(cts.Token))
        await using (var command = new SqlCommand("UPDATE sessions SET expires_at = @at WHERE id = @id;", connection))
        {
            command.Parameters.Add("@at", System.Data.SqlDbType.DateTime2).Value = soon;
            command.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier).Value = session.SessionId;
            Assert.Equal(1, await command.ExecuteNonQueryAsync(cts.Token));
        }

        ServerFrame error = await client.ExpectFrameAsync(cts.Token);
        Assert.True(DateTime.UtcNow >= soon.AddMilliseconds(-1), "The connection was closed before its session expired.");
        Assert.Equal(ErrorCode.Unauthenticated, error.Error.Code);
        Assert.Equal(string.Empty, error.Error.Rid);
        Assert.Equal("The session has expired.", error.Error.Message);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, (await client.ExpectCloseAsync(cts.Token)).CloseStatus);
    }

    private static async Task<IssuedSession> IssueAsync(ISessionIssuer issuer, Guid userId, CancellationToken cancellationToken) =>
        await issuer.IssueAsync(new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, null, null, null), cancellationToken);
}
