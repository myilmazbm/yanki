using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Data.Calls;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.SignIn;
using Yanki.IntegrationTests.Integration;
using Yanki.IntegrationTests.Media;
using Yanki.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;
using Yanki.Media.Webhook;
using Yanki.Server.Endpoints.Calls;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-meetings): meetings through a real composition root of <c>yanki.exe</c> (one <see cref="SeamCluster"/> node:
/// real Kestrel, real SQL), the call module added as <c>Modules.cs</c> will add it, and m5-livekit's media module over the
/// fake LiveKit (rooms, tokens and their grants, mute, permissions, removal with revocation; no webhooks of its own: the
/// tests hand the webhook's events to its dispatcher). The participant limit is three seats.
/// </summary>
public sealed class MeetingTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>, IAsyncLifetime, IDisposable
{
    private const string NodeName = "meet-media";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(120);
    private static readonly MediaNodeKey Key = new("APImeet", "meeting-media-secret-0123456789abcdef0123456789");

    private readonly FakeLiveKit _livekit = new();
    private readonly SemaphoreSlim _start = new(1, 1);
    private readonly Dictionary<HttpClient, Guid> _users = [];
    private readonly CapturingLoggerProvider _logs = new();
    private FakeLiveKitNode? _node;
    private SeamCluster? _cluster;

    private FakeLiveKitNode Node => _node ?? throw new InvalidOperationException("No cluster.");

    private SeamCluster Cluster => _cluster ?? throw new InvalidOperationException("No cluster.");

    private ICallStore Store => Cluster[0].Services.GetRequiredService<ICallStore>();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
        {
            await _cluster.DisposeAsync();
        }
    }

    public void Dispose()
    {
        _livekit.Dispose();
        _start.Dispose();
        _logs.Dispose();
    }

    [Fact]
    public void The_call_module_refuses_to_register_before_the_nodes_event_sink()
    {
        // P19 wraps the node's event sink; without one (AddYankiCalls before AddYankiRealtime) it would silently not run.
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddYankiCalls());
        Assert.Contains("AddYankiRealtime", refused.Message, StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task A_link_meetings_secret_admits_and_wrong_unknown_removed_and_ended_answer_as_the_protocol_says()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        (HttpClient host, HttpClient dave, HttpClient erin) = await ClientsAsync(ct);
        using (host)
        using (dave)
        using (erin)
        {
            Guid hostRequest = Guid.NewGuid();
            Answer created = await SendAsync(host, "POST", "/api/v1/meetings", new { requestId = hostRequest, title = "Planning", webinar = false }, ct);
            Assert.True(created.Status == HttpStatusCode.Created, created.Text);
            Guid callId = created.Call.GetProperty("id").GetGuid();
            string secret = created.Call.GetProperty("secret").GetString()!;
            Assert.Equal(CallContract.LinkSecretLength, secret.Length);
            Assert.Equal(("CALL_KIND_MEETING", "CALL_STATE_ACTIVE", "host", "Planning"), (Str(created.Call, "kind"), Str(created.Call, "state"), Str(created.Call.GetProperty("seat"), "role"), Str(created.Call, "title")));
            Assert.False(created.Call.TryGetProperty("conversationId", out _));

            // The same request again: the same meeting, the same seat (200).
            Answer repeated = await SendAsync(host, "POST", "/api/v1/meetings", new { requestId = hostRequest }, ct);
            Assert.Equal((HttpStatusCode.OK, callId), (repeated.Status, repeated.Call.GetProperty("id").GetGuid()));

            // A wrong secret, no secret, and the right secret against a call that does not exist: the same 404 body. The
            // person learns nothing of the meeting, not even by reading it.
            string wrong = TamperedSecret(secret);
            Answer[] refused =
            [
                await SendAsync(dave, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret = wrong }, ct),
                await SendAsync(dave, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid() }, ct),
                await SendAsync(dave, "POST", $"/api/v1/calls/{Guid.CreateVersion7():D}/join", new { requestId = Guid.NewGuid(), secret }, ct),
                await SendAsync(dave, "GET", $"/api/v1/calls/{callId:D}", null, ct),
            ];
            Assert.All(refused, a => Assert.Equal((HttpStatusCode.NotFound, refused[0].Text), (a.Status, a.Text)));

            // The right secret: a participant's seat, a token LiveKit admits, and the secret now that dave is inside.
            Answer joined = await SendAsync(dave, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct);
            Assert.True(joined.Status == HttpStatusCode.OK, joined.Text);
            Assert.Equal(("participant", secret), (Str(joined.Call.GetProperty("seat"), "role"), Str(joined.Call, "secret")));
            string daveToken = joined.Media.GetProperty("token").GetString()!;
            FakeJoin inRoom = await Node.JoinAsync(daveToken);
            Assert.True(inRoom.Joined, inRoom.Error);

            // Removed: out of the room, both tokens refused by LiveKit, and no new seat by the link, by a new request, or
            // after the meeting ended; the secret is no longer his.
            Guid daveId = UserOf(dave);
            Answer removed = await SendAsync(host, "DELETE", $"/api/v1/calls/{callId:D}/participants/{daveId:D}", null, ct);
            Assert.True(removed.Status == HttpStatusCode.OK, removed.Text);
            Assert.DoesNotContain(Node.Participants(MediaNames.RoomName(callId)), p => p.Identity == daveId.ToString("D"));
            Assert.Equal("invalid token: revoked", (await Node.JoinAsync(daveToken)).Error);
            Assert.Equal("invalid token: revoked", (await Node.JoinAsync(inRoom.RefreshedToken!)).Error);
            CallSeat daveSeat = (await Store.ReadAsync(callId, ct))!.SeatOf(daveId)!;
            Assert.Equal((CallParticipantState.Removed, (Guid?)UserOf(host)), (daveSeat.State, daveSeat.RemovedBy));

            Answer back = await SendAsync(dave, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct);
            Assert.Equal((HttpStatusCode.Forbidden, "call_removed"), (back.Status, back.Code));
            Answer read = await SendAsync(dave, "GET", $"/api/v1/calls/{callId:D}", null, ct);
            Assert.Equal((HttpStatusCode.OK, false), (read.Status, read.Call.TryGetProperty("secret", out _)));

            // The host ends it: the removed person is still told "removed"; a newcomer with the secret is told it ended,
            // and a wrong secret is still the 404 of a meeting that does not exist.
            Answer ended = await SendAsync(host, "POST", $"/api/v1/calls/{callId:D}/end", null, ct);
            Assert.Equal((HttpStatusCode.OK, "CALL_STATE_ENDED"), (ended.Status, Str(ended.Call, "state")));
            Assert.Equal("call_removed", (await SendAsync(dave, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid() }, ct)).Code);
            Answer late = await SendAsync(erin, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct);
            Assert.Equal((HttpStatusCode.Conflict, "call_ended"), (late.Status, late.Code));
            Answer lateWrong = await SendAsync(erin, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret = wrong }, ct);
            Assert.Equal((HttpStatusCode.NotFound, refused[0].Text), (lateWrong.Status, lateWrong.Text));
        }
    }

    [RequiresSqlServerFact]
    public async Task Two_joins_at_the_limit_seat_one_and_a_second_device_of_a_seated_person_takes_the_seat_over()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        (HttpClient host, HttpClient one, HttpClient two) = await ClientsAsync(ct);
        using HttpClient three = Cluster.Http(0, await Cluster.IssueTokenAsync((await fixture.CreateUsersAsync(1, Prefix(), ct))[0], ct));
        using (host)
        using (one)
        using (two)
        {
            Guid firstDevice = Guid.NewGuid();
            Answer created = await SendAsync(host, "POST", "/api/v1/meetings", new { requestId = firstDevice }, ct);
            Guid callId = created.Call.GetProperty("id").GetGuid();
            string secret = Str(created.Call, "secret");
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(one, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct)).Status);

            // Two seats taken, one left: two people at once, one wins; the guarded write decides, not the read.
            Answer[] race = await Task.WhenAll(
                SendAsync(two, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct),
                SendAsync(three, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct));
            Assert.Single(race, a => a.Status == HttpStatusCode.OK);
            Assert.Single(race, a => a.Status == HttpStatusCode.UnprocessableEntity && a.Code == "call_full");
            Assert.Equal(3, (await Store.ReadAsync(callId, ct))!.Participants.Count(p => p.State == CallParticipantState.Joined));

            // The host's second device joins the full meeting: it takes the host's own seat (no extra seat); the first
            // device's "where is my call" is told the seat moved.
            Guid secondDevice = Guid.NewGuid();
            Answer moved = await SendAsync(host, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = secondDevice }, ct);
            Assert.True(moved.Status == HttpStatusCode.OK, moved.Text);
            Assert.Equal((secondDevice, "host"), (moved.Call.GetProperty("seat").GetProperty("requestId").GetGuid(), Str(moved.Call.GetProperty("seat"), "role")));
            Answer stale = await SendAsync(host, "POST", $"/api/v1/calls/{callId:D}/locate", new { requestId = firstDevice }, ct);
            Assert.Equal((HttpStatusCode.Conflict, "seat_moved"), (stale.Status, stale.Code));
            Assert.Equal(3, (await Store.ReadAsync(callId, ct))!.Participants.Count(p => p.State == CallParticipantState.Joined));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_conversation_meeting_seats_members_only_and_whoever_leaves_the_conversation_leaves_the_call()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        await EnsureClusterAsync(ct);
        Guid[] users = await fixture.CreateUsersAsync(3, Prefix(), ct);
        (Guid alice, Guid bob, Guid dave) = (users[0], users[1], users[2]);
        string aliceToken = await Cluster.IssueTokenAsync(alice, ct);
        using HttpClient aliceHttp = Cluster.Http(0, aliceToken);
        using HttpClient bobHttp = Cluster.Http(0, await Cluster.IssueTokenAsync(bob, ct));
        using HttpClient daveHttp = Cluster.Http(0, await Cluster.IssueTokenAsync(dave, ct));
        Guid conversation = await Cluster.CreateGroupAsync(0, aliceToken, [bob], ct);

        Answer started = await SendAsync(aliceHttp, "POST", $"/api/v1/conversations/{conversation:D}/calls", new { requestId = Guid.NewGuid(), mode = "meeting" }, ct);
        Assert.True(started.Status == HttpStatusCode.Created, started.Text);
        Guid callId = started.Call.GetProperty("id").GetGuid();
        Assert.False(started.Call.TryGetProperty("secret", out _));

        // A member joins without being rung; a person who is not a member cannot, with or without a secret.
        Answer joined = await SendAsync(bobHttp, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid() }, ct);
        Assert.True(joined.Status == HttpStatusCode.OK, joined.Text);
        Assert.Equal("participant", Str(joined.Call.GetProperty("seat"), "role"));
        string bobToken = joined.Media.GetProperty("token").GetString()!;
        Assert.True((await Node.JoinAsync(bobToken)).Joined);
        string anySecret = new('A', CallContract.LinkSecretLength);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(daveHttp, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret = anySecret }, ct)).Status);

        // bob is removed from the group (P19, corrected): the membership step's queue takes him out of the call as a leave
        // (left, not removed), out of the room with the revocation (the token he holds opens nothing); the join refuses
        // him because he is not a member.
        using HttpResponseMessage dropped = await aliceHttp.DeleteAsync(new Uri($"/api/v1/conversations/{conversation:D}/members/{bob:D}", UriKind.Relative), ct);
        Assert.True(dropped.IsSuccessStatusCode, $"remove member: {(int)dropped.StatusCode}");
        CallSeat bobSeat = await WaitAsync(callId, bob, c => c.SeatOf(bob)?.State == CallParticipantState.Left, ct);
        Assert.Null(bobSeat.RemovedBy);
        Assert.DoesNotContain(Node.Participants(MediaNames.RoomName(callId)), p => p.Identity == bob.ToString("D"));
        Assert.Equal("invalid token: revoked", (await Node.JoinAsync(bobToken)).Error);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(bobHttp, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid() }, ct)).Status);
        Assert.Equal(CallState.Active, (await Store.ReadAsync(callId, ct))!.State);

        // Added back while the meeting lives, he joins it again.
        using HttpResponseMessage readded = await aliceHttp.PostAsJsonAsync(new Uri($"/api/v1/conversations/{conversation:D}/members", UriKind.Relative), new { userIds = new[] { bob } }, ct);
        Assert.True(readded.IsSuccessStatusCode, $"add member: {(int)readded.StatusCode}");
        Answer again = await SendAsync(bobHttp, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid() }, ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Text);
    }

    [RequiresSqlServerFact]
    public async Task The_controls_follow_the_roles_and_a_cohost_demoted_during_a_removal_is_refused()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        (HttpClient host, HttpClient one, HttpClient two) = await ClientsAsync(ct);
        using (host)
        using (one)
        using (two)
        {
            (Guid callId, Guid hostId, Guid oneId, Guid twoId, string twoToken) = await MeetingOfThreeAsync(host, one, two, webinar: false, ct);
            Assert.True((await Node.JoinAsync(twoToken, publishMicrophone: true)).Joined);
            string call = $"/api/v1/calls/{callId:D}";

            // A participant has no control; nobody controls the host or themselves.
            foreach ((string method, string path, object? body) in Controls(call, twoId))
            {
                Answer refused = await SendAsync(one, method, path, body, ct);
                Assert.True(refused.Status == HttpStatusCode.Forbidden, $"{method} {path}: {(int)refused.Status}");
            }

            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, "DELETE", $"{call}/participants/{hostId:D}", null, ct)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(host, "PUT", $"{call}/participants/{hostId:D}/cohost", new { cohost = true }, ct)).Status);

            // A co-host mutes (LiveKit's microphone, no state of ours) and may remove, but not touch the host or the roles.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{oneId:D}/cohost", new { cohost = true }, ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(one, "POST", $"{call}/participants/{twoId:D}/mute", null, ct)).Status);
            Assert.True(Node.MicrophoneMuted(MediaNames.RoomName(callId), twoId.ToString("D")));
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(one, "PUT", $"{call}/participants/{twoId:D}/cohost", new { cohost = true }, ct)).Status);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(one, "DELETE", $"{call}/participants/{hostId:D}", null, ct)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(one, "DELETE", $"{call}/participants/{Guid.NewGuid():D}", null, ct)).Status);

            // The race: the co-host's removal was decided on a snapshot where it was a co-host; the host's demotion
            // commits first; the removal's guarded write loses, is decided again on the new row and refused.
            CallSnapshot basis = (await Store.ReadAsync(callId, ct))!;
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{oneId:D}/cohost", new { cohost = false }, ct)).Status);
            CallTransitionResult raced = await Cluster[0].Services.GetRequiredService<CallTransitions>()
                .RunAsync(basis, _ => new CallRemoveEvent(oneId, twoId), actor: oneId, veto: null, ct);
            Assert.Equal((CallAnswer.NotAllowed, false), (raced.Answer, raced.Applied));
            Assert.Equal(CallParticipantState.Joined, (await Store.ReadAsync(callId, ct))!.SeatOf(twoId)!.State);
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(one, "POST", $"{call}/end", null, ct)).Status);

            // A co-host again ends the meeting for everyone (P14).
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{oneId:D}/cohost", new { cohost = true }, ct)).Status);
            Answer ended = await SendAsync(one, "POST", $"{call}/end", null, ct);
            Assert.Equal(("CALL_STATE_ENDED", "CALL_OUTCOME_COMPLETED"), (Str(ended.Call, "state"), Str(ended.Call, "outcome")));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_cohost_made_and_unmade_is_told_through_their_own_media_connection()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        (HttpClient host, HttpClient one, HttpClient two) = await ClientsAsync(ct);
        using (host)
        using (one)
        using (two)
        {
            (Guid callId, _, Guid oneId, Guid twoId, string twoToken) = await MeetingOfThreeAsync(host, one, two, webinar: false, ct);
            Assert.True((await Node.JoinAsync(twoToken, publishMicrophone: true)).Joined);
            string call = $"/api/v1/calls/{callId:D}";
            string room = MediaNames.RoomName(callId);
            string identity = twoId.ToString("D");
            Assert.Equal(string.Empty, Node.Metadata(room, identity));

            // P50: after the commit the person's own participant carries the role's name and the call's version at the change
            // (P53); what they may do is unchanged.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{twoId:D}/cohost", new { cohost = true }, ct)).Status);
            string madeSignal = Node.Metadata(room, identity)!;
            Assert.Equal($"cohost:{(await Store.ReadAsync(callId, ct))!.Version}", madeSignal);
            Assert.True(Node.Participants(room).Single(p => p.Identity == identity).CanPublish);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{twoId:D}/cohost", new { cohost = false }, ct)).Status);
            Assert.Equal($"participant:{(await Store.ReadAsync(callId, ct))!.Version}", Node.Metadata(room, identity));

            // P53: two changes that end at the same role still write two different values (the library reports only a change,
            // and LiveKit may hold the same role from a write that arrived out of order).
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{twoId:D}/cohost", new { cohost = true }, ct)).Status);
            string madeAgain = Node.Metadata(room, identity)!;
            Assert.StartsWith("cohost:", madeAgain, StringComparison.Ordinal);
            Assert.NotEqual(madeSignal, madeAgain);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{twoId:D}/cohost", new { cohost = false }, ct)).Status);
            string unmadeAgain = Node.Metadata(room, identity)!;

            // A seated person who is not connected to the media server: the role changes all the same. The signal is lost; the
            // page reads the person's list of calls when its media session connects, the first one too (P53).
            Assert.Null(Node.Metadata(room, oneId.ToString("D")));
            Answer made = await SendAsync(host, "PUT", $"{call}/participants/{oneId:D}/cohost", new { cohost = true }, ct);
            Assert.True(made.Status == HttpStatusCode.OK, made.Text);
            Assert.Equal(CallParticipantRole.Cohost, (await Store.ReadAsync(callId, ct))!.SeatOf(oneId)!.Role);

            // The media server cannot be told: the host's request still succeeds, the role is changed, and the failure is
            // logged once with the seam's event (5000, effect "role"); LiveKit keeps what it had.
            Node.BeforeAnswer = (method, _) => method == "UpdateParticipant"
                ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (test).")
                : Task.CompletedTask;
            Answer unreachable = await SendAsync(host, "PUT", $"{call}/participants/{twoId:D}/cohost", new { cohost = true }, ct);
            Node.BeforeAnswer = null;
            Assert.True(unreachable.Status == HttpStatusCode.OK, unreachable.Text);
            Assert.Equal(CallParticipantRole.Cohost, (await Store.ReadAsync(callId, ct))!.SeatOf(twoId)!.Role);
            Assert.Equal(unmadeAgain, Node.Metadata(room, identity));
            Assert.Single(_logs.Lines, line => line.Contains("[5000]", StringComparison.Ordinal) && line.Contains("Effect=role", StringComparison.Ordinal));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_webinar_viewer_cannot_publish_a_promotion_takes_effect_live_and_a_demoted_cohost_comes_back_as_a_viewer()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        (HttpClient host, HttpClient viewer, HttpClient other) = await ClientsAsync(ct);
        using (host)
        using (viewer)
        using (other)
        {
            Answer created = await SendAsync(host, "POST", "/api/v1/meetings", new { requestId = Guid.NewGuid(), webinar = true }, ct);
            Guid callId = created.Call.GetProperty("id").GetGuid();
            Assert.True(created.Call.GetProperty("webinar").GetBoolean());
            Guid seatRequest = Guid.NewGuid();
            Answer joined = await SendAsync(viewer, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = seatRequest, secret = Str(created.Call, "secret") }, ct);
            Assert.Equal("viewer", Str(joined.Call.GetProperty("seat"), "role"));
            Guid viewerId = UserOf(viewer);
            string room = MediaNames.RoomName(callId);

            // LiveKit itself refuses the viewer's publishing: the token grants no publishing, no data, whatever the page asks.
            string viewerToken = joined.Media.GetProperty("token").GetString()!;
            FakeJoin watching = await Node.JoinAsync(viewerToken, publishMicrophone: true);
            Assert.True(watching.Joined, watching.Error);
            Assert.Equal((false, false, true), (watching.CanPublish, watching.CanPublishData, watching.CanSubscribe));
            await MediaEventAsync(callId, MediaWebhookEvent.ParticipantJoined, viewerId, watching.Sid!, ct);

            // Promoted: the live connection may publish now, without a rejoin.
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"/api/v1/calls/{callId:D}/participants/{viewerId:D}/cohost", new { cohost = true }, ct)).Status);
            Assert.True(Node.Participants(room).Single(p => p.Identity == viewerId.ToString("D")).CanPublish);
            Assert.Equal(string.Empty, Node.Metadata(room, viewerId.ToString("D"))); // the permission tells the page (P50)

            // Demoted (P28): dropped from the room with the revocation, the seat kept for the same request; the dropped
            // connection's leave closes nothing.
            Answer demoted = await SendAsync(host, "PUT", $"/api/v1/calls/{callId:D}/participants/{viewerId:D}/cohost", new { cohost = false }, ct);
            Assert.True(demoted.Status == HttpStatusCode.OK, demoted.Text);
            Assert.DoesNotContain(Node.Participants(room), p => p.Identity == viewerId.ToString("D"));
            Assert.Equal("invalid token: revoked", (await Node.JoinAsync(watching.RefreshedToken!)).Error);
            await MediaEventAsync(callId, MediaWebhookEvent.ParticipantLeft, viewerId, watching.Sid!, ct);
            CallSeat seat = (await Store.ReadAsync(callId, ct))!.SeatOf(viewerId)!;
            Assert.Equal((CallParticipantState.Joined, CallParticipantRole.Viewer, (Guid?)seatRequest, (string?)null), (seat.State, seat.Role, seat.SeatRequestId, seat.MediaSessionId));

            // The client asks where its call is (the revocation covers the second it was written in: a token of a later
            // second gets in) and comes back as a viewer.
            await Task.Delay(TimeSpan.FromMilliseconds(2100), ct);
            Answer located = await SendAsync(viewer, "POST", $"/api/v1/calls/{callId:D}/locate", new { requestId = seatRequest }, ct);
            Assert.True(located.Status == HttpStatusCode.OK, located.Text);
            Assert.Equal("viewer", Str(located.Call.GetProperty("seat"), "role"));
            FakeJoin again = await Node.JoinAsync(located.Media.GetProperty("token").GetString()!, publishMicrophone: true);
            Assert.True(again.Joined, again.Error);
            Assert.False(again.CanPublish);
        }
    }

    [RequiresSqlServerFact]
    public async Task With_LiveKit_down_the_controls_answer_from_SQL_and_the_meeting_ends_with_its_last_seat_not_its_host()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;
        (HttpClient host, HttpClient one, HttpClient two) = await ClientsAsync(ct);
        using (host)
        using (one)
        using (two)
        {
            (Guid callId, Guid _, Guid oneId, Guid twoId, string twoToken) = await MeetingOfThreeAsync(host, one, two, webinar: false, ct);
            Assert.True((await Node.JoinAsync(twoToken, publishMicrophone: true)).Joined);
            string call = $"/api/v1/calls/{callId:D}";

            Node.Die();
            try
            {
                // Mute has no state of ours to carry out later: 503. Remove and the roles are SQL's: 200, written.
                Answer mute = await SendAsync(host, "POST", $"{call}/participants/{twoId:D}/mute", null, ct);
                Assert.Equal((HttpStatusCode.ServiceUnavailable, "media_unavailable"), (mute.Status, mute.Code));
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "PUT", $"{call}/participants/{oneId:D}/cohost", new { cohost = true }, ct)).Status);
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(host, "DELETE", $"{call}/participants/{twoId:D}", null, ct)).Status);
                CallSnapshot written = (await Store.ReadAsync(callId, ct))!;
                Assert.Equal((CallParticipantRole.Cohost, CallParticipantState.Removed), (written.SeatOf(oneId)!.Role, written.SeatOf(twoId)!.State));
            }
            finally
            {
                Node.Revive(keepState: true);
                await Cluster[0].Services.GetRequiredService<MediaNodeProber>().ProbeAllAsync(ct);
            }

            // The host leaving does not end the meeting; the last seat leaving does.
            Answer hostLeft = await SendAsync(host, "POST", $"{call}/leave", null, ct);
            Assert.Equal("CALL_STATE_ACTIVE", Str(hostLeft.Call, "state"));
            Answer lastLeft = await SendAsync(one, "POST", $"{call}/leave", null, ct);
            Assert.Equal(("CALL_STATE_ENDED", "CALL_OUTCOME_COMPLETED"), (Str(lastLeft.Call, "state"), Str(lastLeft.Call, "outcome")));
        }
    }

    // -------------------------------------------------------------------------------------------------------------------

    private static IEnumerable<(string Method, string Path, object? Body)> Controls(string call, Guid target) =>
    [
        ("POST", $"{call}/participants/{target:D}/mute", null),
        ("DELETE", $"{call}/participants/{target:D}", null),
        ("PUT", $"{call}/participants/{target:D}/cohost", new { cohost = true }),
        ("POST", $"{call}/end", null),
    ];

    /// <summary>A link meeting of <paramref name="host"/> with <paramref name="one"/> and <paramref name="two"/> seated: the call, the three people, two's token.</summary>
    private async Task<(Guid CallId, Guid Host, Guid One, Guid Two, string TwoToken)> MeetingOfThreeAsync(
        HttpClient host,
        HttpClient one,
        HttpClient two,
        bool webinar,
        CancellationToken ct)
    {
        Answer created = await SendAsync(host, "POST", "/api/v1/meetings", new { requestId = Guid.NewGuid(), webinar }, ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Text);
        Guid callId = created.Call.GetProperty("id").GetGuid();
        string secret = Str(created.Call, "secret");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(one, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct)).Status);
        Answer second = await SendAsync(two, "POST", $"/api/v1/calls/{callId:D}/join", new { requestId = Guid.NewGuid(), secret }, ct);
        Assert.Equal(HttpStatusCode.OK, second.Status);
        return (callId, UserOf(host), UserOf(one), UserOf(two), second.Media.GetProperty("token").GetString()!);
    }

    private async Task<(HttpClient, HttpClient, HttpClient)> ClientsAsync(CancellationToken ct)
    {
        await EnsureClusterAsync(ct);
        Guid[] users = await fixture.CreateUsersAsync(3, Prefix(), ct);
        var clients = new HttpClient[3];
        for (int i = 0; i < 3; i++)
        {
            clients[i] = Cluster.Http(0, await Cluster.IssueTokenAsync(users[i], ct));
            _users[clients[i]] = users[i];
        }

        return (clients[0], clients[1], clients[2]);
    }

    private Guid UserOf(HttpClient client) => _users[client];

    private static string Prefix() => "meet-" + Guid.NewGuid().ToString("N")[..6] + "-";

    private async Task EnsureClusterAsync(CancellationToken ct)
    {
        await _start.WaitAsync(ct);
        try
        {
            if (_cluster is not null)
            {
                return;
            }

            FakeLiveKitNode node = _livekit.AddNode(NodeName, Key);
            node.Webhooks = FakeWebhookMode.Lose;
            var keys = new InMemoryKeys();
            keys.Set(NodeName, Key);
            _cluster = await SeamCluster.StartAsync(
                fixture.ConnectionString,
                1,
                services: (_, services) =>
                {
                    services.RemoveAll<LiveKitTransport>();
                    services.AddSingleton(_livekit.Transport());
                    services.RemoveAll<IMediaNodeKeyStore>();
                    services.AddSingleton<IMediaNodeKeyStore>(keys);
                    services.AddYankiCalls();
                    services.AddYankiMedia();
                    // The node logs through Serilog to files; the call transitions' lines are also kept here (5000).
                    services.AddSingleton<ILogger<CallTransitions>>(provider => new TeeLogger<CallTransitions>(
                        new Logger<CallTransitions>(provider.GetRequiredService<ILoggerFactory>()), _logs.CreateLogger(nameof(CallTransitions))));
                },
                settings:
                [
                    $"Yanki:Media:Nodes:0:Name={NodeName}",
                    $"Yanki:Media:Nodes:0:Url={node.Address}",
                    "Yanki:Media:ParticipantLimit=3",
                    "Yanki:Media:RingLimit=2",
                    "Yanki:Media:CallRequestBurst=1000",
                    "Yanki:Media:CallStartBurst=1000",
                    "Yanki:Server:PublicUrl=https://yanki.corp.example",
                ]);
            _node = node;
            await _cluster[0].Services.GetRequiredService<MediaNodeProber>().ProbeAllAsync(ct);
        }
        finally
        {
            _start.Release();
        }
    }

    /// <summary>Hands LiveKit's event for the call's own room to the webhook's dispatcher; returns once the call code returned.</summary>
    private async Task MediaEventAsync(Guid callId, string name, Guid user, string sid, CancellationToken ct)
    {
        CallSnapshot call = (await Store.ReadAsync(callId, ct))!;
        await Cluster[0].Services.GetRequiredService<MediaWebhookDispatcher>().DispatchAsync(
            new MediaWebhookEvent(call.MediaNode!, name, "EV_" + Guid.NewGuid().ToString("N")[..12], MediaNames.RoomName(callId), call.MediaRoomId!, user.ToString("D"), sid),
            ct);
    }

    private async Task<CallSeat> WaitAsync(Guid callId, Guid user, Func<CallSnapshot, bool> done, CancellationToken ct)
    {
        using var within = CancellationTokenSource.CreateLinkedTokenSource(ct);
        within.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            CallSnapshot call = (await Store.ReadAsync(callId, within.Token))!;
            if (done(call))
            {
                return call.SeatOf(user)!;
            }

            await Task.Delay(100, within.Token);
        }
    }

    private static string TamperedSecret(string secret) => (secret[0] == 'A' ? "B" : "A") + secret[1..];

    private static string Str(JsonElement element, string name) => element.GetProperty(name).GetString()!;

    private static async Task<Answer> SendAsync(HttpClient http, string method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using HttpResponseMessage response = await http.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        JsonElement root = text.Length > 0 ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return new Answer(response.StatusCode, text, root);
    }

    private sealed record Answer(HttpStatusCode Status, string Text, JsonElement Root)
    {
        public JsonElement Call => Root.GetProperty("call");

        public JsonElement Media => Root.GetProperty("media");

        public string? Code => Root.ValueKind == JsonValueKind.Object && Root.TryGetProperty("code", out JsonElement code) ? code.GetString() : null;
    }

    /// <summary>Writes to the node's own logger and to a test's capture.</summary>
    private sealed class TeeLogger<T>(ILogger node, ILogger capture) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => node.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => node.IsEnabled(logLevel) || capture.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            node.Log(logLevel, eventId, state, exception, formatter);
            capture.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
