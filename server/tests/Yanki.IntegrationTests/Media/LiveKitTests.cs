using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.IntegrationTests.Host;
using Yanki.Media;
using Yanki.Media.Nodes;
using Yanki.Media.Rooms;
using Yanki.Testing.Media;

namespace Yanki.IntegrationTests.Media;

/// <summary>
/// m5-livekit against the fake LiveKit, through a composed api node (real Kestrel on loopback, its log at Verbose):
/// placement, the seat's token as LiveKit admits it, removal and revocation, the webhook's authentication and its events
/// as the call code receives them, a node's death, the move and the old node coming back with a ghost room.
/// </summary>
public sealed class LiveKitTests : IAsyncLifetime, IDisposable
{
    private const string PublicUrl = "https://yanki.corp.example";
    private static readonly MediaNodeKey KeyA = new("APInodeA", "secret-of-node-a-0123456789abcdef0123456789");
    private static readonly MediaNodeKey KeyB = new("APInodeB", "secret-of-node-b-0123456789abcdef0123456789");

    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "livekit-" + Guid.NewGuid().ToString("N"));
    private readonly FakeLiveKit _livekit = new();
    private readonly FakeLiveKitNode _a;
    private readonly FakeLiveKitNode _b;
    private readonly CallStoreStub _calls = new();
    private readonly RecordingMediaEvents _events = new();
    private readonly InMemoryKeys _keys = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public LiveKitTests()
    {
        _a = _livekit.AddNode("media-a", KeyA);
        _b = _livekit.AddNode("media-b", KeyB);
        _keys.Set(_a.Name, KeyA);
        _keys.Set(_b.Name, KeyB);
    }

    private IMediaRooms Rooms => _app.Services.GetRequiredService<IMediaRooms>();

    public async Task InitializeAsync()
    {
        _app = RoleHost.Build(
            "api",
            _dataDirectory,
            services =>
            {
                services.AddSingleton(_livekit.Transport());
                services.AddSingleton<IMediaNodeKeyStore>(_keys);
                services.AddSingleton<ICallStore>(_calls);
                services.AddSingleton<IMediaEvents>(_events);
                services.AddYankiMedia();
            },
            [
                $"Yanki:Media:Nodes:0:Name={_a.Name}",
                $"Yanki:Media:Nodes:0:Url={_a.Address}",
                $"Yanki:Media:Nodes:1:Name={_b.Name}",
                $"Yanki:Media:Nodes:1:Url={_b.Address}",
                $"Yanki:Server:PublicUrl={PublicUrl}",
                "Yanki:Logging:MinimumLevel=Verbose",
            ]);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = RoleHost.ClientAddress(_app) };
        _livekit.WebhookClient = _client;
        await ProbeAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        RoleHost.DeleteDataDirectory(_dataDirectory);
    }

    public void Dispose()
    {
        _client?.Dispose();
        _livekit.Dispose();
    }

    [Fact]
    public async Task A_call_goes_to_the_healthy_node_with_the_fewest_seated_participants_and_to_none_when_none_is_healthy()
    {
        _calls.Loads = new Dictionary<string, int> { [_a.Name] = 5, [_b.Name] = 1 };
        MediaRoomRef? first = await Rooms.CreateRoomAsync(Guid.NewGuid(), avoidNode: null, CancellationToken.None);
        Assert.Equal(_b.Name, first?.NodeName);
        Assert.Contains(_b.Rooms, r => r.Sid == first!.RoomId);

        // The move of T6 passes the failed node: another healthy node takes the room even if it is busier.
        MediaRoomRef? avoided = await Rooms.CreateRoomAsync(Guid.NewGuid(), avoidNode: _b.Name, CancellationToken.None);
        Assert.Equal(_a.Name, avoided?.NodeName);

        _a.Die();
        _b.Die();
        await ProbeAsync(times: MediaNodeRegistry.FailuresToUnhealthy);
        Assert.All(Rooms.Health, h => Assert.False(h.Healthy));
        Assert.Null(await Rooms.CreateRoomAsync(Guid.NewGuid(), avoidNode: null, CancellationToken.None));
    }

    [Fact]
    public async Task A_seats_token_admits_its_holder_to_its_own_room_only_with_its_roles_rights()
    {
        var call = Guid.NewGuid();
        var other = Guid.NewGuid();
        var host = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        MediaRoomRef room = (await Rooms.CreateRoomAsync(call, null, CancellationToken.None))!;
        MediaRoomRef otherRoom = (await Rooms.CreateRoomAsync(other, room.NodeName, CancellationToken.None))!;
        FakeLiveKitNode node = Node(room);

        MediaSeat seat = await Rooms.IssueSeatAsync(room, host, MediaGrants.For(CallParticipantRole.Host), CancellationToken.None);
        Assert.Equal($"wss://yanki.corp.example/media/{room.NodeName}", seat.SignalUrl);
        Assert.DoesNotContain(seat.Token, seat.ToString(), StringComparison.Ordinal);
        FakeJoin joined = await node.JoinAsync(seat.Token, publishMicrophone: true);
        Assert.True(joined.Joined, joined.Error);
        Assert.True(joined.CanPublish);

        MediaSeat watching = await Rooms.IssueSeatAsync(room, viewer, MediaGrants.For(CallParticipantRole.Viewer), CancellationToken.None);
        FakeJoin watcher = await node.JoinAsync(watching.Token);
        Assert.True(watcher.Joined, watcher.Error);
        Assert.False(watcher.CanPublish);
        Assert.False(watcher.CanPublishData);
        Assert.True(watcher.CanSubscribe);

        // The token is the node's and the room's: another node refuses it, and a holder who edits the room in it breaks
        // its signature.
        Assert.Equal("invalid token", (await (node == _a ? _b : _a).JoinAsync(seat.Token)).Error);
        Assert.Equal("invalid token", (await Node(otherRoom).JoinAsync(WithRoom(seat.Token, MediaNames.RoomName(other)))).Error);

        // The host controls: remote mute, and a role change that takes the right to publish away.
        string identity = host.ToString("D");
        await Rooms.MuteMicrophoneAsync(room, host, CancellationToken.None);
        Assert.True(node.MicrophoneMuted(room.CallId.ToString("D"), identity));
        await Rooms.SetCanPublishAsync(room, host, canPublish: false, CancellationToken.None);
        Assert.False(node.Participants(room.CallId.ToString("D")).Single(p => p.Identity == identity).CanPublish);

        // A participant who is not there: success (idempotent), the next token says the same.
        await Rooms.SetCanPublishAsync(room, Guid.NewGuid(), canPublish: true, CancellationToken.None);
        await Rooms.MuteMicrophoneAsync(room, Guid.NewGuid(), CancellationToken.None);
    }

    [Fact]
    public async Task A_removed_person_is_out_with_the_token_they_hold_and_with_the_one_LiveKit_refreshed()
    {
        var call = Guid.NewGuid();
        var person = Guid.NewGuid();
        MediaRoomRef room = (await Rooms.CreateRoomAsync(call, null, CancellationToken.None))!;
        FakeLiveKitNode node = Node(room);
        MediaSeat seat = await Rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), CancellationToken.None);
        FakeJoin joined = await node.JoinAsync(seat.Token);
        Assert.True(joined.Joined);

        await Rooms.RemoveParticipantAsync(room, person, CancellationToken.None);
        Assert.Empty(node.Participants(MediaNames.RoomName(call)));
        Assert.Equal("invalid token: revoked", (await node.JoinAsync(seat.Token)).Error);
        Assert.Equal("invalid token: revoked", (await node.JoinAsync(joined.RefreshedToken!)).Error);

        // Removing again (the join webhook of a removed person, the reconciliation) and removing someone who never came
        // succeed; the second removal revokes as well.
        await Rooms.RemoveParticipantAsync(room, person, CancellationToken.None);
        await Rooms.RemoveParticipantAsync(room, Guid.NewGuid(), CancellationToken.None);

        // LiveKit forgets its list when it restarts: the old token gets in again and only the server's guard is left,
        // which sees the join through the webhook (the call code re-removes: CallStateMachine's MediaJoined).
        node.Revive();
        node.CreateRoom(MediaNames.RoomName(call));
        FakeJoin back = await node.JoinAsync(seat.Token);
        Assert.True(back.Joined);
        await _events.WaitAsync(e => e.Kind == "joined" && e.MediaSessionId == back.Sid);
    }

    [Fact]
    public async Task The_webhook_takes_only_what_the_nodes_own_key_signed_over_these_exact_bytes()
    {
        var call = Guid.NewGuid();
        MediaRoomRef room = (await Rooms.CreateRoomAsync(call, null, CancellationToken.None))!;
        FakeLiveKitNode node = Node(room);
        FakeLiveKitNode other = node == _a ? _b : _a;
        string roomName = MediaNames.RoomName(call);
        var person = Guid.NewGuid().ToString("D");

        FakeWebhook genuine = node.MakeWebhook("participant_left", roomName, room.RoomId, person, "PA_genuine");
        Assert.Equal(200, await node.ReplayAsync(genuine));
        await _events.WaitAsync(e => e.Kind == "left" && e.MediaSessionId == "PA_genuine");

        // The same event again (LiveKit's retry, or a captured request replayed): answered 200, handed on once.
        Assert.Equal(200, await node.ReplayAsync(genuine));

        // The body changed under a valid signature; the node's signature posted to another node's route; a token signed
        // with another key carrying this node's key name; no header.
        byte[] changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(genuine.Body).Replace("participant_left", "room_finished", StringComparison.Ordinal));
        Assert.Equal(401, await PostAsync(node.Name, changed, genuine.Authorization));
        Assert.Equal(401, await PostAsync(other.Name, genuine.Body, genuine.Authorization));
        MediaNodeKey real = node.Key;
        node.Key = real with { ApiSecret = "a-guessed-secret-0123456789abcdef0123456789" };
        FakeWebhook forged = node.MakeWebhook("room_finished", roomName, room.RoomId);
        node.Key = real;
        Assert.Equal(401, await node.ReplayAsync(forged));
        Assert.Equal(401, await PostAsync(node.Name, genuine.Body, authorization: null));
        Assert.Equal(404, await PostAsync("not-a-node", genuine.Body, genuine.Authorization));

        // Nothing but the one genuine event reached the call code.
        await Task.Delay(300);
        Assert.Single(_events.Seen, e => e.CallId == call);

        // No line of the node's log, at its most verbose level, carries a token, a key, a secret or the webhook's body
        // (its TURN password).
        await _app.StopAsync();
        string log = string.Join('\n', Directory.GetFiles(Path.Combine(_dataDirectory, "logs")).Select(ReadShared));
        Assert.Contains("\"EventId\":{\"Id\":5303", log, StringComparison.Ordinal);
        foreach (string secret in (string[])[genuine.Authorization, real.ApiSecret, real.ApiKey, FakeLiveKitNode.TurnPassword, "PA_genuine", person])
        {
            Assert.DoesNotContain(secret, log, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task On_a_duplicate_identity_the_old_sessions_leave_comes_first_and_each_event_names_its_session()
    {
        var call = Guid.NewGuid();
        var person = Guid.NewGuid();
        MediaRoomRef room = (await Rooms.CreateRoomAsync(call, null, CancellationToken.None))!;
        FakeLiveKitNode node = Node(room);
        MediaSeat first = await Rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), CancellationToken.None);
        MediaSeat second = await Rooms.IssueSeatAsync(room, person, MediaGrants.For(CallParticipantRole.Participant), CancellationToken.None);
        FakeJoin one = await node.JoinAsync(first.Token);
        FakeJoin two = await node.JoinAsync(second.Token);

        await _events.WaitAsync(e => e.Kind == "joined" && e.MediaSessionId == two.Sid);
        RecordedEvent[] seen = [.. _events.Seen.Where(e => e.CallId == call)];
        Assert.Equal(
            [("joined", one.Sid), ("left", one.Sid), ("joined", two.Sid)],
            seen.Select(e => (e.Kind, (string?)e.MediaSessionId)));
        Assert.All(seen, e => Assert.Equal((node.Name, room.RoomId, person), (e.Source.NodeName, e.Source.RoomId, e.UserId)));
    }

    [Fact]
    public async Task A_dead_node_is_left_its_call_moves_once_for_everyone_and_its_ghost_room_is_not_the_call()
    {
        var call = Guid.NewGuid();
        _calls.Loads = new Dictionary<string, int> { [_a.Name] = 0, [_b.Name] = 9 };
        MediaPlacements placements = _app.Services.GetRequiredService<MediaPlacements>();
        MediaPlacementResult placed = await placements.PlaceAsync(call, current: null, CancellationToken.None);
        CallPlacement first = placed.Placement!;
        Assert.Equal(_a.Name, first.NodeName);

        // The node dies (the network to it is cut; it keeps its rooms). Two failed probes and it is unhealthy.
        _a.Die();
        await ProbeAsync(times: MediaNodeRegistry.FailuresToUnhealthy);
        Assert.True(placements.NeedsMove(first));

        // Two clients ask at once; both get the same new place, one room exists there.
        MediaPlacementResult[] moved = await Task.WhenAll(
            placements.PlaceAsync(call, first, CancellationToken.None),
            placements.PlaceAsync(call, first, CancellationToken.None));
        Assert.All(moved, m => Assert.Equal(new CallPlacement(_b.Name, moved[0].Placement!.RoomId), m.Placement));
        Assert.Single(_b.Rooms, r => r.Name == MediaNames.RoomName(call));
        Assert.Equal(moved[0].Placement, _calls.Placement(call));

        // The old node comes back with its room: a ghost. Its events carry the old node and room, which the state machine
        // ignores against the call's placement; the listing shows it so the reconciliation can delete it.
        _a.Revive(keepState: true);
        await ProbeAsync();
        Assert.Contains(await Rooms.ListRoomsAsync(_a.Name, CancellationToken.None), r => r.RoomName == MediaNames.RoomName(call));
        var person = Guid.NewGuid();
        Assert.Equal(200, await _a.ReplayAsync(_a.MakeWebhook("participant_left", MediaNames.RoomName(call), first.RoomId, person.ToString("D"), "PA_ghost")));
        RecordedEvent ghost = await _events.WaitAsync(e => e.MediaSessionId == "PA_ghost");
        Assert.Equal(new MediaEventSource(_a.Name, first.RoomId, call), ghost.Source);
        CallSnapshot snapshot = Snapshot(call, moved[0].Placement!, new CallSeat(
            person, CallParticipantState.Joined, CallParticipantRole.Participant, Guid.NewGuid(), Guid.NewGuid(), "PA_ghost", DateTime.UtcNow, null));
        CallDecision decision = CallStateMachine.Decide(
            snapshot, new CallMediaLeftEvent(new CallPlacement(ghost.Source.NodeName, ghost.Source.RoomId), person, "PA_ghost"), DateTime.UtcNow, CallRules.Default);
        Assert.Equal(CallAnswer.Ignored, decision.Answer);

        await Rooms.DeleteRoomAsync(new MediaRoomRef(_a.Name, first.RoomId, call), CancellationToken.None);
        Assert.DoesNotContain(_a.Rooms, r => r.Name == MediaNames.RoomName(call));
        Assert.Single(_b.Rooms, r => r.Name == MediaNames.RoomName(call));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static CallSnapshot Snapshot(Guid call, CallPlacement placement, CallSeat seat) => new(
        call, Guid.NewGuid(), CallKind.Group, CallState.Active, CallOutcome.None, 3, Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow, null, null,
        false, null, null, placement.NodeName, placement.RoomId, null, [seat]);

    private static string WithRoom(string token, string room)
    {
        string[] parts = token.Split('.');
        string payload = Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]));
        string edited = JsonSerializer.Serialize(JsonDocument.Parse(payload).RootElement)
            .Replace(payload[(payload.IndexOf("\"room\":\"", StringComparison.Ordinal) + 8)..][..36], room, StringComparison.Ordinal);
        return parts[0] + "." + System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(edited)) + "." + parts[2];
    }

    private FakeLiveKitNode Node(MediaRoomRef room) => room.NodeName == _a.Name ? _a : _b;

    private async Task ProbeAsync(int times = 1)
    {
        MediaNodeProber prober = _app.Services.GetRequiredService<MediaNodeProber>();
        for (int i = 0; i < times; i++)
        {
            await prober.ProbeAllAsync(CancellationToken.None);
        }
    }

    private async Task<int> PostAsync(string node, byte[] body, string? authorization)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/internal/livekit/webhook/" + node, UriKind.Relative))
        {
            Content = new ByteArrayContent(body),
        };
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using HttpResponseMessage response = await _client.SendAsync(request);
        return (int)response.StatusCode;
    }

    private sealed record RecordedEvent(string Kind, MediaEventSource Source, Guid? UserId, string? MediaSessionId)
    {
        public Guid CallId => Source.CallId;
    }

    private sealed class RecordingMediaEvents : IMediaEvents
    {
        public ConcurrentQueue<RecordedEvent> Seen { get; } = new();

        public async Task<RecordedEvent> WaitAsync(Func<RecordedEvent, bool> match)
        {
            for (int i = 0; i < 200; i++)
            {
                RecordedEvent? found = Seen.FirstOrDefault(match);
                if (found is not null)
                {
                    return found;
                }

                await Task.Delay(25);
            }

            throw new TimeoutException("The event did not reach the call code.");
        }

        public Task<MediaEventOutcome> ParticipantJoinedAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken) =>
            Record(new RecordedEvent("joined", source, userId, mediaSessionId));

        public Task<MediaEventOutcome> ParticipantLeftAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken) =>
            Record(new RecordedEvent("left", source, userId, mediaSessionId));

        public Task<MediaEventOutcome> ParticipantAbsentAsync(MediaEventSource source, Guid userId, string? expectedMediaSessionId, CancellationToken cancellationToken) =>
            Record(new RecordedEvent("absent", source, userId, expectedMediaSessionId));

        public Task<MediaEventOutcome> RoomFinishedAsync(MediaEventSource source, CancellationToken cancellationToken) =>
            Record(new RecordedEvent("finished", source, null, null));

        private Task<MediaEventOutcome> Record(RecordedEvent recorded)
        {
            Seen.Enqueue(recorded);
            return Task.FromResult(MediaEventOutcome.Applied);
        }
    }

    private sealed class InMemoryKeys : IMediaNodeKeyStore
    {
        private readonly ConcurrentDictionary<string, MediaNodeKey> _keys = new(StringComparer.Ordinal);

        public void Set(string node, MediaNodeKey key) => _keys[node] = key;

        public ValueTask<MediaNodeKey?> GetAsync(string nodeName, CancellationToken cancellationToken) =>
            ValueTask.FromResult(_keys.TryGetValue(nodeName, out MediaNodeKey? key) ? key : null);

        public Task SetAsync(string nodeName, MediaNodeKey key, CancellationToken cancellationToken)
        {
            Set(nodeName, key);
            return Task.CompletedTask;
        }
    }
}
