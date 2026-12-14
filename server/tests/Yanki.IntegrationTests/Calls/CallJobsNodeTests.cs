using System.Net;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Calls;
using Yanki.Core.Hosting;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Integration;
using Yanki.Protocol.V1;
using Yanki.Server.CallJobs;
using Yanki.Server.Endpoints.Calls;
using Yanki.Testing.Realtime;
using DomainCallKind = Yanki.Core.Domain.CallKind;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-jobs; §1.3 line 4 d, T1 d, T10): the call jobs inside a real composition root of <c>yanki.exe</c> (real
/// Kestrel, the real broadcast, the worker started on the api role, the system clock): a ringing call whose every first
/// hint was lost (it was written straight to SQL, as if the node that started it died right after the commit) rings the
/// callee's device by the re-announcement within the exit line's ten seconds, and its end brings the card as a live frame.
/// </summary>
public sealed class CallJobsNodeTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(90);

    [RequiresSqlServerFact]
    public async Task A_ring_whose_first_hint_was_lost_rings_by_the_reannouncement_and_its_end_brings_the_card_live()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        Guid[] users = await fixture.CreateUsersAsync(2, "jobsnode-" + Guid.NewGuid().ToString("N")[..6] + "-", ct);
        (Guid alice, Guid bob) = (users[0], users[1]);
        await using SeamCluster cluster = await SeamCluster.StartAsync(
            fixture.ConnectionString,
            1,
            services: static (_, services) =>
            {
                services.RemoveAll<IMediaRooms>();
                services.AddSingleton<IMediaRooms>(new StandInMediaRooms());
                services.AddYankiCalls();
                services.AddYankiCallJobs();
                FeatureLevelTestHost.UseFeatureLevel(services, NodeFeatureLevel.M5);
            },
            settings: ["Yanki:Media:Nodes:0:Name=media-1", "Yanki:Media:Nodes:0:Url=http://127.0.0.1:1"]);
        string aliceToken = await cluster.IssueTokenAsync(alice, ct);
        Guid conversation = await cluster.CreateGroupAsync(0, aliceToken, [bob], ct);
        await using RealtimeTestClient bobClient = await cluster.ConnectAsync(0, await cluster.IssueTokenAsync(bob, ct), ct);
        Guid aliceSession = await SessionOfAsync(alice, ct);

        // alice's call to bob, committed and placed with no hint published at all.
        ICallStore store = cluster[0].Services.GetRequiredService<ICallStore>();
        TimeProvider clock = cluster[0].Services.GetRequiredService<TimeProvider>();
        DateTime now = Yanki.Data.SqlTime.UtcNow(clock);
        CallSnapshot call = (await store.CreateAsync(
            new NewCall(DomainCallKind.Group, conversation, alice, Guid.NewGuid(), aliceSession, now.AddSeconds(30), false, null, null, [bob], now), ct)).Call;
        await store.SetPlacementAsync(call.CallId, null, new CallPlacement("media-1", StandInMediaRooms.RoomId("media-1", call.CallId)), ct);

        using (var within = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            within.CancelAfter(TimeSpan.FromSeconds(10));
            ServerFrame ring = await NextAsync(bobClient, f => f.CallHint is { } h && h.CallId == call.CallId.ToString("D") && h.OwnState == CallParticipantState.Ringing, within.Token);
            Assert.True(ring.CallHint.RingRemainingMs is > 0 and <= 30_000);
        }

        // alice cancels: bob's ring ends, and the card reaches him as a live message (no body, the card, nobody's cursor).
        using HttpClient aliceHttp = cluster.Http(0, aliceToken);
        using HttpResponseMessage cancelled = await aliceHttp.PostAsync(new Uri($"/api/v1/calls/{call.CallId:D}/cancel", UriKind.Relative), null, ct);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        ServerFrame card = await NextAsync(bobClient, f => f.MessageAppended is { } m && m.Message.Kind == MessageKind.Call, ct);
        Assert.Equal((call.CallId.ToString("D"), CallOutcome.Cancelled, string.Empty), (card.MessageAppended.Message.Call.CallId, card.MessageAppended.Message.Call.Outcome, card.MessageAppended.Message.Body));
        Assert.Equal(alice.ToString("D"), card.MessageAppended.Message.SenderId);
    }

    private static async Task<ServerFrame> NextAsync(RealtimeTestClient client, Func<ServerFrame, bool> match, CancellationToken ct)
    {
        while (true)
        {
            ServerFrame frame = await client.ExpectFrameAsync(ct);
            if (match(frame))
            {
                return frame;
            }
        }
    }

    private async Task<Guid> SessionOfAsync(Guid user, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT TOP (1) id FROM dbo.sessions WHERE user_id = @u AND revoked_at IS NULL;", connection);
        command.Parameters.AddWithValue("@u", user);
        return (Guid)(await command.ExecuteScalarAsync(ct))!;
    }
}
