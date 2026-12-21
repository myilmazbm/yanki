using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;

namespace Yanki.Testing.Media;

/// <summary>
/// An in-process stand-in for LiveKit 1.14.0 media nodes (m5-livekit), for the integration tests, the flows' server
/// runner and the call jobs' tests. It lives in this folder because both the integration and the contract suites compile
/// it (Yanki.ContractTests links <c>Realtime/Harness/*.cs</c>). Nothing listens: <see cref="Handler"/> answers the room
/// service calls of every node by the request's host, and webhooks are posted through <see cref="WebhookClient"/>.
/// </summary>
/// <remarks>
/// <para><b>What it checks the way LiveKit does</b> (docs/livekit-windows-spike.md §1.9, docs/spike-media.md §6, read at
/// the v1.14.0 tag, written here independently of the product's code): a token is a compact JWT, HS256, signed with the
/// node's secret, its <c>iss</c> the node's key name, <c>exp</c> required, <c>exp</c> and <c>nbf</c> with sixty seconds of
/// leeway; a room service call needs <c>roomCreate</c> (create, delete), <c>roomList</c> (list) or <c>roomAdmin</c> on the
/// call's room (everything else) and answers Twirp errors; a join needs <c>roomJoin</c> on the room, the room must exist
/// (<c>room.auto_create: false</c>, as the template), and an unwritten <c>canPublish</c>, <c>canSubscribe</c> or
/// <c>canPublishData</c> is given (hidden is not); with token revocation on (the template's), <c>RemoveParticipant</c>
/// revokes the identity's tokens in that room: with <c>revoke_token_ts</c>, every token whose <c>nbf</c> is before it,
/// else only tokens older than a minute; the list is lost when the node restarts. A second connection of the same
/// identity drops the first (<c>participant_left</c> of the old session, then <c>participant_joined</c> of the new).</para>
/// <para><b>Webhooks</b> carry LiveKit's body (with a room's TURN password, which must never reach a log) and its
/// <c>Authorization</c>: a bare JWT with the body's SHA-256 in <c>sha256</c>. <see cref="FakeLiveKitNode.Webhooks"/>
/// chooses whether each event is delivered, held (to deliver later, in any order), lost or delivered twice.</para>
/// <para><b>Death</b>: <see cref="FakeLiveKitNode.Die"/> makes the node refuse connections; <see cref="FakeLiveKitNode.Revive"/>
/// brings it back empty (a restarted process) or, with <c>keepState</c>, as it was (a node that was only unreachable:
/// its rooms are ghosts once the calls moved).</para>
/// </remarks>
public sealed class FakeLiveKit : IDisposable
{
    private readonly ConcurrentDictionary<string, FakeLiveKitNode> _nodes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the fake on <paramref name="time"/> (the system clock when null).</summary>
    public FakeLiveKit(TimeProvider? time = null)
    {
        Time = time ?? TimeProvider.System;
        Handler = new FakeHandler(this);
    }

    /// <summary>The clock of every node.</summary>
    public TimeProvider Time { get; }

    /// <summary>The handler that answers every node's room service (register it with <see cref="Transport"/>).</summary>
    public HttpMessageHandler Handler { get; }

    /// <summary>The client webhooks are posted with (the node under test's client); null: webhooks are recorded only.</summary>
    public HttpClient? WebhookClient { get; set; }

    /// <summary>A transport for the product's room service client over <see cref="Handler"/>.</summary>
    public LiveKitTransport Transport() => new(Handler, ownsHandler: false);

    /// <summary>Adds a node named <paramref name="name"/> at <c>http://{name}.livekit.test:7880</c> with <paramref name="key"/>.</summary>
    public FakeLiveKitNode AddNode(string name, MediaNodeKey key)
    {
        var node = new FakeLiveKitNode(this, name, key, new Uri($"http://{name}.livekit.test:7880"));
        _nodes[node.Address.Host] = node;
        return node;
    }

    /// <summary>The node at <paramref name="host"/>, or null.</summary>
    internal FakeLiveKitNode? NodeAt(string host) => _nodes.TryGetValue(host, out FakeLiveKitNode? node) ? node : null;

    /// <inheritdoc />
    public void Dispose() => Handler.Dispose();

    /// <summary>Base64url without padding.</summary>
    internal static string B64(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);

    /// <summary>Signs <paramref name="claims"/> HS256 with <paramref name="secret"/>.</summary>
    internal static string Sign(JsonObject claims, string secret)
    {
        string signingInput = B64("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8) + "." + B64(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(signingInput));
        return signingInput + "." + B64(signature);
    }

    /// <summary>
    /// LiveKit's check of a token (<c>auth/verifier.go</c>): HS256, signature, issuer, <c>exp</c> required, leeway of a
    /// minute. Returns the claims, or null with the error LiveKit answers.
    /// </summary>
    internal static JsonObject? Verify(string token, MediaNodeKey key, DateTimeOffset now, out string error)
    {
        error = "invalid token";
        string[] parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            JsonNode? header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]));
            if (header?["alg"]?.GetValue<string>() != "HS256")
            {
                return null;
            }

            byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key.ApiSecret), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(expected, Base64Url.DecodeFromChars(parts[2])))
            {
                return null;
            }

            if (JsonNode.Parse(Base64Url.DecodeFromChars(parts[1])) is not JsonObject claims ||
                claims["iss"]?.GetValue<string>() != key.ApiKey ||
                claims["exp"] is not JsonValue exp)
            {
                return null;
            }

            long seconds = now.ToUnixTimeSeconds();
            if (seconds >= exp.GetValue<long>() + 60)
            {
                error = "token is expired";
                return null;
            }

            if (claims["nbf"] is JsonValue nbf && seconds + 60 < nbf.GetValue<long>())
            {
                error = "token is not valid yet";
                return null;
            }

            return claims;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed class FakeHandler(FakeLiveKit owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            FakeLiveKitNode? node = owner.NodeAt(request.RequestUri!.Host);
            if (node is null || node.IsDead)
            {
                throw new HttpRequestException(
                    HttpRequestError.ConnectionError, "Connection refused (fake LiveKit).", new SocketException((int)SocketError.ConnectionRefused));
            }

            await Task.Yield();
            return await node.AnswerAsync(request, request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken), cancellationToken);
        }
    }
}

/// <summary>What a fake node does with each webhook event.</summary>
public enum FakeWebhookMode
{
    /// <summary>Posted at once.</summary>
    Deliver,

    /// <summary>Kept in <see cref="FakeLiveKitNode.Held"/>, posted by <see cref="FakeLiveKitNode.ReleaseAsync"/>.</summary>
    Hold,

    /// <summary>Recorded and never posted (LiveKit's lost webhook).</summary>
    Lose,

    /// <summary>Posted twice (a slow answer made LiveKit retry).</summary>
    Twice,
}

/// <summary>One fake media node.</summary>
public sealed class FakeLiveKitNode
{
    /// <summary>The TURN password every fake room carries in its webhooks and answers.</summary>
    public const string TurnPassword = "fake-turn-password-never-logged";

    private readonly FakeLiveKit _owner;
    private readonly object _gate = new();
    private readonly Dictionary<string, FakeRoom> _rooms = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Room, string Identity), long> _revoked = [];
    private int _ids;

    internal FakeLiveKitNode(FakeLiveKit owner, string name, MediaNodeKey key, Uri address)
    {
        _owner = owner;
        Name = name;
        Key = key;
        Address = address;
    }

    /// <summary>The node's configured name.</summary>
    public string Name { get; }

    /// <summary>The node's key pair (also what its webhooks are signed with).</summary>
    public MediaNodeKey Key { get; set; }

    /// <summary>The node's address (<c>Yanki:Media:Nodes:n:Url</c>).</summary>
    public Uri Address { get; }

    /// <summary>Token revocation on (the template's <c>token_revocation.enabled: true</c>).</summary>
    public bool RevocationEnabled { get; set; } = true;

    /// <summary>What happens to the next webhook events.</summary>
    public FakeWebhookMode Webhooks { get; set; } = FakeWebhookMode.Deliver;

    /// <summary>Refuses every connection.</summary>
    public bool IsDead { get; private set; }

    /// <summary>
    /// The version the node's signalling (<c>/rtc</c>) reports in its first message, a <c>SignalResponse.join</c> with
    /// <c>server_info.version</c> (what <c>yanki doctor</c> reads); null: the signalling is not served (a 404), as before.
    /// The join's token is checked as a room service call's is, and its room must exist; the socket then sends that one
    /// message and nothing more.
    /// </summary>
    public string? ServerVersion { get; set; }

    /// <summary>
    /// Run with the method's name and the request's cancellation before a room service call is answered (a test's way to
    /// commit something between a reader's SQL read and its listing, or to make the node slow).
    /// </summary>
    public Func<string, CancellationToken, Task>? BeforeAnswer { get; set; }

    /// <summary>Every room service call seen, by method name.</summary>
    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>Every webhook event made, delivered or not, as (event, room name, body).</summary>
    public ConcurrentQueue<FakeWebhook> Sent { get; } = new();

    /// <summary>Events held by <see cref="FakeWebhookMode.Hold"/>.</summary>
    public ConcurrentQueue<FakeWebhook> Held { get; } = new();

    /// <summary>The webhook statuses the node under test answered.</summary>
    public ConcurrentQueue<int> Answers { get; } = new();

    /// <summary>The rooms now, as (name, sid).</summary>
    public IReadOnlyList<(string Name, string Sid)> Rooms
    {
        get
        {
            lock (_gate)
            {
                return [.. _rooms.Values.Select(r => (r.Name, r.Sid))];
            }
        }
    }

    /// <summary>The timers <paramref name="room"/> was created with, in seconds (0: none given, the node's own).</summary>
    public (int Empty, int Departure) RoomTimers(string room)
    {
        lock (_gate)
        {
            return _rooms.TryGetValue(room, out FakeRoom? found) ? (found.EmptyTimeout, found.DepartureTimeout) : (0, 0);
        }
    }

    /// <summary>The participants of <paramref name="room"/> now, as (identity, sid, may publish).</summary>
    public IReadOnlyList<(string Identity, string Sid, bool CanPublish)> Participants(string room)
    {
        lock (_gate)
        {
            return _rooms.TryGetValue(room, out FakeRoom? r)
                ? [.. r.Participants.Values.Select(p => (p.Identity, p.Sid, p.CanPublish))]
                : [];
        }
    }

    /// <summary>The metadata of <paramref name="identity"/> in <paramref name="room"/> (P50), or null when not there.</summary>
    public string? Metadata(string room, string identity)
    {
        lock (_gate)
        {
            return _rooms.TryGetValue(room, out FakeRoom? r) && r.Participants.TryGetValue(identity, out FakeParticipant? p) ? p.Metadata : null;
        }
    }

    /// <summary>Whether <paramref name="identity"/>'s microphone in <paramref name="room"/> is muted.</summary>
    public bool MicrophoneMuted(string room, string identity)
    {
        lock (_gate)
        {
            return _rooms.TryGetValue(room, out FakeRoom? r) && r.Participants.TryGetValue(identity, out FakeParticipant? p) &&
                   p.Tracks.Any(t => t.Source == "MICROPHONE" && t.Muted);
        }
    }

    /// <summary>The node stops answering (process gone, or the network cut).</summary>
    public void Die() => IsDead = true;

    /// <summary>The node answers again: empty (a restarted process: rooms and revocations gone), or as it was.</summary>
    public void Revive(bool keepState = false)
    {
        lock (_gate)
        {
            if (!keepState)
            {
                _rooms.Clear();
                _revoked.Clear();
            }
        }

        IsDead = false;
    }

    /// <summary>Creates a room directly (as an operator's tool would): a ghost, or a room of another node's call.</summary>
    public string CreateRoom(string name)
    {
        lock (_gate)
        {
            return GetOrCreateRoom(name, out _).Sid;
        }
    }

    /// <summary>
    /// A client connects with <paramref name="token"/>, as LiveKit's signalling would admit it, and its media becomes
    /// active (LiveKit 1.14.0 posts <c>participant_joined</c> only then; a client that never gets media is a
    /// <c>participant_connection_aborted</c>, which the server does not act on). Returns the participant's session id and
    /// the refreshed token LiveKit hands a client right after its join, or the error LiveKit answers.
    /// </summary>
    public async Task<FakeJoin> JoinAsync(string token, bool publishMicrophone = false)
    {
        FakeWebhook[] events;
        FakeJoin result;
        lock (_gate)
        {
            DateTimeOffset now = _owner.Time.GetUtcNow();
            JsonObject? claims = FakeLiveKit.Verify(token, Key, now, out string error);
            if (claims is null)
            {
                return FakeJoin.Refused(error);
            }

            JsonObject? video = claims["video"] as JsonObject;
            string identity = claims["sub"]?.GetValue<string>() ?? string.Empty;
            string room = video?["room"]?.GetValue<string>() ?? string.Empty;
            if (video?["roomJoin"]?.GetValue<bool>() != true || room.Length == 0 || identity.Length == 0)
            {
                return FakeJoin.Refused("permissions denied");
            }

            if (!_rooms.TryGetValue(room, out FakeRoom? target))
            {
                return FakeJoin.Refused("requested room does not exist");
            }

            if (RevocationEnabled && _revoked.TryGetValue((room, identity), out long cutoff))
            {
                long issued = claims["nbf"]?.GetValue<long>() ?? claims["iat"]?.GetValue<long>() ?? long.MinValue;
                if (cutoff > issued)
                {
                    return FakeJoin.Refused("invalid token: revoked");
                }
            }

            bool canPublish = video["canPublish"]?.GetValue<bool>() ?? true;
            bool canSubscribe = video["canSubscribe"]?.GetValue<bool>() ?? true;
            bool canPublishData = video["canPublishData"]?.GetValue<bool>() ?? canPublish;
            bool hidden = video["hidden"]?.GetValue<bool>() ?? false;
            var list = new List<FakeWebhook>();
            if (target.Participants.Remove(identity, out FakeParticipant? old))
            {
                list.Add(Event("participant_left", target, old, "DUPLICATE_IDENTITY"));
            }

            var participant = new FakeParticipant(identity, "PA_" + Next(), canPublish, canSubscribe, canPublishData, hidden);
            if (publishMicrophone && canPublish)
            {
                participant.Tracks.Add(new FakeTrack("TR_" + Next(), "MICROPHONE"));
            }

            target.Participants[identity] = participant;
            list.Add(Event("participant_joined", target, participant, null));
            events = [.. list];

            // LiveKit refreshes a joined client's token at once (signed with the join's key, valid ten minutes).
            JsonObject refreshed = claims.DeepClone().AsObject();
            refreshed["iat"] = now.ToUnixTimeSeconds();
            refreshed["nbf"] = now.ToUnixTimeSeconds();
            refreshed["exp"] = now.ToUnixTimeSeconds() + 600;
            result = new FakeJoin(true, participant.Sid, FakeLiveKit.Sign(refreshed, Key.ApiSecret), null, canPublish, canSubscribe, canPublishData);
        }

        await SendAsync(events);
        return result;
    }

    /// <summary>The client of <paramref name="identity"/> leaves <paramref name="room"/> by itself.</summary>
    public Task LeaveAsync(string room, string identity) => DisconnectAsync(room, identity, "CLIENT_INITIATED");

    /// <summary>Posts the held events in <paramref name="order"/> (indexes into <see cref="Held"/> as it was), or as held.</summary>
    public async Task ReleaseAsync(params int[] order)
    {
        FakeWebhook[] held = [.. Held];
        Held.Clear();
        IEnumerable<FakeWebhook> sequence = order.Length == 0 ? held : order.Select(i => held[i]);
        foreach (FakeWebhook webhook in sequence)
        {
            await PostAsync(webhook);
        }
    }

    /// <summary>Posts <paramref name="webhook"/> once more, as LiveKit would (a replay of a recorded body and header).</summary>
    public Task<int> ReplayAsync(FakeWebhook webhook) => PostAsync(webhook);

    /// <summary>A webhook of this node for <paramref name="eventName"/> about <paramref name="room"/>, built and signed but not sent.</summary>
    public FakeWebhook MakeWebhook(string eventName, string room, string roomSid, string? identity = null, string? participantSid = null)
    {
        var fakeRoom = new FakeRoom(room, roomSid);
        FakeParticipant? participant = identity is null ? null : new FakeParticipant(identity, participantSid ?? "PA_" + Next(), true, true, true, false);
        return Event(eventName, fakeRoom, participant, null);
    }

    internal async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, byte[] body, CancellationToken cancellationToken)
    {
        const string prefix = "/twirp/livekit.RoomService/";
        string path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/rtc" && ServerVersion is not null)
        {
            return Signal(request);
        }

        if (request.Method != HttpMethod.Post || !path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return Error(HttpStatusCode.NotFound, "bad_route");
        }

        string method = path[prefix.Length..];
        Calls.Enqueue(method);
        if (BeforeAnswer is { } before)
        {
            await before(method, cancellationToken);
        }

        string? auth = request.Headers.Authorization is { Scheme: "Bearer" } header ? header.Parameter : null;
        JsonObject? claims = auth is null ? null : FakeLiveKit.Verify(auth, Key, _owner.Time.GetUtcNow(), out _);
        if (claims is null)
        {
            return Error(HttpStatusCode.Unauthorized, "unauthenticated");
        }

        JsonObject input;
        try
        {
            input = JsonNode.Parse(body.Length == 0 ? "{}"u8 : body) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return Error(HttpStatusCode.BadRequest, "malformed");
        }

        JsonObject? video = claims["video"] as JsonObject;
        bool Grant(string name) => video?[name]?.GetValue<bool>() == true;
        string room = Field(input, "room", "room") ?? Field(input, "name", "name") ?? string.Empty;
        bool admin = Grant("roomAdmin") && video?["room"]?.GetValue<string>() == room;

        List<FakeWebhook> events = [];
        HttpResponseMessage answer;
        lock (_gate)
        {
            answer = method switch
            {
                "CreateRoom" when Grant("roomCreate") => CreateRoom(room, input, events),
                "DeleteRoom" when Grant("roomCreate") => DeleteRoom(room, events),
                "ListRooms" when Grant("roomList") => ListRooms(input),
                "ListParticipants" when admin => ListParticipants(room),
                "GetParticipant" when admin => GetParticipant(room, Field(input, "identity", "identity") ?? string.Empty),
                "RemoveParticipant" when admin => RemoveParticipant(room, input, events),
                "MutePublishedTrack" when admin => Mute(room, input),
                "UpdateParticipant" when admin => UpdateParticipant(room, input),
                "UpdateRoomMetadata" when admin => UpdateMetadata(room, input),
                "CreateRoom" or "DeleteRoom" or "ListRooms" or "ListParticipants" or "GetParticipant" or "RemoveParticipant"
                    or "MutePublishedTrack" or "UpdateParticipant" or "UpdateRoomMetadata" => Error(HttpStatusCode.Forbidden, "permission_denied"),
                _ => Error(HttpStatusCode.NotFound, "bad_route"),
            };
        }

        // The webhooks are posted before the call is answered, so a test sees them handled when its call returns.
        await SendAsync([.. events]);
        return answer;
    }

    private HttpResponseMessage Signal(HttpRequestMessage request)
    {
        string? token = null;
        foreach (string pair in request.RequestUri!.Query.TrimStart('?').Split('&'))
        {
            if (pair.StartsWith("access_token=", StringComparison.Ordinal))
            {
                token = Uri.UnescapeDataString(pair["access_token=".Length..]);
            }
        }

        JsonObject? claims = token is null ? null : FakeLiveKit.Verify(token, Key, _owner.Time.GetUtcNow(), out _);
        if (claims is null)
        {
            return Error(HttpStatusCode.Unauthorized, "unauthenticated");
        }

        string room = (claims["video"] as JsonObject)?["room"]?.GetValue<string>() ?? string.Empty;
        lock (_gate)
        {
            if (!_rooms.ContainsKey(room))
            {
                return Error(HttpStatusCode.NotFound, "requested room does not exist");
            }
        }

        if (!request.Headers.TryGetValues("Sec-WebSocket-Key", out IEnumerable<string>? keys))
        {
            return Error(HttpStatusCode.BadRequest, "not a websocket request");
        }

        // SignalResponse { join (1): JoinResponse { server_info (12): ServerInfo { version (2) } } }, protobuf.
        byte[] version = Encoding.ASCII.GetBytes(ServerVersion!);
        byte[] info = [0x12, (byte)version.Length, .. version];
        byte[] join = [0x62, (byte)info.Length, .. info];
        byte[] signal = [0x0A, (byte)join.Length, .. join];

        // One unmasked binary frame (FIN, opcode 2) of under 126 bytes.
        byte[] frame = [0x82, (byte)signal.Length, .. signal];
#pragma warning disable CA5350 // RFC 6455 defines Sec-WebSocket-Accept with SHA-1; nothing here protects anything.
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(keys.Single() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
        var response = new HttpResponseMessage(HttpStatusCode.SwitchingProtocols) { Content = new UpgradedContent(frame) };
        response.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        response.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        response.Headers.TryAddWithoutValidation("Sec-WebSocket-Accept", accept);
        return response;
    }

    private HttpResponseMessage CreateRoom(string name, JsonObject input, List<FakeWebhook> events)
    {
        FakeRoom room = GetOrCreateRoom(name, out bool created);
        if (created)
        {
            // LiveKit takes a new room's timers from the request (seconds; 0: the node's own settings).
            room.EmptyTimeout = Seconds(input, "empty_timeout", "emptyTimeout");
            room.DepartureTimeout = Seconds(input, "departure_timeout", "departureTimeout");
            events.Add(Event("room_started", room, null, null));
        }

        return Json(RoomJson(room));
    }

    private FakeRoom GetOrCreateRoom(string name, out bool created)
    {
        created = !_rooms.TryGetValue(name, out FakeRoom? room);
        if (room is null)
        {
            room = new FakeRoom(name, "RM_" + Next());
            _rooms.Add(name, room);
        }

        return room;
    }

    private HttpResponseMessage DeleteRoom(string name, List<FakeWebhook> events)
    {
        if (!_rooms.Remove(name, out FakeRoom? room))
        {
            return Error(HttpStatusCode.NotFound, "not_found");
        }

        foreach (FakeParticipant participant in room.Participants.Values)
        {
            events.Add(Event("participant_left", room, participant, "ROOM_DELETED"));
        }

        events.Add(Event("room_finished", room, null, null));
        return Json(new JsonObject());
    }

    private HttpResponseMessage ListRooms(JsonObject input)
    {
        HashSet<string>? names = input["names"] is JsonArray array ? [.. array.Select(n => n!.GetValue<string>())] : null;
        var rooms = new JsonArray();
        foreach (FakeRoom room in _rooms.Values.Where(r => names is null || names.Count == 0 || names.Contains(r.Name)))
        {
            rooms.Add(RoomJson(room));
        }

        return Json(new JsonObject { ["rooms"] = rooms });
    }

    private HttpResponseMessage ListParticipants(string name)
    {
        if (!_rooms.TryGetValue(name, out FakeRoom? room))
        {
            return Error(HttpStatusCode.NotFound, "not_found");
        }

        var list = new JsonArray();
        foreach (FakeParticipant participant in room.Participants.Values)
        {
            list.Add(ParticipantJson(participant));
        }

        return Json(new JsonObject { ["participants"] = list });
    }

    private HttpResponseMessage GetParticipant(string name, string identity) =>
        _rooms.TryGetValue(name, out FakeRoom? room) && room.Participants.TryGetValue(identity, out FakeParticipant? participant)
            ? Json(ParticipantJson(participant))
            : Error(HttpStatusCode.NotFound, "not_found");

    private HttpResponseMessage RemoveParticipant(string name, JsonObject input, List<FakeWebhook> events)
    {
        string identity = Field(input, "identity", "identity") ?? string.Empty;
        long now = _owner.Time.GetUtcNow().ToUnixTimeSeconds();
        JsonNode? given = input["revoke_token_ts"] ?? input["revokeTokenTs"];
        long? ts = given is null ? null : long.Parse(given.ToString(), System.Globalization.CultureInfo.InvariantCulture);
        if (ts is { } at && (at < now - 60 || at > now + 60))
        {
            return Error(HttpStatusCode.BadRequest, "invalid_argument");
        }

        bool found = _rooms.TryGetValue(name, out FakeRoom? room) && room.Participants.Remove(identity, out FakeParticipant? removed) &&
                     AddLeft(events, room, removed, "PARTICIPANT_REMOVED");
        if (RevocationEnabled)
        {
            // LiveKit: the cutoff is revoke_token_ts when given, else now minus its minute of leeway; a token is revoked
            // when the cutoff is later than its nbf.
            _revoked[(name, identity)] = ts ?? now - 60;
        }

        return found || ts is not null ? Json(new JsonObject()) : Error(HttpStatusCode.NotFound, "not_found");
    }

    private bool AddLeft(List<FakeWebhook> events, FakeRoom room, FakeParticipant participant, string reason)
    {
        events.Add(Event("participant_left", room, participant, reason));
        return true;
    }

    private HttpResponseMessage Mute(string name, JsonObject input)
    {
        string identity = Field(input, "identity", "identity") ?? string.Empty;
        string track = Field(input, "track_sid", "trackSid") ?? string.Empty;
        if (!_rooms.TryGetValue(name, out FakeRoom? room) || !room.Participants.TryGetValue(identity, out FakeParticipant? participant))
        {
            return Error(HttpStatusCode.NotFound, "not_found");
        }

        FakeTrack? found = participant.Tracks.FirstOrDefault(t => t.Sid == track);
        if (found is null)
        {
            return Error(HttpStatusCode.NotFound, "not_found");
        }

        found.Muted = input["muted"]?.GetValue<bool>() == true;
        return Json(new JsonObject { ["track"] = TrackJson(found) });
    }

    private HttpResponseMessage UpdateParticipant(string name, JsonObject input)
    {
        string identity = Field(input, "identity", "identity") ?? string.Empty;
        if (!_rooms.TryGetValue(name, out FakeRoom? room) || !room.Participants.TryGetValue(identity, out FakeParticipant? participant))
        {
            return Error(HttpStatusCode.NotFound, "not_found");
        }

        if (Field(input, "metadata", "metadata") is { Length: > 0 } metadata)
        {
            // LiveKit leaves the metadata as it is for an empty value.
            participant.Metadata = metadata;
        }

        if (input["permission"] is JsonObject permission)
        {
            participant.CanPublish = permission["can_publish"]?.GetValue<bool>() ?? permission["canPublish"]?.GetValue<bool>() ?? false;
            participant.CanSubscribe = permission["can_subscribe"]?.GetValue<bool>() ?? permission["canSubscribe"]?.GetValue<bool>() ?? false;
            participant.CanPublishData = permission["can_publish_data"]?.GetValue<bool>() ?? permission["canPublishData"]?.GetValue<bool>() ?? false;
            if (!participant.CanPublish)
            {
                participant.Tracks.Clear();
            }

            if (RevocationEnabled)
            {
                // LiveKit 1.14.0 (pkg/service/roomservice.go, UpdateParticipant) revokes with the cutoff "now" and its minute of
                // leeway (pkg/service/auth.go, isTokenRevoked): only tokens whose nbf is more than sixty seconds old are
                // refused; one issued in the last minute keeps its grants (also seen against the real 1.14.0 on loopback).
                _revoked[(name, identity)] = _owner.Time.GetUtcNow().ToUnixTimeSeconds() - 60;
            }
        }

        return Json(ParticipantJson(participant));
    }

    private HttpResponseMessage UpdateMetadata(string name, JsonObject input)
    {
        if (!_rooms.TryGetValue(name, out FakeRoom? room))
        {
            return Error(HttpStatusCode.NotFound, "not_found");
        }

        room.Metadata = Field(input, "metadata", "metadata") ?? string.Empty;
        return Json(RoomJson(room));
    }

    private async Task DisconnectAsync(string name, string identity, string reason)
    {
        FakeWebhook? webhook = null;
        lock (_gate)
        {
            if (_rooms.TryGetValue(name, out FakeRoom? room) && room.Participants.Remove(identity, out FakeParticipant? participant))
            {
                webhook = Event("participant_left", room, participant, reason);
            }
        }

        if (webhook is not null)
        {
            await SendAsync([webhook]);
        }
    }

    private FakeWebhook Event(string eventName, FakeRoom room, FakeParticipant? participant, string? reason)
    {
        var body = new JsonObject
        {
            ["event"] = eventName,
            ["room"] = new JsonObject
            {
                ["sid"] = room.Sid,
                ["name"] = room.Name,
                ["emptyTimeout"] = 60,
                ["departureTimeout"] = 15,
                ["turnPassword"] = TurnPassword,
                ["numParticipants"] = room.Participants.Count,
            },
            ["id"] = "EV_" + Next(),
            ["createdAt"] = _owner.Time.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (participant is not null)
        {
            JsonObject p = ParticipantJson(participant);
            p["state"] = eventName == "participant_left" ? "DISCONNECTED" : "ACTIVE";
            if (reason is not null)
            {
                p["disconnectReason"] = reason;
            }

            body["participant"] = p;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        long now = _owner.Time.GetUtcNow().ToUnixTimeSeconds();
        var claims = new JsonObject
        {
            ["iss"] = Key.ApiKey,
            ["nbf"] = now,
            ["iat"] = now,
            ["exp"] = now + 300,
            ["sha256"] = Convert.ToBase64String(SHA256.HashData(bytes)),
        };
        return new FakeWebhook(Name, eventName, room.Name, bytes, FakeLiveKit.Sign(claims, Key.ApiSecret));
    }

    private async Task SendAsync(FakeWebhook[] events)
    {
        foreach (FakeWebhook webhook in events)
        {
            Sent.Enqueue(webhook);
            switch (Webhooks)
            {
                case FakeWebhookMode.Deliver:
                    await PostAsync(webhook);
                    break;
                case FakeWebhookMode.Twice:
                    await PostAsync(webhook);
                    await PostAsync(webhook);
                    break;
                case FakeWebhookMode.Hold:
                    Held.Enqueue(webhook);
                    break;
                default:
                    break;
            }
        }
    }

    private async Task<int> PostAsync(FakeWebhook webhook)
    {
        HttpClient? client = _owner.WebhookClient;
        if (client is null)
        {
            return 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/internal/livekit/webhook/" + Name, UriKind.Relative))
        {
            Content = new ByteArrayContent(webhook.Body),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/webhook+json");
        request.Headers.TryAddWithoutValidation("Authorization", webhook.Authorization);
        using HttpResponseMessage response = await client.SendAsync(request);
        Answers.Enqueue((int)response.StatusCode);
        return (int)response.StatusCode;
    }

    private string Next() => Interlocked.Increment(ref _ids).ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + Name.Length;

    private static string? Field(JsonObject input, string protoName, string jsonName) =>
        (input[protoName] ?? input[jsonName]) is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static int Seconds(JsonObject input, string protoName, string jsonName) =>
        (input[protoName] ?? input[jsonName]) is JsonValue value && value.TryGetValue(out int seconds) ? seconds : 0;

    private static JsonObject RoomJson(FakeRoom room) => new()
    {
        ["sid"] = room.Sid,
        ["name"] = room.Name,
        ["metadata"] = room.Metadata,
        ["num_participants"] = room.Participants.Count,
        ["turn_password"] = TurnPassword,
    };

    private static JsonObject ParticipantJson(FakeParticipant participant)
    {
        var tracks = new JsonArray();
        foreach (FakeTrack track in participant.Tracks)
        {
            tracks.Add(TrackJson(track));
        }

        return new JsonObject
        {
            ["sid"] = participant.Sid,
            ["identity"] = participant.Identity,
            ["state"] = "ACTIVE",
            ["tracks"] = tracks,
            ["permission"] = new JsonObject
            {
                ["can_subscribe"] = participant.CanSubscribe,
                ["can_publish"] = participant.CanPublish,
                ["can_publish_data"] = participant.CanPublishData,
                ["hidden"] = participant.Hidden,
            },
        };
    }

    private static JsonObject TrackJson(FakeTrack track) => new()
    {
        ["sid"] = track.Sid,
        ["type"] = "AUDIO",
        ["source"] = track.Source,
        ["muted"] = track.Muted,
    };

    private static HttpResponseMessage Json(JsonObject body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Error(HttpStatusCode status, string code) => new(status)
    {
        Content = new StringContent(new JsonObject { ["code"] = code, ["msg"] = code }.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    /// <summary>An upgraded connection's stream: reads what the node sent, then the end; whatever the client writes is dropped.</summary>
    private sealed class UpgradedContent(byte[] sent) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(sent).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken) => new UpgradedStream(sent);

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new UpgradedStream(sent));

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new UpgradedStream(sent));
    }

    private sealed class UpgradedStream(byte[] sent) : Stream
    {
        private readonly MemoryStream _sent = new(sent, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _sent.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _sent.ReadAsync(buffer, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sent.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class FakeRoom(string name, string sid)
    {
        public string Name { get; } = name;

        public string Sid { get; } = sid;

        public string Metadata { get; set; } = string.Empty;

        public int EmptyTimeout { get; set; }

        public int DepartureTimeout { get; set; }

        public Dictionary<string, FakeParticipant> Participants { get; } = new(StringComparer.Ordinal);
    }

    private sealed class FakeParticipant(string identity, string sid, bool canPublish, bool canSubscribe, bool canPublishData, bool hidden)
    {
        public string Identity { get; } = identity;

        public string Sid { get; } = sid;

        public bool CanPublish { get; set; } = canPublish;

        public bool CanSubscribe { get; set; } = canSubscribe;

        public bool CanPublishData { get; set; } = canPublishData;

        public bool Hidden { get; } = hidden;

        /// <summary>The participant's metadata (P50: the role's signal); a join starts with none (our tokens carry none).</summary>
        public string Metadata { get; set; } = string.Empty;

        public List<FakeTrack> Tracks { get; } = [];
    }

    private sealed class FakeTrack(string sid, string source)
    {
        public string Sid { get; } = sid;

        public string Source { get; } = source;

        public bool Muted { get; set; }
    }
}

/// <summary>One webhook request a fake node made.</summary>
/// <param name="Node">The node's name.</param>
/// <param name="Event">The event's name.</param>
/// <param name="Room">The room's name.</param>
/// <param name="Body">The raw body.</param>
/// <param name="Authorization">The header's value (a bare JWT).</param>
public sealed record FakeWebhook(string Node, string Event, string Room, byte[] Body, string Authorization);

/// <summary>A fake join's result.</summary>
/// <param name="Joined">Admitted.</param>
/// <param name="Sid">The participant's session id.</param>
/// <param name="RefreshedToken">The token LiveKit hands the joined client.</param>
/// <param name="Error">LiveKit's error when refused.</param>
/// <param name="CanPublish">The effective permission.</param>
/// <param name="CanSubscribe">The effective permission.</param>
/// <param name="CanPublishData">The effective permission.</param>
public sealed record FakeJoin(bool Joined, string? Sid, string? RefreshedToken, string? Error, bool CanPublish, bool CanSubscribe, bool CanPublishData)
{
    /// <summary>A refused join.</summary>
    public static FakeJoin Refused(string error) => new(false, null, null, error, false, false, false);
}
