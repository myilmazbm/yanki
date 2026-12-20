using Yanki.Core.Domain;

namespace Yanki.Core.Media;

/// <summary>
/// M5 (T5, T6): what the call code asks of the media side. One room per call, on one node; the room's name is the call's
/// id (<see cref="MediaNames.RoomName"/>); a participant's identity is the user's id.
/// </summary>
/// <remarks>
/// <para><b>Implemented by</b> m5-livekit (<c>Yanki.Media</c>: the room service client, the token, the node registry
/// with its health probe), which also provides the fake LiveKit for tests. <b>Called by</b> m5-calls (start, accept,
/// join, "where is my call", end), m5-calls-jobs (the reconciliation, the removed person's re-removal, the room's
/// deletion after an end), m5-meetings (the host controls).</para>
/// <para><b>No SQL transaction is held across a call to this interface.</b> Every member is a network call to a media
/// node (except <see cref="IssueSeatAsync"/>, which signs locally, and <see cref="Health"/>, which is a snapshot): the
/// caller commits its SQL first and calls here after, or calls here first and records the result with a guarded
/// statement of its own (<c>ICallStore.SetPlacementAsync</c>). A media node that does not answer is a
/// <see cref="MediaNodeUnavailableException"/>, never a hang past the implementation's own short timeout.</para>
/// <para><b>Idempotent</b>: deleting a room that is gone, removing a participant who is not there and muting a muted
/// microphone succeed. <b>What it may log</b>: node names, room names (call ids), counts, status codes; never a key, a
/// secret, a token, a signalling address with its query, or a user id together with a room.</para>
/// </remarks>
public interface IMediaRooms
{
    /// <summary>
    /// Places the call's room on a healthy node and creates it there: the healthy node with the fewest joined
    /// participants by our own records (T6), other than <paramref name="avoidNode"/> when another healthy node exists
    /// (the move of T6 passes the node that failed). Creating a room that exists returns it.
    /// </summary>
    /// <returns>The placement, or null when no media node is healthy (calls answer 503).</returns>
    Task<MediaRoomRef?> CreateRoomAsync(Guid callId, string? avoidNode, CancellationToken cancellationToken);

    /// <summary>
    /// Hands out the pair a client connects with for one seat: the signalling address on our own origin and a short-lived
    /// token (<c>Yanki:Media:TokenLifetimeSeconds</c>) whose every grant is written out (<paramref name="grants"/>). Signs
    /// locally with the node's key (<see cref="IMediaNodeKeyStore"/>); no network call.
    /// </summary>
    /// <exception cref="MediaNodeUnavailableException">The node has no key, or is not configured any more.</exception>
    ValueTask<MediaSeat> IssueSeatAsync(MediaRoomRef room, Guid userId, MediaGrants grants, CancellationToken cancellationToken);

    /// <summary>Mutes the participant's published microphone track (T5: remote mute exists, remote unmute does not).</summary>
    Task MuteMicrophoneAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken);

    /// <summary>Changes whether the connected participant may publish (a webinar's role change, T9); the next token says the same.</summary>
    Task SetCanPublishAsync(MediaRoomRef room, Guid userId, bool canPublish, CancellationToken cancellationToken);

    /// <summary>
    /// P50, P53: tells the connected participant's own page that their role changed, without touching what they may do:
    /// the participant's metadata becomes <paramref name="role"/>'s name and the call's <paramref name="version"/> at the
    /// change (<see cref="MediaNames.RoleSignal"/>: always a different value), which the media library reports to the
    /// page; the page then reads the person's list of calls (the role it shows comes from that read, never from the
    /// metadata). The metadata is visible to the room's participants, as the role is in the people list. A participant
    /// that is not in the room is success and the signal is lost: the page also reads that list after every media session
    /// of its own that connects (the first one of a window too), which covers a change made while it had none.
    /// </summary>
    Task SetRoleSignalAsync(MediaRoomRef room, Guid userId, CallParticipantRole role, long version, CancellationToken cancellationToken);

    /// <summary>
    /// A removal (T5, P30: only a real removal revokes): disconnects the participant from the room and writes the
    /// revocation moment, so that no token of the person for this room issued before it is accepted again.
    /// </summary>
    Task RemoveParticipantAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// P30: drops the participant's connection without a revocation of the last minute (a seat that left, a seat whose
    /// session ended, a connection that holds no seat): the person may come back at once with a token issued now. With
    /// LiveKit's revocation on, its own minute of leeway still refuses the person's tokens older than a minute.
    /// </summary>
    Task DisconnectParticipantAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken);

    /// <summary>Deletes the room (the call ended; LiveKit would keep an empty room open for its own timeout).</summary>
    Task DeleteRoomAsync(MediaRoomRef room, CancellationToken cancellationToken);

    /// <summary>The reconciliation's view of one node (T4): its rooms with their LiveKit ids and connected participants.</summary>
    /// <exception cref="MediaNodeUnavailableException">The node did not answer (the reconciliation then leaves its calls to the move of T6).</exception>
    Task<IReadOnlyList<MediaRoomListing>> ListRoomsAsync(string nodeName, CancellationToken cancellationToken);

    /// <summary>
    /// P29: asks one node for one call's room (LiveKit's <c>ListRooms</c> with the room's name; no participant is read):
    /// LiveKit's room id when the room exists there, null when it does not. "Where is my call" uses it to see a room the node
    /// lost (a restart between two probes) and to make it again.
    /// </summary>
    /// <exception cref="MediaNodeUnavailableException">The node did not answer: never "no room" (the node's health is the probe's business).</exception>
    Task<string?> RoomIdAsync(string nodeName, Guid callId, CancellationToken cancellationToken);

    /// <summary>
    /// The last health of every configured node, from the implementation's probe (readiness, <c>doctor</c>, the admin
    /// screens of wave 2, and the call endpoints' quick 503 when none is healthy). A snapshot; no network call.
    /// </summary>
    IReadOnlyList<MediaNodeHealth> Health { get; }
}

/// <summary>Where a call's room lives (T6): the node, LiveKit's room id, and the call (the room's name).</summary>
/// <param name="NodeName">The configured media node.</param>
/// <param name="RoomId">The room id LiveKit gave.</param>
/// <param name="CallId">The call; the room's name is <see cref="MediaNames.RoomName"/> of it.</param>
public sealed record MediaRoomRef(string NodeName, string RoomId, Guid CallId);

/// <summary>What a client is handed to connect (the vocabulary's "signalling address and token").</summary>
/// <param name="SignalUrl">The signalling address on the node's own origin; opaque to the client (its shape is m5-media-proxy's).</param>
/// <param name="Token">The access token: valid for a short time and meant to be used at once. A credential.</param>
/// <param name="ExpiresAt">When the token stops being accepted for a first connection.</param>
public sealed record MediaSeat(string SignalUrl, string Token, DateTimeOffset ExpiresAt)
{
    /// <summary>Never prints the token or the address (the client library carries the token in the address's query).</summary>
    public override string ToString() => $"MediaSeat {{ ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>
/// The grants of one seat's token (T5: every grant written out, because LiveKit treats an absent grant as given; T9:
/// a webinar's viewer may not publish). Pure.
/// </summary>
/// <param name="CanPublish">May publish camera, microphone and screen.</param>
/// <param name="CanPublishData">May send data messages.</param>
/// <param name="CanSubscribe">May receive others' tracks.</param>
public sealed record MediaGrants(bool CanPublish, bool CanPublishData, bool CanSubscribe)
{
    /// <summary>
    /// The grants of a role: a webinar's <see cref="CallParticipantRole.Viewer"/> subscribes only; everyone else
    /// publishes and subscribes. No seat is ever a room administrator, hidden, or a recorder.
    /// </summary>
    public static MediaGrants For(CallParticipantRole role) =>
        role == CallParticipantRole.Viewer
            ? new MediaGrants(CanPublish: false, CanPublishData: false, CanSubscribe: true)
            : new MediaGrants(CanPublish: true, CanPublishData: true, CanSubscribe: true);
}

/// <summary>One room on a node, as LiveKit lists it.</summary>
/// <param name="RoomName">LiveKit's room name (a call id in text form, or something that is not ours).</param>
/// <param name="RoomId">LiveKit's room id.</param>
/// <param name="Participants">The participants connected now.</param>
public sealed record MediaRoomListing(string RoomName, string RoomId, IReadOnlyList<MediaParticipantListing> Participants);

/// <summary>One connected participant, as LiveKit lists it.</summary>
/// <param name="Identity">The identity (a user id in text form, or something that is not ours).</param>
/// <param name="MediaSessionId">LiveKit's participant session id.</param>
/// <param name="CanPublish">
/// Whether the connection may publish now (LiveKit's <c>permission.can_publish</c>; false when LiveKit gives no permission).
/// P28's second guard: the reconciliation switches it off for a webinar viewer's seat.
/// </param>
public sealed record MediaParticipantListing(string Identity, string MediaSessionId, bool CanPublish);

/// <summary>The health of one configured media node.</summary>
/// <param name="NodeName">The configured name.</param>
/// <param name="Healthy">The last probe succeeded within the implementation's window.</param>
/// <param name="CheckedAt">When the last probe ended; null before the first.</param>
public sealed record MediaNodeHealth(string NodeName, bool Healthy, DateTimeOffset? CheckedAt);

/// <summary>A media node did not answer, refused us, or has no key; the message names the node, never a credential.</summary>
public sealed class MediaNodeUnavailableException : Exception
{
    /// <summary>Creates the exception.</summary>
    public MediaNodeUnavailableException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public MediaNodeUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public MediaNodeUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
