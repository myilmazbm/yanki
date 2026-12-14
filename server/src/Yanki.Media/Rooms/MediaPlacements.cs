using Microsoft.Extensions.Logging;
using Yanki.Core.Calls;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;

namespace Yanki.Media.Rooms;

/// <summary>
/// T6: placing a call's room and moving it, guarded, for the call code (m5-calls: a start after its commit, and
/// <c>locate</c> when the call's node is not healthy). One SQL statement guards the placement
/// (<see cref="ICallStore.SetPlacementAsync"/>, no transaction around any room service call): the first request wins and
/// every other one gets the same placement, so everyone ends on the same node.
/// </summary>
/// <remarks>
/// A move creates the room on another healthy node (the failed node is avoided while another is healthy), records it
/// only while the call is still on the node the move was decided on, and then deletes the old room when the old node
/// answers. A request that loses the race deletes the room it made when that is not the winner's room. A room that
/// cannot be deleted (the old node is still away) is left for the reconciliation: when the node comes back with it, the
/// room is not the call's placement, its events are ignored by the state machine, and the reconciliation deletes it.
/// </remarks>
public sealed class MediaPlacements(
    IMediaRooms rooms,
    ICallStore calls,
    MediaNodeRegistry nodes,
    LiveKitMetrics metrics,
    ILogger<MediaPlacements> logger)
{
    /// <summary>
    /// Places the call when it is not placed (<paramref name="current"/> null) or moves it off <paramref name="current"/>'s
    /// node; the caller asks for a move only when that node is not healthy (<see cref="NeedsMove"/>).
    /// </summary>
    /// <param name="callId">The call.</param>
    /// <param name="current">The placement the decision was made on (the call's <c>media_node</c> and <c>media_room_id</c>), or null.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The placement in force, or why there is none.</returns>
    public async Task<MediaPlacementResult> PlaceAsync(Guid callId, CallPlacement? current, CancellationToken cancellationToken)
    {
        MediaRoomRef? created = await rooms.CreateRoomAsync(callId, current?.NodeName, cancellationToken).ConfigureAwait(false);
        if (created is null)
        {
            return new MediaPlacementResult(MediaPlacementOutcome.NoHealthyNode, null);
        }

        var mine = new CallPlacement(created.NodeName, created.RoomId);
        CallPlacement? found = await calls.SetPlacementAsync(callId, current?.NodeName, mine, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            // The call ended meanwhile: the room just made has no call.
            await DeleteQuietlyAsync(created, cancellationToken).ConfigureAwait(false);
            return new MediaPlacementResult(MediaPlacementOutcome.CallEnded, null);
        }

        if (found != mine)
        {
            // Another request placed or moved the call first; drop this room unless it is the same one.
            if (!string.Equals(found.NodeName, mine.NodeName, StringComparison.Ordinal))
            {
                await DeleteQuietlyAsync(created, cancellationToken).ConfigureAwait(false);
            }

            return new MediaPlacementResult(MediaPlacementOutcome.Placed, found);
        }

        if (current is not null && !string.Equals(current.NodeName, mine.NodeName, StringComparison.Ordinal))
        {
            metrics.Placement("moved");
            string from = current.NodeName;
            string to = mine.NodeName;
            LiveKitLog.RoomMoved(logger, callId, from, to);
            if (nodes.IsConfigured(current.NodeName))
            {
                await DeleteQuietlyAsync(new MediaRoomRef(current.NodeName, current.RoomId, callId), cancellationToken).ConfigureAwait(false);
            }
        }

        return new MediaPlacementResult(MediaPlacementOutcome.Placed, mine);
    }

    /// <summary>
    /// Whether a call on <paramref name="placement"/> must move (T6): not placed yet, its node no longer configured, or
    /// its node not healthy by this node's probe.
    /// </summary>
    /// <remarks>
    /// Not covered: a media node that restarts faster than <see cref="MediaNodeRegistry.FailuresToUnhealthy"/> probe periods
    /// (a service restart, an update) is never unhealthy here, but its rooms are gone (<c>room.auto_create</c> is off), so
    /// every reconnect is refused and this answers "stay" until the reconciliation ends the call. Checking that the room
    /// still exists with the recorded id changes T6's rule and m5-calls' use of this class: the lead's decision.
    /// </remarks>
    public bool NeedsMove(CallPlacement? placement) =>
        placement is null || !nodes.IsHealthy(placement.NodeName);

    private async Task DeleteQuietlyAsync(MediaRoomRef room, CancellationToken cancellationToken)
    {
        try
        {
            await rooms.DeleteRoomAsync(room, cancellationToken).ConfigureAwait(false);
        }
        catch (MediaNodeUnavailableException)
        {
            if (logger.IsEnabled(LogLevel.Debug))
            {
                Guid callId = room.CallId;
                string node = room.NodeName;
                LiveKitLog.RoomLeftBehind(logger, callId, node, nameof(MediaNodeUnavailableException));
            }
        }
    }
}

/// <summary>What <see cref="MediaPlacements.PlaceAsync"/> did.</summary>
/// <param name="Outcome">Placed, no healthy node, or the call ended.</param>
/// <param name="Placement">The placement in force when placed.</param>
public sealed record MediaPlacementResult(MediaPlacementOutcome Outcome, CallPlacement? Placement);

/// <summary>The outcome of a placement.</summary>
public enum MediaPlacementOutcome
{
    /// <summary>The call is placed (by this request or by another one first).</summary>
    Placed,

    /// <summary>No healthy media node could take the room: the caller applies <c>CallPlacementFailedEvent</c> (503).</summary>
    NoHealthyNode,

    /// <summary>The call ended meanwhile.</summary>
    CallEnded,
}
