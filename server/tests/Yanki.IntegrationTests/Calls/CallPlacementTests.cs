using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Server.Endpoints.Calls;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-finish; P20; docs/protocol.md, the start's 503 row and the rule after the endpoints' table): a call is
/// announced only once its room is placed. A start whose placement fails ends its call FAILED, told to nobody and without
/// a card; a call left unplaced by a start's request that died is placed and announced by the next request that needs it,
/// never announced in between. The card's trigger is told of such an end with the call's placement null: it decides that no
/// card is due (m5-calls-jobs' card writer records that on the call's row). The routes' bodies run against real SQL with the media stand-in.
/// </summary>
public sealed class CallPlacementTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    public enum Failure
    {
        NoNode,
        Throws,
    }

    public enum Actor
    {
        CallersRepeatedStart,
        OtherMembersStart,
        Accept,
    }

    [RequiresSqlServerTheory]
    [InlineData(Failure.NoNode)]
    [InlineData(Failure.Throws)]
    public async Task A_start_whose_room_cannot_be_placed_rings_nobody_leaves_no_card_and_the_conversation_can_call_again(Failure failure)
    {
        var kit = new CallTestKit(fixture);
        CallRequests requests = Requests(kit);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        (Guid alice, Guid bob) = (people[0], people[1]);
        kit.Rooms.FailPlacement = failure == Failure.NoNode;
        kit.Rooms.ThrowOnPlacement = failure == Failure.Throws;

        // The node looks healthy, the placement fails: 503, and the call row exists ended FAILED, never placed.
        Guid request = Guid.NewGuid();
        IResult failed = (await StartAsync(requests, conversation, alice, request)).Result;
        Assert.Equal((503, "media_unavailable"), Problem(failed));
        Guid callId = await LastCallAsync(conversation);
        CallSnapshot stored = (await kit.Store.ReadAsync(callId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Failed, (string?)null), (stored.State, stored.Outcome, stored.MediaNode));

        // Nobody was told while it lived (the only hint is its end), nobody saw it in a list; the card's trigger sees the
        // missing placement that tells it no card is due.
        Assert.All(kit.Hints.Published, h => Assert.Equal(CallState.Ended, h.Call.State));
        Assert.Empty(kit.Hints.Announced);
        CallSnapshot told = Assert.Single(kit.Ended.Told);
        Assert.Equal((callId, (string?)null), (told.CallId, told.MediaNode));

        // The same request again (its 503 was lost): the call that request made has ended, 409 call_ended; nothing placed.
        int creates = kit.Rooms.Calls.Count(static c => c.StartsWith("create", StringComparison.Ordinal));
        Assert.Equal((409, "call_ended"), Problem((await StartAsync(requests, conversation, alice, request)).Result));
        Assert.Equal(creates, kit.Rooms.Calls.Count(static c => c.StartsWith("create", StringComparison.Ordinal)));

        // The media side answers again: a new start works at once, and its hints follow the placement.
        kit.Rooms.FailPlacement = false;
        kit.Rooms.ThrowOnPlacement = false;
        int before = kit.Hints.Published.Count;
        Assert.IsType<Created<CallJoinResponse>>((await StartAsync(requests, conversation, alice, Guid.NewGuid())).Result);
        (CallSnapshot announced, IReadOnlyList<CallSeatChange> changes) = kit.Hints.Published.Skip(before).First();
        Assert.Equal(CallState.Ringing, announced.State);
        Assert.Equal("media-1", announced.MediaNode);
        Assert.All(changes, static c => Assert.Null(c.From));
        Assert.Single(await kit.Store.ReadLiveCallsForUserAsync(bob, Ct));
    }

    [RequiresSqlServerTheory]
    [InlineData(Actor.CallersRepeatedStart)]
    [InlineData(Actor.OtherMembersStart)]
    [InlineData(Actor.Accept)]
    public async Task A_call_left_unplaced_by_a_dead_start_is_announced_by_nobody_until_the_next_request_places_it(Actor actor)
    {
        var kit = new CallTestKit(fixture);
        CallRequests requests = Requests(kit);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(2, Ct);
        (Guid alice, Guid bob) = (people[0], people[1]);
        (CallSnapshot call, Guid request) = await DeadStartAsync(kit, conversation, alice, bob);

        // Rows exist and ring, but no list shows the call and no hint went out.
        Assert.Empty(await kit.Store.ReadLiveCallsForUserAsync(bob, Ct));
        Assert.Empty(await kit.Store.ReadLiveCallsForUserAsync(alice, Ct));

        IResult answer = actor switch
        {
            Actor.CallersRepeatedStart => (await StartAsync(requests, conversation, alice, request)).Result,
            Actor.OtherMembersStart => (await StartAsync(requests, conversation, bob, Guid.NewGuid())).Result,
            _ => (await requests.AcceptAsync(call.CallId.ToString("D"), Principal(bob), Body(new { requestId = Guid.NewGuid() }), Ct)).Result,
        };
        Assert.Equal(200, ((IStatusCodeHttpResult)answer).StatusCode ?? 0);

        // The request placed the room and announced the call (a created call's hints) before any hint of its own write.
        CallSnapshot stored = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal("media-1", stored.MediaNode);
        (CallSnapshot first, IReadOnlyList<CallSeatChange> changes) = kit.Hints.Published.First();
        Assert.Equal((CallState.Ringing, "media-1"), (first.State, first.MediaNode));
        Assert.All(changes, static c => Assert.Null(c.From));
        Assert.All(kit.Hints.Published, static h => Assert.NotNull(h.Call.MediaNode));
        Assert.Equal(actor == Actor.CallersRepeatedStart ? CallState.Ringing : CallState.Active, stored.State);
        Assert.Single(await kit.Store.ReadLiveCallsForUserAsync(bob, Ct));
    }

    [RequiresSqlServerFact]
    public async Task An_unplaced_call_ends_by_its_deadline_or_by_a_failed_placement_without_a_card_or_a_ring()
    {
        var kit = new CallTestKit(fixture);
        CallRequests requests = Requests(kit);
        (Guid conversation, Guid[] people) = await kit.GroupAsync(3, Ct);
        (Guid alice, Guid bob, Guid carol) = (people[0], people[1], people[2]);

        // A repeated start that cannot place it ends it FAILED (503), like the start itself would have.
        (CallSnapshot first, Guid request) = await DeadStartAsync(kit, conversation, alice, bob);
        kit.Rooms.FailPlacement = true;
        Assert.Equal((503, "media_unavailable"), Problem((await StartAsync(requests, conversation, alice, request)).Result));
        Assert.Equal((CallState.Ended, CallOutcome.Failed), await StateAsync(kit, first.CallId));
        kit.Rooms.FailPlacement = false;

        // Nobody comes: the deadline's event ends it (applied here by hand: which job applies it to an unplaced call is
        // open for the lead), MISSED rows, but no card is due. A start of the caller's request after the deadline does not
        // place it: the call is rung out and answered 409.
        (CallSnapshot second, Guid secondRequest) = await DeadStartAsync(kit, conversation, carol, bob);
        fixture.Clock.Advance(second.RingDeadline!.Value - kit.Transitions.Now() + TimeSpan.FromMilliseconds(1));
        int creates = kit.Rooms.Calls.Count(static c => c.StartsWith("create", StringComparison.Ordinal));
        Assert.Equal((409, "call_ended"), Problem((await StartAsync(requests, conversation, carol, secondRequest)).Result));
        await kit.Transitions.RunAsync(second.CallId, static _ => new CallRingTimeoutEvent(), Ct);
        Assert.Equal((CallState.Ended, CallOutcome.Missed), await StateAsync(kit, second.CallId));
        Assert.Equal(creates, kit.Rooms.Calls.Count(static c => c.StartsWith("create", StringComparison.Ordinal)));

        Assert.Equal([first.CallId, second.CallId], kit.Ended.Told.Select(static t => t.CallId));
        Assert.All(kit.Ended.Told, static t => Assert.Null(t.MediaNode));
        Assert.All(kit.Hints.Published, static h => Assert.Equal((CallState.Ended, (string?)null), (h.Call.State, h.Call.MediaNode)));
        Assert.Empty(kit.Hints.Announced);
    }

    /// <summary>A start whose request died after the insert and before the placement: the row as the insert left it.</summary>
    private static async Task<(CallSnapshot Call, Guid Request)> DeadStartAsync(CallTestKit kit, Guid conversation, Guid caller, Guid rung)
    {
        Guid request = Guid.NewGuid();
        DateTime now = kit.Transitions.Now();
        CallCreateResult? created = await kit.Store.CreateAsMemberAsync(
            new NewCall(CallKind.Direct, conversation, caller, request, Guid.NewGuid(), now.AddSeconds(30), false, null, null, [rung], now),
            Ct);
        Assert.Equal(CallCreateKind.Created, created!.Kind);
        Assert.Null(created.Call.MediaNode);
        return (created.Call, request);
    }

    private CallRequests Requests(CallTestKit kit) => new(
        kit.Store,
        kit.Store,
        kit.Transitions,
        Options.Create(new MediaOptions { Nodes = [new MediaNodeOptions { Name = "media-1", Url = "http://127.0.0.1:1" }] }),
        fixture.Clock,
        NullLogger<CallRequests>.Instance);

    private static Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> StartAsync(CallRequests requests, Guid conversation, Guid user, Guid request) =>
        requests.StartAsync(conversation.ToString("D"), Principal(user), Body(new { requestId = request, mode = "ring" }), Ct);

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

    private static (int Status, string? Code) Problem(IResult result)
    {
        ProblemHttpResult problem = Assert.IsType<ProblemHttpResult>(result);
        return (problem.StatusCode, problem.ProblemDetails.Extensions.TryGetValue("code", out object? code) ? code as string : null);
    }

    private static async Task<(CallState, CallOutcome)> StateAsync(CallTestKit kit, Guid callId)
    {
        CallSnapshot stored = (await kit.Store.ReadAsync(callId, Ct))!;
        return (stored.State, stored.Outcome);
    }

    private async Task<Guid> LastCallAsync(Guid conversation)
    {
        await using Microsoft.Data.SqlClient.SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(
            "SELECT TOP (1) id FROM dbo.calls WHERE conversation_id = @c ORDER BY started_at DESC, id DESC;", connection);
        command.Parameters.AddWithValue("@c", conversation);
        return (Guid)(await command.ExecuteScalarAsync(Ct))!;
    }
}
