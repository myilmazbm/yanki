using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;
using Yanki.Media.Proxy;

namespace Yanki.Media.Rooms;

/// <summary>
/// <see cref="IMediaRooms"/> over LiveKit 1.14.0 (T5, T6): placement on the healthy node with the fewest seated
/// participants by our own records, the seat's token, and the room service calls. No member holds or opens a SQL
/// transaction: the one SQL read (<see cref="ICallStore.ReadNodeLoadsAsync"/>, placement) is a plain read made before the
/// room service is called.
/// </summary>
/// <remarks>
/// <para><b>Placement.</b> The candidates are the nodes whose last probe found them healthy
/// (<see cref="MediaNodeRegistry"/>), other than the avoided node when another is healthy. They are ordered by the seated
/// participants of their live calls (<see cref="ICallStore.ReadNodeLoadsAsync"/>) plus the rooms this process placed on
/// them in the last <see cref="RecentWindow"/> (a burst of starts is seated only after its rooms are recorded), then by
/// name. The first that creates the room takes the call; a node that fails is skipped.</para>
/// <para><b>Removal revokes</b> (T5, docs/livekit-windows-spike.md §1.9): every removal writes the revocation moment, so a
/// token issued or refreshed in the minute before it is refused too. LiveKit keeps that list in its memory only; the
/// server's own removed list stays the second guard (the state machine never seats a removed person, and the join
/// webhook of one is answered with another removal).</para>
/// </remarks>
public sealed class LiveKitMediaRooms : IMediaRooms
{
    /// <summary>How long a placement made here counts on its node before the call's seats are recorded.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How far after the removal the revocation moment is written (<c>revoke_token_ts</c>; LiveKit refuses a token whose
    /// <c>nbf</c> is earlier, in whole seconds, and takes a moment within a minute of its own clock).
    /// </summary>
    public static readonly TimeSpan RevocationMargin = TimeSpan.FromSeconds(1);

    private const int ListingParallelism = 8;
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private readonly MediaNodeRegistry _nodes;
    private readonly LiveKitRoomService _service;
    private readonly IMediaNodeKeyStore _keys;
    private readonly MediaSignalAddress _signal;
    private readonly ICallStore _calls;
    private readonly IOptions<MediaOptions> _options;
    private readonly LiveKitMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<LiveKitMediaRooms> _logger;
    private readonly LogRateGate _noNodeGate;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<long>> _recent = new(StringComparer.Ordinal);

    /// <summary>Creates the media rooms.</summary>
    public LiveKitMediaRooms(
        MediaNodeRegistry nodes,
        LiveKitRoomService service,
        IMediaNodeKeyStore keys,
        MediaSignalAddress signal,
        ICallStore calls,
        IOptions<MediaOptions> options,
        LiveKitMetrics metrics,
        TimeProvider time,
        ILogger<LiveKitMediaRooms> logger)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _nodes = nodes;
        _service = service;
        _keys = keys;
        _signal = signal;
        _calls = calls;
        _options = options;
        _metrics = metrics;
        _time = time;
        _logger = logger;
        _noNodeGate = new LogRateGate(LogInterval, time);
    }

    /// <inheritdoc />
    public IReadOnlyList<MediaNodeHealth> Health => _nodes.Snapshot();

    /// <inheritdoc />
    public async Task<MediaRoomRef?> CreateRoomAsync(Guid callId, string? avoidNode, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> healthy = _nodes.HealthyNames();
        if (healthy.Count == 0)
        {
            NoNode();
            return null;
        }

        List<string> candidates = healthy.Where(n => !string.Equals(n, avoidNode, StringComparison.Ordinal)).ToList();
        if (candidates.Count == 0)
        {
            candidates = [.. healthy];
        }

        if (candidates.Count > 1)
        {
            IReadOnlyDictionary<string, int> loads = await _calls.ReadNodeLoadsAsync(cancellationToken).ConfigureAwait(false);
            long now = _time.GetTimestamp();
            candidates = candidates
                .OrderBy(n => (loads.TryGetValue(n, out int seated) ? seated : 0) + Recent(n, now))
                .ThenBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        string roomName = MediaNames.RoomName(callId);
        foreach (string node in candidates)
        {
            try
            {
                LiveKitRoom room = await _service.CreateRoomAsync(node, roomName, cancellationToken).ConfigureAwait(false);
                _recent.GetOrAdd(node, _ => new ConcurrentQueue<long>()).Enqueue(_time.GetTimestamp());
                _metrics.Placement("placed");
                return new MediaRoomRef(node, room.Sid, callId);
            }
            catch (MediaNodeUnavailableException)
            {
                // Logged and reported by the room service; the next candidate is tried.
            }
        }

        NoNode();
        return null;
    }

    /// <inheritdoc />
    public async ValueTask<MediaSeat> IssueSeatAsync(MediaRoomRef room, Guid userId, MediaGrants grants, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(grants);
        if (!_nodes.IsConfigured(room.NodeName))
        {
            throw new MediaNodeUnavailableException("The call's media node is not configured any more.");
        }

        Uri signal = _signal.For(room.NodeName)
                     ?? throw new MediaNodeUnavailableException("No signalling address: Yanki:Server:PublicUrl is not set.");

        MediaNodeKey? key;
        try
        {
            key = await _keys.GetAsync(room.NodeName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is System.Data.Common.DbException or DataUnavailableException
                                       or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            throw new MediaNodeUnavailableException($"Media node '{room.NodeName}''s key cannot be read on this node ({ex.GetType().Name}).");
        }

        if (key is null)
        {
            throw new MediaNodeUnavailableException($"Media node '{room.NodeName}' has no key.");
        }

        DateTimeOffset now = _time.GetUtcNow();
        TimeSpan lifetime = TimeSpan.FromSeconds(_options.Value.TokenLifetimeSeconds);
        string token = LiveKitTokens.Seat(key, MediaNames.RoomName(room.CallId), userId.ToString("D"), grants, now, lifetime);
        DateTimeOffset expires = DateTimeOffset.FromUnixTimeSeconds((now + lifetime).ToUnixTimeSeconds());
        return new MediaSeat(signal.ToString(), token, expires);
    }

    /// <inheritdoc />
    public async Task MuteMicrophoneAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        string roomName = MediaNames.RoomName(room.CallId);
        string identity = userId.ToString("D");
        LiveKitParticipant? participant = await _service.GetParticipantAsync(room.NodeName, roomName, identity, cancellationToken).ConfigureAwait(false);
        if (participant is null)
        {
            return;
        }

        foreach (LiveKitTrack track in participant.Tracks)
        {
            if (track.Source == "MICROPHONE" && !track.Muted)
            {
                await _service.MuteTrackAsync(room.NodeName, roomName, identity, track.Sid, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Not yet a revocation: LiveKit refuses afterwards only the person's tokens issued more than a minute before
    /// (<see cref="LiveKitRoomService.UpdatePermissionAsync"/>), so a seat token or refreshed token of the last minute
    /// still grants publish on a reconnect. The guard for that is open (the lead's decision).
    /// </remarks>
    public Task SetCanPublishAsync(MediaRoomRef room, Guid userId, bool canPublish, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        MediaGrants grants = MediaGrants.For(canPublish ? CallParticipantRole.Participant : CallParticipantRole.Viewer);
        return _service.UpdatePermissionAsync(room.NodeName, MediaNames.RoomName(room.CallId), userId.ToString("D"), grants, cancellationToken);
    }

    /// <inheritdoc />
    public Task SetRoleSignalAsync(MediaRoomRef room, Guid userId, CallParticipantRole role, long version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        return _service.UpdateParticipantMetadataAsync(
            room.NodeName, MediaNames.RoomName(room.CallId), userId.ToString("D"), MediaNames.RoleSignal(role, version), cancellationToken);
    }

    /// <inheritdoc />
    public Task RemoveParticipantAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        // One second ahead: a token whose nbf is this very second (LiveKit's refresh at a join just before) is revoked too;
        // a token we issue for the person afterwards is at most this second late to be accepted. Only a real removal comes
        // here (P30); a seat that left or lost its session, and a connection without a seat, are dropped by
        // DisconnectParticipantAsync, which writes no revocation moment.
        return _service.RemoveParticipantAsync(
            room.NodeName, MediaNames.RoomName(room.CallId), userId.ToString("D"), _time.GetUtcNow() + RevocationMargin, cancellationToken);
    }

    /// <inheritdoc />
    public Task DisconnectParticipantAsync(MediaRoomRef room, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        return _service.RemoveParticipantAsync(room.NodeName, MediaNames.RoomName(room.CallId), userId.ToString("D"), revokeBefore: null, cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteRoomAsync(MediaRoomRef room, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(room);
        return _service.DeleteRoomAsync(room.NodeName, MediaNames.RoomName(room.CallId), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaRoomListing>> ListRoomsAsync(string nodeName, CancellationToken cancellationToken)
    {
        IReadOnlyList<LiveKitRoom> rooms = await _service.ListRoomsAsync(nodeName, names: null, cancellationToken).ConfigureAwait(false);
        var listings = new MediaRoomListing?[rooms.Count];
        await Parallel.ForAsync(0, rooms.Count, new ParallelOptions { MaxDegreeOfParallelism = ListingParallelism, CancellationToken = cancellationToken },
            async (i, token) =>
            {
                LiveKitRoom room = rooms[i];
                IReadOnlyList<LiveKitParticipant>? participants =
                    await _service.ListParticipantsAsync(nodeName, room.Name, token).ConfigureAwait(false);

                // A room that vanished between the two listings is left out: listed empty, its call's seats would be
                // reported absent and the call ended for a missing room (P29 forbids it); left out, it is made again.
                listings[i] = participants is null
                    ? null
                    : new MediaRoomListing(
                        room.Name,
                        room.Sid,
                        participants.Select(static p => new MediaParticipantListing(p.Identity, p.Sid, p.CanPublish)).ToArray());
            }).ConfigureAwait(false);
        return listings.OfType<MediaRoomListing>().ToArray();
    }

    /// <inheritdoc />
    public async Task<string?> RoomIdAsync(string nodeName, Guid callId, CancellationToken cancellationToken)
    {
        string roomName = MediaNames.RoomName(callId);
        IReadOnlyList<LiveKitRoom> rooms = await _service.ListRoomsAsync(nodeName, [roomName], cancellationToken).ConfigureAwait(false);
        return rooms.FirstOrDefault(r => string.Equals(r.Name, roomName, StringComparison.Ordinal))?.Sid;
    }

    private int Recent(string node, long now)
    {
        if (!_recent.TryGetValue(node, out ConcurrentQueue<long>? placed))
        {
            return 0;
        }

        long window = (long)(RecentWindow.TotalSeconds * _time.TimestampFrequency);
        while (placed.TryPeek(out long at) && now - at > window)
        {
            placed.TryDequeue(out _);
        }

        return placed.Count;
    }

    private void NoNode()
    {
        _metrics.Placement("none");
        if (_logger.IsEnabled(LogLevel.Warning) && _noNodeGate.TryEnter(out long suppressed))
        {
            int configured = _nodes.Names.Count;
            LiveKitLog.NoHealthyNode(_logger, configured, suppressed);
        }
    }
}
