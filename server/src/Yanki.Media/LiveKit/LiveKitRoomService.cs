using System.Buffers;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Media;
using Yanki.Media.Nodes;

namespace Yanki.Media.LiveKit;

/// <summary>
/// T5, T6: LiveKit's room service (<c>livekit.RoomService</c>), spoken directly as LiveKit 1.14.0 serves it: Twirp over
/// HTTP, <c>POST {node}/twirp/livekit.RoomService/{Method}</c> with a JSON body and a bearer token signed for the one
/// call (<see cref="LiveKitTokens.Service"/>). No SDK. The server answers with protobuf's JSON in its original field
/// names (Twirp 8's default), and errors as <c>{"code": ..., "msg": ...}</c>; both spellings of a field are read.
/// </summary>
/// <remarks>
/// <para><b>Timeouts and the one retry.</b> Each attempt has <see cref="AttemptTimeout"/>. Every call made here is safe
/// to repeat (creating a room that exists returns it; deleting, removing, muting and updating land on the same state;
/// listing reads), so an attempt that found no connection, ran out of time or got a 5xx is made once more after
/// <see cref="RetryDelay"/>. A node that still fails is reported to <see cref="MediaNodeRegistry.ReportFailure"/> (its
/// probe runs at once) and the call throws <see cref="MediaNodeUnavailableException"/> naming the node only.</para>
/// <para><b>Never logged</b>: the token, the body (it names the room and the identity), the error's message (LiveKit's
/// can carry both), the address beyond the node's name. A failure is one rate-gated line (5302).</para>
/// </remarks>
public sealed class LiveKitRoomService
{
    /// <summary>The time of one attempt.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The pause before the one retry.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private const string ServicePath = "/twirp/livekit.RoomService/";
    private static readonly MediaTypeHeaderValue JsonType = new("application/json");
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private readonly LiveKitTransport _transport;
    private readonly MediaNodeRegistry _nodes;
    private readonly IMediaNodeKeyStore _keys;
    private readonly LiveKitMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<LiveKitRoomService> _logger;
    private readonly ConcurrentDictionary<string, LogRateGate> _gates = new(StringComparer.Ordinal);

    /// <summary>Creates the client.</summary>
    public LiveKitRoomService(
        LiveKitTransport transport,
        MediaNodeRegistry nodes,
        IMediaNodeKeyStore keys,
        LiveKitMetrics metrics,
        TimeProvider time,
        ILogger<LiveKitRoomService> logger)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _transport = transport;
        _nodes = nodes;
        _keys = keys;
        _metrics = metrics;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// The room timers of every room the product creates (LiveKit's <c>empty_timeout</c> and <c>departure_timeout</c>, in
    /// seconds; the node's own <c>room</c> settings stay for rooms made otherwise). The product deletes its rooms itself
    /// (T5) and judges a seat that is not in its room itself: after a placement change only once P46's 45 seconds have
    /// passed, at the next reconciliation pass (every 30 seconds), so by at most 75 seconds. With the node's 60 and 15
    /// seconds a rebuilt room nobody returned to, or one the returners all left within those 45 seconds, closed first, and
    /// the call ended as failed (the protocol's "room finished" row) where it ended completed; measured with a real media
    /// server (docs/m5-measurements.md, m5-e2e-calls). Two minutes leaves the product's own judgement a full pass to spare;
    /// a room the product failed to delete still closes after it.
    /// </summary>
    public const int RoomTimeoutSeconds = 120;

    /// <summary><c>CreateRoom</c>: creates the room, or returns it when it exists. Returns its LiveKit id.</summary>
    public async Task<LiveKitRoom> CreateRoomAsync(string node, string roomName, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "CreateRoom", LiveKitServiceGrant.RoomCreate, roomName, writer =>
        {
            writer.WriteString("name", roomName);
            writer.WriteNumber("empty_timeout", RoomTimeoutSeconds);
            writer.WriteNumber("departure_timeout", RoomTimeoutSeconds);
        }, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = RequireBody(answer, node, "CreateRoom");
        return ReadRoom(document.RootElement) ?? throw Unavailable(node, "CreateRoom answered without a room id");
    }

    /// <summary><c>DeleteRoom</c>: deletes the room (its participants are disconnected); a room that is gone is success.</summary>
    public async Task DeleteRoomAsync(string node, string roomName, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "DeleteRoom", LiveKitServiceGrant.RoomCreate, roomName, writer =>
        {
            writer.WriteString("room", roomName);
        }, cancellationToken).ConfigureAwait(false);
        answer.Dispose();
    }

    /// <summary><c>ListRooms</c>: the node's rooms (all of them, or the named ones).</summary>
    public async Task<IReadOnlyList<LiveKitRoom>> ListRoomsAsync(string node, IReadOnlyList<string>? names, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "ListRooms", LiveKitServiceGrant.RoomList, null, writer =>
        {
            if (names is { Count: > 0 })
            {
                writer.WriteStartArray("names");
                foreach (string name in names)
                {
                    writer.WriteStringValue(name);
                }

                writer.WriteEndArray();
            }
        }, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = RequireBody(answer, node, "ListRooms");
        var rooms = new List<LiveKitRoom>();
        if (TryGet(document.RootElement, "rooms", "rooms", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in list.EnumerateArray())
            {
                if (ReadRoom(item) is { } room)
                {
                    rooms.Add(room);
                }
            }
        }

        return rooms;
    }

    /// <summary>
    /// <c>ListParticipants</c>: the room's connected participants, or null when LiveKit answers "not_found" (the room is gone:
    /// it vanished after the <c>ListRooms</c> that named it, e.g. the node restarted in between). A caller must not read that
    /// answer as an empty room (P29: a vanished room is made again, its people are not reported absent for it).
    /// </summary>
    public async Task<IReadOnlyList<LiveKitParticipant>?> ListParticipantsAsync(string node, string roomName, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "ListParticipants", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
        }, cancellationToken).ConfigureAwait(false);
        if (answer.NotFound)
        {
            return null;
        }

        using JsonDocument document = RequireBody(answer, node, "ListParticipants");
        var participants = new List<LiveKitParticipant>();
        if (TryGet(document.RootElement, "participants", "participants", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in list.EnumerateArray())
            {
                if (ReadParticipant(item) is { } participant && participant.State != "DISCONNECTED")
                {
                    participants.Add(participant);
                }
            }
        }

        return participants;
    }

    /// <summary><c>GetParticipant</c>: the participant with its tracks, or null when not in the room.</summary>
    public async Task<LiveKitParticipant?> GetParticipantAsync(string node, string roomName, string identity, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "GetParticipant", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
            writer.WriteString("identity", identity);
        }, cancellationToken).ConfigureAwait(false);
        if (answer.NotFound)
        {
            return null;
        }

        using JsonDocument document = RequireBody(answer, node, "GetParticipant");
        return ReadParticipant(document.RootElement);
    }

    /// <summary>
    /// <c>RemoveParticipant</c> with <c>revoke_token_ts</c> = <paramref name="revokeBefore"/> (T5): disconnects the
    /// participant and, with LiveKit's token revocation on, refuses every token of that identity for that room whose
    /// <c>nbf</c> is earlier, including one issued in the last minute (without the field LiveKit keeps a minute's leeway).
    /// With the field set, LiveKit answers success also for an identity that is not in the room and still records the
    /// revocation.
    /// </summary>
    /// <remarks>
    /// P30: with <paramref name="revokeBefore"/> null the field is not sent: the participant is only disconnected (LiveKit's
    /// own minute of leeway refuses that identity's tokens older than a minute; a token issued now is accepted), and an
    /// identity that is not in the room answers LiveKit's "not_found", which is success here.
    /// </remarks>
    public async Task RemoveParticipantAsync(string node, string roomName, string identity, DateTimeOffset? revokeBefore, CancellationToken cancellationToken)
    {
        long? revoke = revokeBefore?.ToUnixTimeSeconds();
        LiveKitAnswer answer = await CallAsync(node, "RemoveParticipant", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
            writer.WriteString("identity", identity);
            if (revoke is { } seconds)
            {
                writer.WriteString("revoke_token_ts", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }, cancellationToken).ConfigureAwait(false);
        answer.Dispose();
    }

    /// <summary><c>MutePublishedTrack</c> with <c>muted</c> true; a track or participant that is gone is success.</summary>
    public async Task MuteTrackAsync(string node, string roomName, string identity, string trackSid, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "MutePublishedTrack", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
            writer.WriteString("identity", identity);
            writer.WriteString("track_sid", trackSid);
            writer.WriteBoolean("muted", true);
        }, cancellationToken).ConfigureAwait(false);
        answer.Dispose();
    }

    /// <summary>
    /// <c>UpdateParticipant</c> with the whole permission written out (LiveKit replaces it): what the connected participant
    /// may do from now on; LiveKit sends it a refreshed token with the new grants. A participant that is not in the room is
    /// success (its next token carries the same grants).
    /// </summary>
    /// <remarks>
    /// With token revocation on, LiveKit 1.14.0 then revokes the identity's tokens for the room with the cutoff "now" and
    /// no <c>revoke_token_ts</c> (pkg/service/roomservice.go, UpdateParticipant; the check in pkg/service/auth.go,
    /// isTokenRevoked, subtracts its minute of leeway): only a token whose <c>nbf</c> is more than sixty seconds before the
    /// update is refused. A token issued in the last minute keeps the grants it was signed with, so a demoted webinar
    /// participant can reconnect with it and publish until it expires. No server-side guard closes that gap here: which
    /// one is the lead's decision.
    /// </remarks>
    public async Task UpdatePermissionAsync(string node, string roomName, string identity, MediaGrants grants, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "UpdateParticipant", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
            writer.WriteString("identity", identity);
            writer.WriteStartObject("permission");
            writer.WriteBoolean("can_subscribe", grants.CanSubscribe);
            writer.WriteBoolean("can_publish", grants.CanPublish);
            writer.WriteBoolean("can_publish_data", grants.CanPublishData);
            writer.WriteStartArray("can_publish_sources");
            if (grants.CanPublish)
            {
                foreach (string source in LiveKitTokens.PublishSources)
                {
                    writer.WriteStringValue(source.ToUpperInvariant());
                }
            }

            writer.WriteEndArray();
            writer.WriteBoolean("hidden", false);
            writer.WriteBoolean("recorder", false);
            writer.WriteBoolean("can_update_metadata", false);
            writer.WriteBoolean("agent", false);
            writer.WriteBoolean("can_subscribe_metrics", false);
            writer.WriteBoolean("can_manage_agent_session", false);
            writer.WriteStartArray("can_receive_sensitive_data");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, cancellationToken).ConfigureAwait(false);
        answer.Dispose();
    }

    /// <summary>
    /// P50: <c>UpdateParticipant</c> with <c>metadata</c> only (no <c>permission</c>): what the participant may do is left as
    /// it is and no token is revoked (LiveKit 1.14.0 revokes only for a request that carries a permission,
    /// pkg/service/roomservice.go, UpdateParticipant). LiveKit sends the participant's new info to everyone in the room,
    /// the participant included (pkg/rtc/room.go, broadcastParticipantState; also again when a session resumes,
    /// ResumeParticipant), and a refreshed token that carries the metadata (pkg/rtc/participant.go, SetMetadata, then
    /// pkg/service/roommanager.go, refreshToken). A participant that is not in the room is success. <paramref name="metadata"/>
    /// must not be empty (an empty value leaves LiveKit's as it is).
    /// </summary>
    public async Task UpdateParticipantMetadataAsync(string node, string roomName, string identity, string metadata, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "UpdateParticipant", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
            writer.WriteString("identity", identity);
            writer.WriteString("metadata", metadata);
        }, cancellationToken).ConfigureAwait(false);
        answer.Dispose();
    }

    /// <summary><c>UpdateRoomMetadata</c> (the doctor's webhook round trip only).</summary>
    internal async Task UpdateRoomMetadataAsync(string node, string roomName, string metadata, CancellationToken cancellationToken)
    {
        LiveKitAnswer answer = await CallAsync(node, "UpdateRoomMetadata", LiveKitServiceGrant.RoomAdmin, roomName, writer =>
        {
            writer.WriteString("room", roomName);
            writer.WriteString("metadata", metadata);
        }, cancellationToken).ConfigureAwait(false);
        answer.Dispose();
    }

    /// <summary>
    /// The health probe (<see cref="MediaNodeProber"/>, <c>doctor</c>): one <c>ListRooms</c> for a room name that is never
    /// used, one attempt within <paramref name="limit"/>, no retry and no log line. It proves that the node answers and
    /// accepts this node's key for it.
    /// </summary>
    /// <returns>Null when the node answered with a listing under our key; otherwise why not.</returns>
    public async Task<MediaNodeFailure?> ProbeAsync(string node, TimeSpan limit, CancellationToken cancellationToken)
    {
        Uri? baseAddress = _nodes.AddressOf(node);
        if (baseAddress is null)
        {
            return MediaNodeFailure.Unreachable;
        }

        MediaNodeKey? key;
        try
        {
            key = await _keys.GetAsync(node, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or DataUnavailableException or InvalidOperationException or CryptographicException)
        {
            return MediaNodeFailure.KeyMissing;
        }

        if (key is null)
        {
            return MediaNodeFailure.KeyMissing;
        }

        var address = new Uri(baseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/') + ServicePath + "ListRooms");
        Attempt result = await AttemptAsync(address, key, LiveKitServiceGrant.RoomList, null, ProbeBody, limit, cancellationToken).ConfigureAwait(false);
        result.Answer?.Dispose();

        // Healthy only on a listing (a JSON object with our key accepted); ListRooms never answers "not_found".
        return result.Answer switch
        {
            { NotFound: false } => null,
            { NotFound: true } => MediaNodeFailure.NotLiveKit,
            null => result.Failure ?? MediaNodeFailure.ServerError,
        };
    }

    /// <summary>The probe's body: a listing of one room name no call ever has.</summary>
    private static readonly byte[] ProbeBody = "{\"names\":[\"yanki-probe\"]}"u8.ToArray();

    private async Task<LiveKitAnswer> CallAsync(
        string node, string method, LiveKitServiceGrant grant, string? roomName, Action<Utf8JsonWriter> body, CancellationToken cancellationToken)
    {
        Uri baseAddress = _nodes.AddressOf(node) ?? throw new MediaNodeUnavailableException($"Media node '{Printable(node)}' is not configured.");
        MediaNodeKey key = await ReadKeyAsync(node, method, cancellationToken).ConfigureAwait(false);
        var address = new Uri(baseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/') + ServicePath + method);

        var payload = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(payload))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        byte[] content = payload.WrittenSpan.ToArray();
        for (int attempt = 1; ; attempt++)
        {
            Attempt result = await AttemptAsync(address, key, grant, roomName, content, AttemptTimeout, cancellationToken).ConfigureAwait(false);
            if (result.Answer is { } answer)
            {
                _metrics.Call(method, answer.NotFound ? "not_found" : "ok");
                return answer;
            }

            if (result.Retry && attempt == 1)
            {
                await Task.Delay(RetryDelay, _time, cancellationToken).ConfigureAwait(false);
                continue;
            }

            _metrics.Call(method, result.Result);
            if (result.Failure is { } failure)
            {
                _nodes.ReportFailure(node);
                LogFailure(node, method, LiveKitMetrics.Name(failure), result.StatusCode, result.ExceptionType);
                throw Unavailable(node, $"{method} failed ({LiveKitMetrics.Name(failure)})");
            }

            LogFailure(node, method, "failed", result.StatusCode, result.ExceptionType);
            throw Unavailable(node, $"{method} was refused with status {result.StatusCode}");
        }
    }

    private async Task<Attempt> AttemptAsync(
        Uri address, MediaNodeKey key, LiveKitServiceGrant grant, string? roomName, byte[] content, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Content = new ByteArrayContent(content),
        };
        request.Content.Headers.ContentType = JsonType;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LiveKitTokens.Service(key, grant, roomName, _time.GetUtcNow()));

        HttpResponseMessage response;
        try
        {
            response = await _transport.Invoker.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Attempt.Failed(MediaNodeFailure.Unreachable, "unreachable", 0, "Timeout", retry: true);
        }
        catch (HttpRequestException ex)
        {
            return Attempt.Failed(MediaNodeFailure.Unreachable, "unreachable", 0, ex.InnerException?.GetType().Name ?? nameof(HttpRequestException), retry: true);
        }
        catch (SocketException ex)
        {
            return Attempt.Failed(MediaNodeFailure.Unreachable, "unreachable", 0, ex.GetType().Name, retry: true);
        }

        using (response)
        {
            byte[] bytes;
            try
            {
                bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return Attempt.Failed(MediaNodeFailure.Unreachable, "unreachable", (int)response.StatusCode, ex.GetType().Name, retry: true);
            }

            int status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                // Every room service method answers a JSON object (at least "{}"): a success without one is not LiveKit.
                JsonDocument? body = Parse(bytes);
                return body is not null
                    ? Attempt.Of(new LiveKitAnswer(body, notFound: false))
                    : Attempt.Failed(MediaNodeFailure.NotLiveKit, "not_livekit", status, "-", retry: false);
            }

            // Only Twirp's own "not_found" is an answer. A 404 without it (Twirp's "bad_route", a web server's or a proxy's
            // page) means the address does not lead to LiveKit's room service: a wrong port, a path, another server.
            string code = ErrorCode(bytes);
            if (code == "not_found")
            {
                return Attempt.Of(new LiveKitAnswer(null, notFound: true));
            }

            if (status == 404)
            {
                return Attempt.Failed(MediaNodeFailure.NotLiveKit, "not_livekit", status, "-", retry: false);
            }

            if (status is 401 or 403 || code is "unauthenticated" or "permission_denied")
            {
                return Attempt.Failed(MediaNodeFailure.KeyRefused, "key_refused", status, "-", retry: false);
            }

            if (status >= 500 && status != 501)
            {
                return Attempt.Failed(MediaNodeFailure.ServerError, "server_error", status, "-", retry: true);
            }

            return new Attempt(null, null, "failed", status, "-", Retry: false);
        }
    }

    private async ValueTask<MediaNodeKey> ReadKeyAsync(string node, string method, CancellationToken cancellationToken)
    {
        MediaNodeKey? key;
        try
        {
            key = await _keys.GetAsync(node, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or DataUnavailableException or InvalidOperationException or CryptographicException)
        {
            _metrics.Call(method, "key_missing");
            throw new MediaNodeUnavailableException($"Media node '{node}''s key cannot be read on this node ({ex.GetType().Name}).");
        }

        if (key is null)
        {
            _metrics.Call(method, "key_missing");
            throw new MediaNodeUnavailableException($"Media node '{node}' has no key: set it with 'yanki media-node set-key'.");
        }

        return key;
    }

    private void LogFailure(string node, string method, string failure, int statusCode, string exceptionType)
    {
        if (!_logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        LogRateGate gate = _gates.GetOrAdd(node, _ => new LogRateGate(LogInterval, _time));
        if (gate.TryEnter(out long suppressed))
        {
            LiveKitLog.RoomServiceFailed(_logger, node, method, failure, statusCode, exceptionType, suppressed);
        }
    }

    /// <summary>
    /// The answer's body. A "not_found" where the method never answers one (CreateRoom, ListRooms) is not LiveKit either:
    /// the node is reported to the registry like any other failure, so its probe runs at once.
    /// </summary>
    private JsonDocument RequireBody(LiveKitAnswer answer, string node, string method)
    {
        if (answer.Body is { } body)
        {
            return body;
        }

        _nodes.ReportFailure(node);
        throw Unavailable(node, $"{method} answered without a body");
    }

    private static MediaNodeUnavailableException Unavailable(string node, string what) =>
        new($"Media node '{node}': {what}.");

    private static string Printable(string? value) =>
        value is null ? "-" : value.Length <= 32 && value.All(static c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') ? value : "?";

    private static JsonDocument? Parse(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ErrorCode(byte[] bytes)
    {
        using JsonDocument? document = Parse(bytes);
        return document is not null && document.RootElement.ValueKind == JsonValueKind.Object &&
               document.RootElement.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.String
            ? code.GetString() ?? string.Empty
            : string.Empty;
    }

    /// <summary>Reads a field written in protobuf's original name or its JSON name.</summary>
    internal static bool TryGet(JsonElement element, string protoName, string jsonName, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object &&
               (element.TryGetProperty(protoName, out value) || element.TryGetProperty(jsonName, out value));
    }

    private static string? GetString(JsonElement element, string protoName, string jsonName) =>
        TryGet(element, protoName, jsonName, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static LiveKitRoom? ReadRoom(JsonElement room)
    {
        string? sid = GetString(room, "sid", "sid");
        string? name = GetString(room, "name", "name");
        return string.IsNullOrEmpty(sid) || name is null ? null : new LiveKitRoom(name, sid, GetString(room, "metadata", "metadata") ?? string.Empty);
    }

    private static LiveKitParticipant? ReadParticipant(JsonElement participant)
    {
        string? sid = GetString(participant, "sid", "sid");
        string? identity = GetString(participant, "identity", "identity");
        if (string.IsNullOrEmpty(sid) || identity is null)
        {
            return null;
        }

        string state = TryGet(participant, "state", "state", out JsonElement s) ? EnumName(s, ParticipantStates) : "ACTIVE";
        var tracks = new List<LiveKitTrack>();
        if (TryGet(participant, "tracks", "tracks", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement track in list.EnumerateArray())
            {
                string? trackSid = GetString(track, "sid", "sid");
                if (string.IsNullOrEmpty(trackSid))
                {
                    continue;
                }

                string source = TryGet(track, "source", "source", out JsonElement src) ? EnumName(src, TrackSources) : "UNKNOWN";
                bool muted = TryGet(track, "muted", "muted", out JsonElement m) && m.ValueKind == JsonValueKind.True;
                tracks.Add(new LiveKitTrack(trackSid, source, muted));
            }
        }

        // ParticipantInfo.permission (livekit_models.proto: ParticipantPermission, can_publish = 2); proto3's JSON may leave a
        // false out, and a participant listed with no permission at all is read as one that may not publish.
        bool canPublish = TryGet(participant, "permission", "permission", out JsonElement permission) &&
                          TryGet(permission, "can_publish", "canPublish", out JsonElement publish) && publish.ValueKind == JsonValueKind.True;
        return new LiveKitParticipant(identity, sid, state, tracks, canPublish);
    }

    private static readonly string[] ParticipantStates = ["JOINING", "JOINED", "ACTIVE", "DISCONNECTED"];

    private static readonly string[] TrackSources = ["UNKNOWN", "CAMERA", "MICROPHONE", "SCREEN_SHARE", "SCREEN_SHARE_AUDIO"];

    private static string EnumName(JsonElement value, string[] names) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Number when value.TryGetInt32(out int n) && n >= 0 && n < names.Length => names[n],
        _ => string.Empty,
    };

    private readonly record struct Attempt(LiveKitAnswer? Answer, MediaNodeFailure? Failure, string Result, int StatusCode, string ExceptionType, bool Retry)
    {
        public static Attempt Of(LiveKitAnswer answer) => new(answer, null, "ok", 200, "-", false);

        public static Attempt Failed(MediaNodeFailure failure, string result, int status, string exceptionType, bool retry) =>
            new(null, failure, result, status, exceptionType, retry);
    }

    private sealed class LiveKitAnswer(JsonDocument? body, bool notFound) : IDisposable
    {
        public bool NotFound { get; } = notFound;

        public JsonDocument? Body => body;

        public void Dispose() => body?.Dispose();
    }
}

/// <summary>A room as LiveKit lists it.</summary>
/// <param name="Name">The room's name.</param>
/// <param name="Sid">LiveKit's room id.</param>
/// <param name="Metadata">The room's metadata (the doctor's probe only).</param>
public sealed record LiveKitRoom(string Name, string Sid, string Metadata);

/// <summary>A participant as LiveKit lists it.</summary>
/// <param name="Identity">The identity.</param>
/// <param name="Sid">LiveKit's participant session id.</param>
/// <param name="State">JOINING, JOINED, ACTIVE or DISCONNECTED.</param>
/// <param name="Tracks">The published tracks (<c>GetParticipant</c>; the listing carries them too).</param>
/// <param name="CanPublish">The participant's permission to publish now (<c>permission.can_publish</c>).</param>
public sealed record LiveKitParticipant(string Identity, string Sid, string State, IReadOnlyList<LiveKitTrack> Tracks, bool CanPublish);

/// <summary>A published track.</summary>
/// <param name="Sid">LiveKit's track id.</param>
/// <param name="Source">CAMERA, MICROPHONE, SCREEN_SHARE, SCREEN_SHARE_AUDIO or UNKNOWN.</param>
/// <param name="Muted">Muted now.</param>
public sealed record LiveKitTrack(string Sid, string Source, bool Muted);
