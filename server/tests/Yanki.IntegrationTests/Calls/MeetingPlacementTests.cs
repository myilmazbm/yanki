using System.Buffers.Text;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.Data;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Endpoints.Calls;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-meetings-merge; P20 for the meeting routes): a meeting is announced only once its room is placed, as a start
/// is (m5-calls-finish). A link meeting whose room no node takes ends FAILED, told to nobody, and answers 503; one that is
/// placed is announced with its placement. A meeting left unplaced by a request that died is placed and announced by the
/// next join before its seat is taken, by membership or by the link's secret. The routes' bodies run against real SQL with
/// the media stand-in.
/// </summary>
public sealed class MeetingPlacementTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task A_link_meeting_no_node_takes_is_told_to_nobody_and_a_placed_one_is_announced_with_its_placement()
    {
        var kit = new CallTestKit(fixture);
        CallRequests requests = Requests(kit);
        Guid host = (await fixture.CreateUsersAsync(1, Prefix(), Ct))[0];

        kit.Rooms.FailPlacement = true;
        IResult failed = (await requests.CreateMeetingAsync(Principal(host), Body(new { requestId = Guid.NewGuid() }), Ct)).Result;
        Assert.Equal(503, Assert.IsType<ProblemHttpResult>(failed).StatusCode);
        Assert.All(kit.Hints.Published, static h => Assert.Equal((CallState.Ended, CallOutcome.Failed, (string?)null), (h.Call.State, h.Call.Outcome, h.Call.MediaNode)));

        kit.Rooms.FailPlacement = false;
        int before = kit.Hints.Published.Count;
        Created<CallJoinResponse> created = Assert.IsType<Created<CallJoinResponse>>((await requests.CreateMeetingAsync(Principal(host), Body(new { requestId = Guid.NewGuid() }), Ct)).Result);
        (CallSnapshot announced, IReadOnlyList<CallSeatChange> changes) = Assert.Single(kit.Hints.Published.Skip(before));
        Assert.Equal((created.Value!.Call.Id, "media-1"), (announced.CallId, announced.MediaNode));
        Assert.All(changes, static c => Assert.Null(c.From));
    }

    [RequiresSqlServerFact]
    public async Task A_meeting_left_unplaced_is_placed_and_announced_by_the_next_join_before_its_seat()
    {
        var kit = new CallTestKit(fixture);
        CallRequests requests = Requests(kit);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        Guid outsider = (await fixture.CreateUsersAsync(1, Prefix(), Ct))[0];
        DateTime now = kit.Transitions.Now();

        // A conversation meeting and a link meeting whose creating requests died between the insert and the placement.
        CallCreateResult? bound = await kit.Store.CreateAsMemberAsync(
            new NewCall(CallKind.Meeting, conversation, people[0], Guid.NewGuid(), Guid.NewGuid(), null, false, null, null, [], now), Ct);
        byte[] secret = new byte[CallContract.LinkSecretBytes];
        secret[0] = 7;
        CallCreateResult link = await kit.Store.CreateAsync(
            new NewCall(CallKind.Meeting, null, people[0], Guid.NewGuid(), Guid.NewGuid(), null, false, null, secret, [], now), Ct);

        var joins = new (Guid CallId, Guid User, object Body)[]
        {
            (bound!.Call.CallId, people[1], new { requestId = Guid.NewGuid() }),
            (link.Call.CallId, outsider, new { requestId = Guid.NewGuid(), secret = Base64Url.EncodeToString(secret) }),
        };
        foreach ((Guid callId, Guid user, object body) in joins)
        {
            Assert.Null((await kit.Store.ReadAsync(callId, Ct))!.MediaNode);
            int before = kit.Hints.Published.Count;
            IResult joined = (await requests.JoinAsync(callId.ToString("D"), Principal(user), Body(body), Ct)).Result;
            Assert.IsType<Ok<CallJoinResponse>>(joined);

            // The first hint is the created call's, with its placement; the seat's own hint follows it.
            (CallSnapshot first, IReadOnlyList<CallSeatChange> changes) = kit.Hints.Published.Skip(before).First();
            Assert.Equal((callId, "media-1"), (first.CallId, first.MediaNode));
            Assert.All(changes, static c => Assert.Null(c.From));
            Assert.Equal(CallParticipantState.Joined, (await kit.Store.ReadAsync(callId, Ct))!.SeatOf(user)!.State);
        }
    }

    private CallRequests Requests(CallTestKit kit)
    {
        var requests = new CallRequests(
            kit.Store,
            kit.Store,
            kit.Transitions,
            Options.Create(new MediaOptions { Nodes = [new MediaNodeOptions { Name = "media-1", Url = "http://127.0.0.1:1" }] }),
            fixture.Clock,
            NullLogger<CallRequests>.Instance);
        using ServiceProvider services = new ServiceCollection().AddSingleton(fixture.Resolve<SqlConnectionSource>()).BuildServiceProvider();
        return requests.WithMeetings(services);
    }

    private static string Prefix() => "mplace-" + Guid.NewGuid().ToString("N")[..6] + "-";

    private static SessionPrincipal Principal(Guid user) => new(Guid.NewGuid(), user, "corp.example", null, "test", false);

    private static DefaultHttpContext Body(object body)
    {
        var context = new DefaultHttpContext();
        byte[] json = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(body));
        context.Request.Body = new MemoryStream(json);
        context.Request.ContentLength = json.Length;
        context.Request.ContentType = "application/json";
        return context;
    }
}
