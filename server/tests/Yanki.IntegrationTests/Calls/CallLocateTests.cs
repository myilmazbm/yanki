using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Core.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Data.Calls;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;
using Yanki.Server.CallJobs;
using Yanki.Server.Endpoints.Calls;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-jobs-finish; P29, "where is my call" half): <c>POST /api/v1/calls/{id}/locate</c>'s body against the fake
/// LiveKit (two nodes, the product's media module, real SQL, the fake clock): a node that restarted between two probes
/// (healthy, its rooms gone) gets the call's room again from the first locate and every client is sent to one place; a
/// burst of locates costs the node one query; a node that does not answer is no verdict; and the reconciliation and a
/// locate, in either order, leave the same state.
/// </summary>
public sealed class CallLocateTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task After_a_quick_restart_the_first_locate_makes_the_room_again_and_every_client_gets_the_same_place()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (CallSnapshot meeting, Guid[] people, Guid[] requests, Guid[] sessions) = await MeetingOfAsync(kit, 10);
        FakeLiveKitNode node = NodeOf(kit, meeting);

        // The call's node restarts between two probes: still healthy here, its rooms gone.
        node.Die();
        node.Revive();
        Assert.Empty(node.Rooms);
        int queries = Queries(node);

        CallRequests requests1 = Requests(kit);
        Results<Ok<CallJoinResponse>, ProblemHttpResult>[] answers = await Task.WhenAll(
            Enumerable.Range(0, people.Length).Select(i => LocateAsync(requests1, meeting.CallId, people[i], sessions[i], requests[i])));

        CallSnapshot after = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal(CallState.Active, after.State);
        Assert.NotEqual(Placement(meeting), Placement(after));
        string[] urls = [.. answers.Select(a => Assert.IsType<Ok<CallJoinResponse>>(a.Result).Value!.Media.Url)];
        Assert.Single(urls.Distinct(StringComparer.Ordinal));
        Assert.EndsWith("/" + after.MediaNode, urls[0], StringComparison.Ordinal);
        AssertOneRoom(kit, after);

        // One query for the whole burst (the room service's listing by name), and the clients can join the room.
        Assert.Equal(queries + 1, Queries(node));
        MediaSeat seat = await kit.Rooms.IssueSeatAsync(new MediaRoomRef(after.MediaNode!, after.MediaRoomId!, after.CallId), people[1], MediaGrants.For(CallParticipantRole.Participant), Ct);
        Assert.True((await NodeOf(kit, after).JoinAsync(seat.Token)).Joined);
    }

    [RequiresSqlServerFact]
    public async Task Ten_locates_within_the_remembered_window_cost_the_node_one_query()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (CallSnapshot meeting, Guid[] people, Guid[] requests, Guid[] sessions) = await MeetingOfAsync(kit, 2);
        FakeLiveKitNode node = NodeOf(kit, meeting);
        CallRequests calls = Requests(kit);
        int queries = Queries(node);

        for (int i = 0; i < 10; i++)
        {
            Assert.IsType<Ok<CallJoinResponse>>((await LocateAsync(calls, meeting.CallId, people[i % 2], sessions[i % 2], requests[i % 2])).Result);
        }

        Assert.Equal(queries + 1, Queries(node));

        // Past the window, the next locate asks again.
        fixture.Clock.Advance(CallRoomCheck.Remember);
        Assert.IsType<Ok<CallJoinResponse>>((await LocateAsync(calls, meeting.CallId, people[0], sessions[0], requests[0])).Result);
        Assert.Equal(queries + 2, Queries(node));
        Assert.Equal((meeting.MediaNode, meeting.MediaRoomId), Placement((await kit.Store.ReadAsync(meeting.CallId, Ct))!));
    }

    [RequiresSqlServerFact]
    public async Task A_node_that_does_not_answer_is_not_a_missing_room()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (CallSnapshot meeting, Guid[] people, Guid[] requests, Guid[] sessions) = await MeetingOfAsync(kit, 2);
        FakeLiveKitNode node = NodeOf(kit, meeting);

        // Dead since the last probe, still healthy here: the locate answers as before P29 (the recorded place), and nothing
        // is moved, made or ended for it; the probe's verdict moves the room (T6).
        node.Die();
        Results<Ok<CallJoinResponse>, ProblemHttpResult> answer = await LocateAsync(Requests(kit), meeting.CallId, people[1], sessions[1], requests[1]);
        Assert.EndsWith("/" + meeting.MediaNode, Assert.IsType<Ok<CallJoinResponse>>(answer.Result).Value!.Media.Url, StringComparison.Ordinal);
        CallSnapshot after = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal((CallState.Active, meeting.MediaNode, meeting.MediaRoomId), (after.State, after.MediaNode, after.MediaRoomId));
        Assert.DoesNotContain(OtherOf(kit, node).Rooms, r => r.Name == MediaNames.RoomName(meeting.CallId));
    }

    [RequiresSqlServerFact]
    public async Task A_slow_node_holds_a_locate_no_longer_than_the_query_limit_and_its_answer_is_remembered_from_the_end()
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (CallSnapshot meeting, Guid[] people, Guid[] requests, Guid[] sessions) = await MeetingOfAsync(kit, 2);
        FakeLiveKitNode node = NodeOf(kit, meeting);
        CallRequests calls = Requests(kit);
        int queries = Queries(node);

        // The node takes as long as the whole remembered window to answer the room's query: past the query limit the
        // locate gives up waiting (no verdict) and answers with the recorded place, without the room service's retry.
        node.BeforeAnswer = async (method, token) =>
        {
            if (method == "ListRooms")
            {
                fixture.Clock.Advance(CallRoomCheck.Remember);
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        Results<Ok<CallJoinResponse>, ProblemHttpResult> answer = await LocateAsync(calls, meeting.CallId, people[1], sessions[1], requests[1]);
        node.BeforeAnswer = null;
        Assert.EndsWith("/" + meeting.MediaNode, Assert.IsType<Ok<CallJoinResponse>>(answer.Result).Value!.Media.Url, StringComparison.Ordinal);
        Assert.Equal(queries + 1, Queries(node));

        // The window counts from the run's end, not its start: the next locate is answered without a query.
        Assert.IsType<Ok<CallJoinResponse>>((await LocateAsync(calls, meeting.CallId, people[0], sessions[0], requests[0])).Result);
        Assert.Equal(queries + 1, Queries(node));
        Assert.Equal((meeting.MediaNode, meeting.MediaRoomId), Placement((await kit.Store.ReadAsync(meeting.CallId, Ct))!));
    }

    [RequiresSqlServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_reconciliation_and_a_locate_in_either_order_leave_one_room_where_the_call_says(bool reconcileFirst)
    {
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (CallSnapshot meeting, Guid[] people, Guid[] requests, Guid[] sessions) = await MeetingOfAsync(kit, 2);
        FakeLiveKitNode node = NodeOf(kit, meeting);
        node.Die();
        node.Revive();
        CallRequests calls = Requests(kit);

        Results<Ok<CallJoinResponse>, ProblemHttpResult> answer;
        if (reconcileFirst)
        {
            await kit.Reconcile.PassAsync(new HashSet<string>(), Ct);
            answer = await LocateAsync(calls, meeting.CallId, people[1], sessions[1], requests[1]);
        }
        else
        {
            answer = await LocateAsync(calls, meeting.CallId, people[1], sessions[1], requests[1]);
            await kit.Reconcile.PassAsync(new HashSet<string>(), Ct);
        }

        // The same end state: the call goes on, on the other node (the one that lost the room is avoided while another is
        // healthy), with one room, the one the client was sent to; nobody's seat was ended for the missing room.
        CallSnapshot after = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal((CallState.Active, OtherOf(kit, node).Name), (after.State, after.MediaNode));
        Assert.All(after.Participants, s => Assert.Equal(CallParticipantState.Joined, s.State));
        Assert.EndsWith("/" + after.MediaNode, Assert.IsType<Ok<CallJoinResponse>>(answer.Result).Value!.Media.Url, StringComparison.Ordinal);
        AssertOneRoom(kit, after);
    }

    [RequiresSqlServerFact]
    public async Task A_move_made_by_a_request_is_logged_and_counted_as_the_reconciliations_and_a_locate_that_moves_nothing_says_nothing()
    {
        // m5-admin-media (b): the request's own placement step says a move as the shared one does (5307 there, 5020 here;
        // yanki.media.placements{result=moved} both). Nothing is said or counted for a locate that finds the call in place.
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        (CallSnapshot meeting, Guid[] people, Guid[] requests, Guid[] sessions) = await MeetingOfAsync(kit, 2);
        var log = new EventRecorder<CallRequests>();
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        IMeterFactory factory = meters.GetRequiredService<IMeterFactory>();
        using var metrics = new LiveKitMetrics(
            factory,
            new MediaNodeRegistry(Options.Create(new MediaOptions()), TimeProvider.System, NullLogger<MediaNodeRegistry>.Instance));
        var moved = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == factory && instrument.Name == LiveKitMetrics.Placements)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                moved.Add((string)tag.Value!);
            }
        });
        listener.Start();
        CallRequests calls = Requests(kit, log, metrics);

        Assert.IsType<Ok<CallJoinResponse>>((await LocateAsync(calls, meeting.CallId, people[0], sessions[0], requests[0])).Result);
        Assert.Empty(log.Events);
        Assert.Empty(moved);

        // The call's node stops answering: the next locate moves the room; the other person's locate takes that place.
        FakeLiveKitNode node = NodeOf(kit, meeting);
        node.Die();
        await kit.ProbeAsync(2);
        Assert.IsType<Ok<CallJoinResponse>>((await LocateAsync(calls, meeting.CallId, people[1], sessions[1], requests[1])).Result);
        Assert.IsType<Ok<CallJoinResponse>>((await LocateAsync(calls, meeting.CallId, people[0], sessions[0], requests[0])).Result);

        CallSnapshot after = (await kit.Store.ReadAsync(meeting.CallId, Ct))!;
        Assert.Equal(OtherOf(kit, node).Name, after.MediaNode);
        (int id, string text) = Assert.Single(log.Events);
        Assert.Equal(CallRequestsLog.RoomMovedId, id);
        Assert.Equal($"Call {meeting.CallId}'s room moved from media node {node.Name} to {after.MediaNode} by a request.", text);
        Assert.Equal(["moved"], moved);
    }

    /// <summary>A meeting placed by the media module with <paramref name="count"/> seated people (the host first).</summary>
    private static async Task<(CallSnapshot Meeting, Guid[] People, Guid[] Requests, Guid[] Sessions)> MeetingOfAsync(CallJobsKit kit, int count)
    {
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(count, Ct);
        CallSnapshot meeting = await kit.MeetingAsync(conversation, people[0], sessions[0], Ct);
        var requests = new Guid[count];
        for (int i = 0; i < count; i++)
        {
            requests[i] = Guid.NewGuid();
            await kit.ActAsync(meeting, people[i], new CallJoinEvent(people[i], requests[i], sessions[i]), Ct);
        }

        return ((await kit.Store.ReadAsync(meeting.CallId, Ct))!, people, requests, sessions);
    }

    internal static CallRequests Requests(CallJobsKit kit, ILogger<CallRequests>? logger = null, LiveKitMetrics? metrics = null)
    {
        MediaOptions media = kit.Get<IOptions<MediaOptions>>().Value;
        media.CallRequestsPerSecond = 1_000;
        media.CallRequestBurst = 1_000;
        return new CallRequests(
            kit.Get<ICallAccessStore>(), kit.Store, kit.Transitions, Options.Create(media), kit.Fixture.Clock, logger ?? NullLogger<CallRequests>.Instance, metrics);
    }

    internal static async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> LocateAsync(CallRequests requests, Guid callId, Guid user, Guid session, Guid requestId)
    {
        var context = new DefaultHttpContext();
        byte[] body = Encoding.UTF8.GetBytes("{\"requestId\":\"" + requestId.ToString("D") + "\"}");
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        context.Request.ContentType = "application/json";
        var principal = new SessionPrincipal(session, user, "corp.example", null, "test", false);
        return await requests.LocateAsync(callId.ToString("D"), principal, context, Ct);
    }

    /// <summary>The node's room listings so far (the single-room query is one; a health probe may make others).</summary>
    private static int Queries(FakeLiveKitNode node) => node.Calls.Count(c => c == "ListRooms");

    private static FakeLiveKitNode NodeOf(CallJobsKit kit, CallSnapshot call) => call.MediaNode == kit.A!.Name ? kit.A : kit.B!;

    private static FakeLiveKitNode OtherOf(CallJobsKit kit, FakeLiveKitNode node) => node == kit.A ? kit.B! : kit.A!;

    private static (string? Node, string? Room) Placement(CallSnapshot call) => (call.MediaNode, call.MediaRoomId);

    /// <summary>The call's room exists on exactly one node, the recorded one, with the recorded id.</summary>
    private static void AssertOneRoom(CallJobsKit kit, CallSnapshot call)
    {
        string name = MediaNames.RoomName(call.CallId);
        var rooms = new[] { kit.A!, kit.B! }.SelectMany(n => n.Rooms.Where(r => r.Name == name).Select(r => (n.Name, r.Sid))).ToArray();
        Assert.Equal([(call.MediaNode!, call.MediaRoomId!)], rooms);
    }

    /// <summary>The event ids and texts a logger was given.</summary>
    private sealed class EventRecorder<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(int Id, string Text)> _events = new();

        public IReadOnlyCollection<(int Id, string Text)> Events => _events;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _events.Enqueue((eventId.Id, formatter(state, exception)));
    }
}
