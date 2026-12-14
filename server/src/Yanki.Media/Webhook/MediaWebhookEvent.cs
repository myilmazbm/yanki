using System.Text.Json;
using Yanki.Core.Media;

namespace Yanki.Media.Webhook;

/// <summary>
/// One LiveKit webhook event, the parts the server acts on (docs/livekit-windows-spike.md §1.9 has the shapes): the
/// event's name and id, the room's name and LiveKit id, and for a participant event the participant's identity and its
/// LiveKit session id (<c>participant.sid</c>: on a duplicate identity the old connection's <c>participant_left</c>
/// arrives before the new one's <c>participant_joined</c>, and the two carry different session ids). Nothing else of
/// the body is kept (it carries the room's TURN password). LiveKit 1.14.0 posts <c>participant_joined</c> only when a
/// client's media became active (<c>pkg/telemetry/events.go</c>); a connection that never did ends with
/// <c>participant_connection_aborted</c>, which is not acted on: its seat never reported a session, and the
/// reconciliation takes such a seat out after the connect grace (<c>CallRules.SeatConnectGrace</c>).
/// </summary>
/// <param name="NodeName">The node that sent it (the route's, verified by its key).</param>
/// <param name="Name">The event's name (<c>room_started</c>, <c>room_finished</c>, <c>participant_joined</c>, <c>participant_left</c>, or another).</param>
/// <param name="Id">LiveKit's event id (<c>EV_…</c>), empty when absent.</param>
/// <param name="RoomName">The room's name.</param>
/// <param name="RoomId">LiveKit's room id (<c>RM_…</c>).</param>
/// <param name="Identity">The participant's identity, for a participant event.</param>
/// <param name="ParticipantSid">The participant's LiveKit session id (<c>PA_…</c>), for a participant event.</param>
public sealed record MediaWebhookEvent(
    string NodeName,
    string Name,
    string Id,
    string RoomName,
    string RoomId,
    string? Identity,
    string? ParticipantSid)
{
    /// <summary>A room was created.</summary>
    public const string RoomStarted = "room_started";

    /// <summary>A room closed.</summary>
    public const string RoomFinished = "room_finished";

    /// <summary>A participant connected.</summary>
    public const string ParticipantJoined = "participant_joined";

    /// <summary>A participant's connection ended.</summary>
    public const string ParticipantLeft = "participant_left";

    /// <summary>The prefix of the doctor's probe rooms (never a call: a call's room name is its id).</summary>
    public const string DoctorRoomPrefix = "yanki-doctor-";

    /// <summary>The metadata the dispatcher writes on a doctor's probe room when its <c>room_started</c> arrived.</summary>
    public const string DoctorMarker = "yanki-webhook-received";

    /// <summary>Whether the server acts on this event (the others are answered 200 and dropped).</summary>
    public bool Matters => Name switch
    {
        RoomFinished or ParticipantJoined or ParticipantLeft => CallId is not null,
        RoomStarted => RoomName.StartsWith(DoctorRoomPrefix, StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>The call, when the room's name is a call's id in canonical form (<see cref="MediaNames.RoomName"/>).</summary>
    public Guid? CallId => CanonicalGuid(RoomName);

    /// <summary>The person, when the identity is a user id in canonical form.</summary>
    public Guid? UserId => CanonicalGuid(Identity);

    /// <summary>The name of <see cref="Name"/> in the metric's closed set.</summary>
    public string MetricName => Name switch
    {
        RoomStarted or RoomFinished or ParticipantJoined or ParticipantLeft => Name,
        _ => "other",
    };

    /// <summary>Ids and names only; no identity together with the room.</summary>
    public override string ToString() => $"MediaWebhookEvent {{ Node = {NodeName}, Name = {MetricName}, Id = {Id} }}";

    /// <summary>Reads the event from a verified body; null when it is not an event with a room.</summary>
    public static MediaWebhookEvent? Parse(string nodeName, ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 32 });
            using JsonDocument document = JsonDocument.ParseValue(ref reader);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? name = String(root, "event");
            if (string.IsNullOrEmpty(name) || !root.TryGetProperty("room", out JsonElement room) || room.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? roomName = String(room, "name");
            string? roomId = String(room, "sid");
            if (string.IsNullOrEmpty(roomName) || string.IsNullOrEmpty(roomId))
            {
                return null;
            }

            string? identity = null;
            string? sid = null;
            if (root.TryGetProperty("participant", out JsonElement participant) && participant.ValueKind == JsonValueKind.Object)
            {
                identity = String(participant, "identity");
                sid = String(participant, "sid");
            }

            if (name is ParticipantJoined or ParticipantLeft && (string.IsNullOrEmpty(identity) || string.IsNullOrEmpty(sid)))
            {
                return null;
            }

            return new MediaWebhookEvent(nodeName, name, String(root, "id") ?? string.Empty, roomName, roomId, identity, sid);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The source of a call event (<see cref="IMediaEvents"/>).</summary>
    public MediaEventSource Source(Guid callId) => new(NodeName, RoomId, callId);

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Guid? CanonicalGuid(string? text) =>
        text is { Length: 36 } && Guid.TryParseExact(text, "D", out Guid id) && string.Equals(id.ToString("D"), text, StringComparison.Ordinal)
            ? id
            : null;
}
