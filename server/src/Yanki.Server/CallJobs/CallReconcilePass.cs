using System.Text.Json;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Data.Calls;
using Yanki.Media.Rooms;
using Yanki.Media.Webhook;

namespace Yanki.Server.CallJobs;

/// <summary>
/// M5 (T4, T5, T6, P1, P20, P28–P30): the reconciliation chain's pass, every <see cref="IntervalSeconds"/> seconds on one
/// <c>api</c> node. LiveKit's webhooks are not guaranteed to arrive, so the pass compares our records with what each
/// healthy media node really holds and reports every difference as the event the webhook would have been
/// (<see cref="IMediaEvents"/>; the state machine decides, the store's guards make a stale report harmless). Nothing of
/// LiveKit is called inside a SQL transaction: every read and every write here is its own statement.
/// </summary>
/// <remarks>
/// <para><b>Order.</b> (1) Every live call with its rows (<see cref="ICallStore.ReadLiveCallsAsync"/>, page by page): each
/// seat whose session ended is taken out (<see cref="CallSeatSessionEndedEvent"/>, P1; the seat's connection is dropped
/// without a revocation, P30); a call whose seat cannot be ended now is logged (5112) and the pass goes on. (2) The cards
/// that are still missing (<see cref="CallCards.RecoverAsync"/>), before any media node, so a slow node that uses up the
/// pass's budget cannot keep them waiting; then P19's backstop (<see cref="CallMembershipBackstop"/>, one set-based statement
/// and its own share of the budget). (3) For each media node whose last probe found it healthy, its rooms and their
/// participants (<see cref="IMediaRooms.ListRoomsAsync"/>; a room that vanished between LiveKit's two listings is not in
/// it), read after step 1's SQL, so a call placed meanwhile is not in our view and is left alone. A node that does not
/// answer is skipped: a slow or dead node never ends a call here; that is the placement's and the health probe's
/// business (T6).</para>
/// <para><b>For a live call of ours placed on the node:</b>
/// its room is missing, or has another LiveKit id than ours (the node restarted between two probes and lost it): the room
/// is made again with the call's current placement (<see cref="MediaPlacements.PlaceAsync"/>, P29; the same node unless
/// another healthy one exists), never a reason to end the call; the store's guarded placement marks every seat "media gone
/// since" the change (P46 as P48's special case: the people of a call whose placement changed come back one by one; every
/// change counts, whoever made it, a client's move alike), and a seat nobody brings back is found left by step 4 once
/// <see cref="CallRules.MediaGoneGrace"/> (45 s) has passed. "Where is my call" does the same when a client asks first
/// (<see cref="CallRoomCheck"/>, P29's other half); both take the same guarded path, so whichever comes first places the
/// room and the other finds it. Otherwise, per participant listed: a seat that has not reported this LiveKit session, or
/// whose media is marked gone, gets it (<see cref="IMediaEvents.ParticipantJoinedAsync"/>: a lost <c>participant_joined</c>;
/// the mark goes); a person on the call's removed list
/// is removed again with the revocation moment written (the same event: the state machine drops whoever is connected
/// without a seat); so is a person no longer a member of the call's conversation (the event reads the membership for a
/// connection without a seat: a revocation lost at the end of membership is written again, P36); anyone else connected
/// without a seat (a member who left the call) is only dropped and may come back at once (P30). Per seat not
/// listed and not marked yet: <see cref="IMediaEvents.ParticipantAbsentAsync"/> (a lost <c>participant_left</c>), matched by
/// the session id our row holds so an old connection's absence never marks a new seat; it marks the seat and ends nothing
/// (P48). A seat taken less than
/// <see cref="CallRules.SeatConnectGrace"/> ago (30 s) that has reported no session yet is neither reported absent (the
/// state machine's rule) nor bound to a listed session (here): LiveKit lists a participant before its media is active and
/// posts <c>participant_joined</c> only once it is, and a seat just moved to another device is still listed with the old
/// device's connection until the new one arrives. Thirty seconds covers a slow start, not a stuck one; the next pass
/// decides.</para>
/// <para><b>For a room that is not a live call of ours on the node:</b> a <c>doctor</c> probe room is skipped (not
/// counted); a name that is not a call id, or a call id we do not have, is a foreign room: counted, logged once per pass
/// and node (5104), <b>left alone</b> (an operator may have made it); the room of a call that ended is deleted; the room
/// of a live call placed on another node (a ghost after a move, on a node that came back) is deleted when it is seen in two
/// passes in a row with the same LiveKit id (one pass alone could be a move between its room's creation and its record).
/// The room of a live call not placed yet is left alone (its start may be placing it now); the call itself is not: the
/// ring pass applies its ring deadline, and this pass ends one with no ring deadline after <see cref="UnplacedLimit"/>
/// (P20, below).</para>
/// <para><b>P28's second guard.</b> A webinar viewer's seat whose listed connection may publish
/// (<see cref="MediaParticipantListing.CanPublish"/>) has publishing switched off (<see cref="IMediaRooms.SetCanPublishAsync"/>),
/// counted and logged (5113), after the seat is read again (a promotion that committed since step 1 is not undone). It
/// should never happen once a demotion drops the person and re-admits them with a viewer's token; if it does, somebody got
/// in with an old publisher's token.</para>
/// <para><b>P20.</b> A live call never placed and with no ring deadline (a meeting whose start died before its placement)
/// is ended as failed once older than <see cref="UnplacedLimit"/>; a ringing one is the ring pass's (its deadline).</para>
/// <para><b>(4) P48: the seats whose media stayed gone.</b> Last, after every node's comparison bound whoever is back: each
/// seat that step 1 read marked "media gone since" at least <see cref="CallRules.MediaGoneGrace"/> before the pass is found
/// left (<see cref="CallMediaGoneTimeoutEvent"/>, guarded by the mark it was read with: a mark cleared or renewed since
/// changes nothing). It is judged from SQL for every live call, whatever its media node is doing (unhealthy, not answering,
/// answering slowly, no longer configured): step 3 stops once the pass has run <see cref="NodesShare"/> (5121), so slow
/// nodes or many rooms cannot use up the budget before this step, and no mark is left without a judge; the chain runs while any call lives (P41) and is taken over
/// when its node dies. A seat is found left no earlier than the grace after its mark and no later than the grace plus one
/// pass interval (and the poll and the pass's own time) after it: the judge is this pass, every
/// <see cref="IntervalSeconds"/> s, so no timer of its own and no index is needed.</para>
/// </remarks>
internal sealed class CallReconcilePass(
    ICallStore store,
    IMediaEvents events,
    CallTransitions transitions,
    CallCards cards,
    IServiceProvider services,
    CallJobsMetrics metrics,
    TimeProvider time,
    ILogger<CallReconcilePass> logger) : CallJobPass
{
    /// <summary>The job type and the chain's key.</summary>
    public const string Type = "call-reconcile";

    /// <summary>Seconds from a pass to the next (T4: thirty).</summary>
    public const int IntervalSeconds = 30;

    /// <summary>Live calls per page of the SQL read.</summary>
    public const int PageSize = 500;

    /// <summary>The ghost rooms a pass hands on to the next one at most.</summary>
    public const int MaxHandedGhosts = 1_000;

    /// <summary>Missing cards written per pass at most.</summary>
    public const int MaxCardsPerPass = 200;

    /// <summary>How long after its end a call's card is left to the trigger before the recovery writes it.</summary>
    public static readonly TimeSpan CardGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// P20: how long a live call with no ring deadline may stay unplaced before the pass ends it as failed: longer than a
    /// placement takes (a room service attempt, its one retry, and the guarded record: seconds), so only a call whose start
    /// died between its row and its placement is ended here.
    /// </summary>
    public static readonly TimeSpan UnplacedLimit = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after the pass's start step 3 (the media nodes) may run: the budget (25 s) less five seconds, so step 4, the
    /// only judge of a seat marked "media gone" (P48: SQL statements, no media node), always runs before the chain cancels
    /// the pass.
    /// </summary>
    public static readonly TimeSpan NodesShare = TimeSpan.FromSeconds(20);

    private readonly Lazy<IMediaRooms?> _rooms = new(() => services.GetService<IMediaRooms>());
    private readonly Lazy<MediaPlacements?> _placements = new(() => services.GetService<MediaPlacements>());

    /// <inheritdoc />
    public override string Name => "reconcile";

    /// <inheritdoc />
    public override string JobType => Type;

    /// <inheritdoc />
    public override TimeSpan Interval => TimeSpan.FromSeconds(IntervalSeconds);

    /// <inheritdoc />
    public override TimeSpan PollInterval => TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public override TimeSpan HousekeepingInterval => TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public override TimeSpan StaleClaim => TimeSpan.FromSeconds(40);

    /// <inheritdoc />
    public override TimeSpan Budget => TimeSpan.FromSeconds(25);

    /// <inheritdoc />
    public override async Task<string?> RunAsync(string state, CancellationToken cancellationToken)
    {
        ReconcileResult result = await PassAsync(ReadGhosts(state), cancellationToken);
        if (logger.IsEnabled(LogLevel.Debug))
        {
            int calls = result.LiveCalls;
            int nodes = result.NodesListed;
            int differences = result.Differences;
            int written = result.CardsWritten;
            CallJobsLog.ReconcilePass(logger, calls, nodes, differences, written);
        }

        return WriteGhosts(result.Ghosts);
    }

    /// <summary>One pass. <paramref name="ghosts"/> are the rooms the previous pass saw as ghosts (<c>node|room id</c>).</summary>
    public async Task<ReconcileResult> PassAsync(IReadOnlySet<string> ghosts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ghosts);
        long started = time.GetTimestamp();
        DateTime now = transitions.Now();
        var result = new ReconcileResult();

        // (1) Every live call, and the seats whose session ended (P1).
        var byNode = new Dictionary<string, List<CallSnapshot>>(StringComparer.Ordinal);
        List<(CallSnapshot Call, CallSeat Seat)>? gone = null;
        LiveCallCursor? cursor = null;
        while (true)
        {
            IReadOnlyList<LiveCallRead> page = await store.ReadLiveCallsAsync(cursor, PageSize, now, cancellationToken);
            foreach (LiveCallRead read in page)
            {
                result.LiveCalls++;
                CallSnapshot call = read.Call;
                call = await EndSessionsAsync(call, read.EndedSeatSessions, result, cancellationToken);
                call = await EndUnplacedAsync(call, now, result, cancellationToken);

                if (call.IsLive && call.MediaNode is { } node && call.MediaRoomId is not null)
                {
                    if (!byNode.TryGetValue(node, out List<CallSnapshot>? list))
                    {
                        byNode[node] = list = [];
                    }

                    list.Add(call);
                }

                if (call.IsLive)
                {
                    foreach (CallSeat seat in call.Participants)
                    {
                        if (seat is { State: CallParticipantState.Joined, MediaGoneAt: { } since } && CallRules.MediaGoneLongEnough(since, now))
                        {
                            (gone ??= []).Add((call, seat));
                        }
                    }
                }
            }

            if (page.Count < PageSize)
            {
                break;
            }

            cursor = LiveCallCursor.After(page[^1]);
        }

        // (2) The cards a node that ended a call did not write (it died, or the write failed). Before the media nodes:
        // slow nodes can use up the pass's budget, and the cards must not wait for them.
        result.CardsWritten = await cards.RecoverAsync(now, CardGrace, MaxCardsPerPass, cancellationToken);

        // P19's backstop: whoever still rings or sits in a call of a conversation they left (CallMembershipBackstop; its own share of the budget).
        result.Differences += services.GetService<CallMembershipBackstop>() is { } members ? await members.RunAsync(cancellationToken) : 0;

        // (3) Each healthy node's rooms against our calls on it, within its share of the pass (NodesShare, from the pass's
        // start): slow nodes or many rooms stop here, never step 4.
        if (_rooms.Value is { } rooms)
        {
            await CompareNodesAsync(rooms, byNode, ghosts, now, started, result, cancellationToken);
        }

        // (4) P48: the seats whose media stayed gone for the whole grace, after step 3 bound whoever is back.
        if (gone is not null)
        {
            await EndGoneAsync(gone, result, cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Step 3 for every healthy node, stopped once the pass has run <see cref="NodesShare"/>: a node that passes the health
    /// probe but answers slowly costs seconds per request (its listing, each room's participants, each repair), and two of
    /// them or many rooms would otherwise use up the whole budget, the chain would cancel the pass, and step 4 (the only
    /// judge of a marked seat, P48) would never run. What step 3 did not reach is the next pass's.
    /// </summary>
    private async Task CompareNodesAsync(
        IMediaRooms rooms,
        Dictionary<string, List<CallSnapshot>> byNode,
        IReadOnlySet<string> ghosts,
        DateTime now,
        long started,
        ReconcileResult result,
        CancellationToken cancellationToken)
    {
        TimeSpan left = NodesShare - time.GetElapsedTime(started);
        IReadOnlyList<MediaNodeHealth> nodes = rooms.Health;
        int current = 0;
        using var share = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, share.Token);
        try
        {
            for (; current < nodes.Count; current++)
            {
                linked.Token.ThrowIfCancellationRequested();
                MediaNodeHealth health = nodes[current];
                if (!health.Healthy)
                {
                    continue;
                }

                IReadOnlyList<MediaRoomListing> listing;
                try
                {
                    listing = await rooms.ListRoomsAsync(health.NodeName, linked.Token);
                }
                catch (MediaNodeUnavailableException ex) when (!share.IsCancellationRequested)
                {
                    string node = health.NodeName;
                    string error = ex.GetType().Name;
                    CallJobsLog.ListingFailed(logger, node, error);
                    continue;
                }

                result.NodesListed++;
                IReadOnlyList<CallSnapshot> ours = byNode.TryGetValue(health.NodeName, out List<CallSnapshot>? found) ? found : [];
                await CompareNodeAsync(rooms, health.NodeName, listing, ours, ghosts, now, result, linked.Token);
            }

            return;
        }
        catch (OperationCanceledException) when (share.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The share ran out.
        }
        catch (MediaNodeUnavailableException) when (share.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The share ran out while a request waited (a media client may report its cancelled request so).
        }

        long shareMs = (long)NodesShare.TotalMilliseconds;
        int nodesLeft = nodes.Count - current;
        metrics.Action("nodes_share_used");
        CallJobsLog.NodesShareUsed(logger, shareMs, nodesLeft);
    }

    /// <summary>
    /// P48: each seat read marked for the whole grace is found left. The event carries the mark it was read with: a seat
    /// whose media came back in step 3 (or by a webhook meanwhile) has no mark or another one, and the guarded write of a
    /// changed call decides again on what it finds.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call failing must not stop the pass; the next pass reads the mark again.")]
    private async Task EndGoneAsync(List<(CallSnapshot Call, CallSeat Seat)> gone, ReconcileResult result, CancellationToken cancellationToken)
    {
        var latest = new Dictionary<Guid, CallSnapshot>();
        foreach ((CallSnapshot read, CallSeat seat) in gone)
        {
            CallSnapshot call = latest.GetValueOrDefault(read.CallId, read);
            Guid callId = call.CallId;
            Guid user = seat.UserId;
            DateTime since = seat.MediaGoneAt!.Value;
            try
            {
                CallTransitionResult applied = await transitions.RunAsync(
                    call, _ => new CallMediaGoneTimeoutEvent(user, since), actor: null, veto: null, cancellationToken);
                if (applied.Call is { } after)
                {
                    latest[callId] = after;
                }

                if (applied.Applied)
                {
                    result.Differences++;
                    metrics.Action("media_gone");
                    long goneSeconds = (long)CallRules.MediaGoneGrace.TotalSeconds;
                    CallJobsLog.MediaGoneEnded(logger, callId, goneSeconds);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string error = ex.GetType().Name;
                CallJobsLog.MediaGoneFailed(logger, callId, error);
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call failing must not stop the pass; the next pass reads the ended session again.")]
    private async Task<CallSnapshot> EndSessionsAsync(
        CallSnapshot call, IReadOnlyList<CallSeatSessionEndedEvent> endedSessions, ReconcileResult result, CancellationToken cancellationToken)
    {
        foreach (CallSeatSessionEndedEvent ended in endedSessions)
        {
            try
            {
                CallTransitionResult applied = await transitions.RunAsync(call, _ => ended, actor: null, veto: null, cancellationToken);
                if (applied.Applied)
                {
                    result.Differences++;
                    metrics.Action("session_ended");
                }

                call = applied.Call ?? call;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Guid callId = call.CallId;
                string error = ex.GetType().Name;
                CallJobsLog.SessionEndedFailed(logger, callId, error);
                break;
            }
        }

        return call;
    }

    /// <summary>
    /// P20: a live call that was never placed and has no ring deadline to end it (a meeting whose start died before its
    /// placement) ends as failed once it is older than <see cref="UnplacedLimit"/>. The event's guard refuses it when a
    /// request placed the call meanwhile. Announced to nobody, it gets no card, and its end reaches only its conversation.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call failing must not stop the pass; the next pass finds the call again.")]
    private async Task<CallSnapshot> EndUnplacedAsync(CallSnapshot call, DateTime now, ReconcileResult result, CancellationToken cancellationToken)
    {
        if (!call.IsLive || call.MediaNode is not null || call.RingDeadline is not null || now - call.StartedAt <= UnplacedLimit)
        {
            return call;
        }

        Guid callId = call.CallId;
        try
        {
            CallTransitionResult applied = await transitions.RunAsync(call, static _ => new CallPlacementFailedEvent(ExpectedNode: null), actor: null, veto: null, cancellationToken);
            if (applied.Applied)
            {
                result.Differences++;
                metrics.Action("unplaced_ended");
                CallJobsLog.UnplacedEnded(logger, callId);
            }

            return applied.Call ?? call;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string error = ex.GetType().Name;
            CallJobsLog.UnplacedEndFailed(logger, callId, error);
            return call;
        }
    }

    private async Task CompareNodeAsync(
        IMediaRooms rooms,
        string node,
        IReadOnlyList<MediaRoomListing> listing,
        IReadOnlyList<CallSnapshot> ours,
        IReadOnlySet<string> ghosts,
        DateTime now,
        ReconcileResult result,
        CancellationToken cancellationToken)
    {
        var listed = new Dictionary<string, MediaRoomListing>(listing.Count, StringComparer.Ordinal);
        foreach (MediaRoomListing room in listing)
        {
            listed[room.RoomName] = room;
        }

        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (CallSnapshot call in ours)
        {
            string name = MediaNames.RoomName(call.CallId);
            if (!listed.TryGetValue(name, out MediaRoomListing? room) || !string.Equals(room.RoomId, call.MediaRoomId, StringComparison.Ordinal))
            {
                // P29: the room is gone (or is another room than ours); make it again, never end the call for it.
                matched.Add(name);
                await RecreateAsync(call, node, result, cancellationToken);
                continue;
            }

            matched.Add(name);
            await CompareParticipantsAsync(rooms, call, node, room, now, result, cancellationToken);
        }

        int foreign = 0;
        foreach (MediaRoomListing room in listing)
        {
            if (matched.Contains(room.RoomName) || room.RoomName.StartsWith(MediaWebhookEvent.DoctorRoomPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!TryCallId(room.RoomName, out Guid callId) || await store.ReadAsync(callId, cancellationToken) is not { } call)
            {
                foreign++;
                continue;
            }

            if (!call.IsLive)
            {
                await DeleteRoomAsync(rooms, node, room, callId, "ended", result, cancellationToken);
            }
            else if (call.MediaNode is not null && !string.Equals(call.MediaNode, node, StringComparison.Ordinal))
            {
                // A ghost: the call lives on another node. Deleted only when the previous pass saw the same room too.
                string key = GhostKey(node, room.RoomId);
                if (ghosts.Contains(key))
                {
                    await DeleteRoomAsync(rooms, node, room, callId, "ghost", result, cancellationToken);
                }
                else if (result.Ghosts.Count < MaxHandedGhosts)
                {
                    result.Ghosts.Add(key);
                }
            }

            // Otherwise: a live call not placed yet (its start is placing it), or placed here after our read: left alone.
        }

        if (foreign > 0)
        {
            metrics.Action("foreign_room", foreign);
            CallJobsLog.ForeignRooms(logger, node, foreign);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One call's difference failing must not stop the pass; the next pass finds it again.")]
    private async Task CompareParticipantsAsync(
        IMediaRooms rooms, CallSnapshot call, string node, MediaRoomListing room, DateTime now, ReconcileResult result,
        CancellationToken cancellationToken)
    {
        var source = new MediaEventSource(node, room.RoomId, call.CallId);
        var present = new HashSet<Guid>();
        try
        {
            foreach (MediaParticipantListing participant in room.Participants)
            {
                if (!Guid.TryParseExact(participant.Identity, "D", out Guid user) || !CallContract.IsLiveKitId(participant.MediaSessionId))
                {
                    // Not an identity of ours (a hidden or foreign participant): not ours to judge.
                    continue;
                }

                present.Add(user);
                CallSeat? seat = call.SeatOf(user);
                if (seat is { State: CallParticipantState.Joined } &&
                    ((seat.MediaGoneAt is null && string.Equals(seat.MediaSessionId, participant.MediaSessionId, StringComparison.Ordinal)) ||
                     IsConnecting(seat, now)))
                {
                    // In agreement; or a seat so fresh that its own connection may not be listed yet (see the remarks). P28's
                    // second guard: a viewer's seat whose connection may publish has publishing switched off again.
                    if (seat.Role == CallParticipantRole.Viewer && participant.CanPublish)
                    {
                        await GuardViewerAsync(rooms, call.CallId, node, room.RoomId, user, participant.MediaSessionId, now, result, cancellationToken);
                    }

                    continue;
                }

                // A lost join (the seat gets this session; a seat marked "media gone" loses its mark, P48), a removed person
                // or a former member of the conversation back in the room (dropped, revoked), or another connection without
                // a seat (dropped).
                if (await events.ParticipantJoinedAsync(source, user, participant.MediaSessionId, cancellationToken) == MediaEventOutcome.Applied ||
                    seat is null || seat.State != CallParticipantState.Joined)
                {
                    result.Differences++;
                    metrics.Action("joined");
                }
            }

            // P48: an absent seat is marked "media gone since" and ends nothing here (step 4 judges it after the grace); a seat
            // already marked (its session's leave was reported, or the placement changed: P46) keeps its mark.
            foreach (CallSeat seat in call.Participants)
            {
                if (seat.State == CallParticipantState.Joined && seat.MediaGoneAt is null && !present.Contains(seat.UserId) &&
                    await events.ParticipantAbsentAsync(source, seat.UserId, seat.MediaSessionId, cancellationToken) == MediaEventOutcome.Applied)
                {
                    result.Differences++;
                    metrics.Action("absent");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Guid callId = call.CallId;
            string error = ex.GetType().Name;
            CallJobsLog.DifferenceFailed(logger, callId, node, error);
        }
    }

    /// <summary>
    /// P28's second guard for one listed connection. Step 1's snapshot is older than the listing: a viewer promoted to co-host
    /// meanwhile (role written first, publishing switched on after) would otherwise lose publishing for good, since nothing
    /// switches it on again. So the seat is read again before the switch, and once more after it: a promotion that committed
    /// between the two reads may have switched publishing on before ours switched it off, and gets it back.
    /// </summary>
    private async Task GuardViewerAsync(
        IMediaRooms rooms, Guid callId, string node, string roomId, Guid user, string mediaSessionId, DateTime now, ReconcileResult result,
        CancellationToken cancellationToken)
    {
        if (await ReadSeatAsync(callId, node, roomId, user, mediaSessionId, now, cancellationToken) is not { Role: CallParticipantRole.Viewer })
        {
            return;
        }

        var roomRef = new MediaRoomRef(node, roomId, callId);
        await rooms.SetCanPublishAsync(roomRef, user, canPublish: false, cancellationToken);
        if (await ReadSeatAsync(callId, node, roomId, user, mediaSessionId, now, cancellationToken) is { Role: CallParticipantRole.Cohost or CallParticipantRole.Host })
        {
            await rooms.SetCanPublishAsync(roomRef, user, canPublish: true, cancellationToken);
            return;
        }

        result.Differences++;
        metrics.Action("viewer_publish_off");
        CallJobsLog.ViewerCouldPublish(logger, callId, node);
    }

    /// <summary>The person's seat as SQL holds it now, if it is still joined in this room with this listed connection.</summary>
    private async Task<CallSeat?> ReadSeatAsync(
        Guid callId, string node, string roomId, Guid user, string mediaSessionId, DateTime now, CancellationToken cancellationToken)
    {
        if (await store.ReadAsync(callId, cancellationToken) is not { IsLive: true } call ||
            !string.Equals(call.MediaNode, node, StringComparison.Ordinal) ||
            !string.Equals(call.MediaRoomId, roomId, StringComparison.Ordinal))
        {
            return null;
        }

        return call.SeatOf(user) is { State: CallParticipantState.Joined } seat &&
            (string.Equals(seat.MediaSessionId, mediaSessionId, StringComparison.Ordinal) || IsConnecting(seat, now))
            ? seat
            : null;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A room that cannot be made again now is the next pass's.")]
    private async Task RecreateAsync(CallSnapshot seen, string node, ReconcileResult result, CancellationToken cancellationToken)
    {
        if (_placements.Value is not { } placements)
        {
            return;
        }

        try
        {
            // Read again: a move or an end committed since step 1 is not undone by a stale view.
            if (await store.ReadAsync(seen.CallId, cancellationToken) is not { IsLive: true } call ||
                !string.Equals(call.MediaNode, node, StringComparison.Ordinal) ||
                !string.Equals(call.MediaRoomId, seen.MediaRoomId, StringComparison.Ordinal))
            {
                return;
            }

            MediaPlacementResult placed = await placements.PlaceAsync(call.CallId, new CallPlacement(node, call.MediaRoomId!), cancellationToken);
            result.Differences++;
            metrics.Action("room_recreated");
            Guid callId = call.CallId;
            string outcome = placed.Outcome.ToString();
            CallJobsLog.RoomRecreated(logger, callId, node, outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Guid callId = seen.CallId;
            string error = ex.GetType().Name;
            CallJobsLog.DifferenceFailed(logger, callId, node, error);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A room that cannot be deleted now is found again by the next pass.")]
    private async Task DeleteRoomAsync(IMediaRooms rooms, string node, MediaRoomListing room, Guid callId, string reason, ReconcileResult result, CancellationToken cancellationToken)
    {
        try
        {
            await rooms.DeleteRoomAsync(new MediaRoomRef(node, room.RoomId, callId), cancellationToken);
            result.Differences++;
            metrics.Action("room_deleted");
            CallJobsLog.RoomDeleted(logger, node, callId, reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string error = ex.GetType().Name;
            CallJobsLog.DifferenceFailed(logger, callId, node, error);
        }
    }

    /// <summary>A seat taken within the grace that has reported no LiveKit session yet: its client may still be connecting.</summary>
    private bool IsConnecting(CallSeat seat, DateTime now) =>
        seat.MediaSessionId is null && seat.JoinedAt is { } joined && now - joined < transitions.Rules.SeatConnectGrace;

    /// <summary>A room name that is a call id in its canonical form (<see cref="MediaNames.RoomName"/>).</summary>
    private static bool TryCallId(string roomName, out Guid callId) =>
        Guid.TryParseExact(roomName, "D", out callId) && string.Equals(MediaNames.RoomName(callId), roomName, StringComparison.Ordinal);

    private static string GhostKey(string node, string roomId) => node + "|" + roomId;

    internal static IReadOnlySet<string> ReadGhosts(string? state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            GhostState? read = JsonSerializer.Deserialize<GhostState>(state);
            return new HashSet<string>(read?.G ?? [], StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    internal static string? WriteGhosts(IReadOnlyCollection<string> ghosts) =>
        ghosts.Count == 0 ? null : JsonSerializer.Serialize(new GhostState([.. ghosts]));

    private sealed record GhostState(string[]? G);
}

/// <summary>What one reconciliation pass found and did.</summary>
internal sealed class ReconcileResult
{
    /// <summary>Live calls read.</summary>
    public int LiveCalls { get; set; }

    /// <summary>Media nodes whose listing was read.</summary>
    public int NodesListed { get; set; }

    /// <summary>Differences reported or repaired (events applied, rooms made again or deleted).</summary>
    public int Differences { get; set; }

    /// <summary>Missing cards written.</summary>
    public int CardsWritten { get; set; }

    /// <summary>Ghost rooms seen once (<c>node|room id</c>), handed to the next pass.</summary>
    public HashSet<string> Ghosts { get; } = new(StringComparer.Ordinal);
}
