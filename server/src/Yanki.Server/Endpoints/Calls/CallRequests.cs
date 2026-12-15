using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Core.Sessions;
using Yanki.Data.Calls;
using Yanki.Media.LiveKit;
using Yanki.Server.CallJobs;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Calls;

/// <summary>
/// M5 (m5-calls): the bodies of the call routes (docs/protocol.md "Arama uçları (T2, T3, T5, T6)", "Durum makinesi ve
/// yarışlar (T3)"): start, the two reads, accept, decline, cancel, leave, end for everyone, locate. Every write goes
/// through <see cref="CallTransitions"/> with the requester's right to see the call proven by the write itself
/// (<see cref="ICallAccessStore"/>); the answers follow the protocol's order of steps ("the first step that fails
/// answers").
/// </summary>
/// <remarks>
/// No SQL transaction is open while the media side is called: a seat is written and committed first, then its media pair
/// is issued; a room is placed after the call's row exists and recorded with a guarded statement (T6). What is logged:
/// transient failures (no ids of people). The rate buckets (<c>Yanki:Media:CallStartsPerMinute</c> and the others) are
/// per user and node.
/// </remarks>
internal sealed partial class CallRequests
{
    private readonly ICallAccessStore _access;
    private readonly ICallStore _store;
    private readonly CallTransitions _transitions;
    private readonly MediaOptions _media;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly LogRateGate _unavailableGate;
    private readonly TokenBucketSet<Guid> _starts;
    private readonly TokenBucketSet<Guid> _requests;
    private readonly LiveKitMetrics? _metrics;
    private CallRoomCheck? _roomCheck;

    public CallRequests(
        ICallAccessStore access,
        ICallStore store,
        CallTransitions transitions,
        IOptions<MediaOptions> media,
        TimeProvider time,
        ILogger<CallRequests> logger,
        LiveKitMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(media);
        _access = access;
        _store = store;
        _transitions = transitions;
        _media = media.Value;
        _time = time;
        _logger = logger;
        _unavailableGate = new LogRateGate(DataFailureLog.Interval, time);
        _starts = new TokenBucketSet<Guid>(time);
        _requests = new TokenBucketSet<Guid>(time);
        _metrics = metrics;
    }

    private IMediaRooms? Rooms => _transitions.Rooms;

    private bool MediaConfigured => _media.Nodes is { Length: > 0 } && Rooms is not null;

    // ---------------------------------------------------------------------------------------------------------------
    // Start
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary><c>POST /api/v1/conversations/{id}/calls</c>.</summary>
    public async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> StartAsync(
        string id,
        SessionPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        // biçim → 400
        if (await ReadStartAsync(context, cancellationToken) is not { } body)
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            // üye değil ya da konuşma yok → 404; arşivli → 403
            CallStartContext? start = await _access.ReadStartContextAsync(conversationId, principal.UserId, body.RequestId, _media.RingLimit, cancellationToken);
            if (start is null)
            {
                return ChatProblems.NotFound();
            }

            if (start.Archived)
            {
                return ChatProblems.Forbidden();
            }

            // medya yapılandırılmamış → 503
            if (!MediaConfigured)
            {
                return MediaUnavailable();
            }

            // aynı (başlatan, requestId) → 200 o arama, aynı koltuk için yeni çift
            if (start.RepeatedCallId is { } repeated)
            {
                return await RepeatStartAsync(repeated, principal, body.RequestId, cancellationToken);
            }

            // konuşmada canlı arama → 200: çalıyorsa kabul, değilse katılım
            if (start.LiveCallId is { } live)
            {
                return await EnterLiveAsync(live, principal, body.RequestId, cancellationToken);
            }

            // ring ama kanal ya da büyük grup → 422
            CallKind kind = body.Mode == CallStartMode.Meeting
                ? CallKind.Meeting
                : start.Type == ConversationType.Dm ? CallKind.Direct : CallKind.Group;
            if (body.Mode == CallStartMode.Ring && !RingAllowed(start))
            {
                return ChatProblems.Create(StatusCodes.Status422UnprocessableEntity, ChatProblems.Codes.RingNotAllowed, "Ring Not Allowed");
            }

            // başlatma kovası → 429. Only a 201 draws ("yalnız 201 düşer"): every other answer after the draw (no healthy
            // node, a start that lost to the same request or to the conversation's live call, a failed placement, a
            // transient failure) gives the token back.
            double rate = _media.CallStartsPerMinute / 60d;
            if (!_starts.TryTake(principal.UserId, rate, _media.CallStartBurst, out TimeSpan retryAfter))
            {
                return ChatProblems.RateLimited(context, retryAfter);
            }

            Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult> made;
            try
            {
                made = await CreateCallAsync(conversationId, start, body, kind, principal, cancellationToken);
            }
            catch
            {
                _starts.Refund(principal.UserId, rate, _media.CallStartBurst);
                throw;
            }

            if (made.Result is not Created<CallJoinResponse>)
            {
                _starts.Refund(principal.UserId, rate, _media.CallStartBurst);
            }

            return made;
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("POST /api/v1/conversations/{id}/calls", ex);
        }
    }

    /// <summary>The start's steps after the start bucket: the healthy-node check, the insert, the placement, the seat's pair.</summary>
    private async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> CreateCallAsync(
        Guid conversationId,
        CallStartContext start,
        StartBody body,
        CallKind kind,
        SessionPrincipal principal,
        CancellationToken cancellationToken)
    {
        // sağlıklı medya düğümü yok → 503, nothing written
        if (!AnyHealthy())
        {
            return MediaUnavailable();
        }

        DateTime now = _transitions.Now();
        var request = new NewCall(
            kind,
            conversationId,
            principal.UserId,
            body.RequestId,
            principal.SessionId,
            kind == CallKind.Meeting ? null : now.AddSeconds(_media.RingSeconds),
            Webinar: kind == CallKind.Meeting && body.Webinar,
            Title: null,
            LinkSecret: null,
            Ring: kind == CallKind.Meeting ? [] : start.RingTargets,
            now);
        CallCreateResult? created = await _access.CreateAsMemberAsync(request, cancellationToken);
        if (created is null)
        {
            return ChatProblems.NotFound();
        }

        switch (created.Kind)
        {
            case CallCreateKind.Repeated:
                return await RepeatStartAsync(created.Call.CallId, principal, body.RequestId, cancellationToken);
            case CallCreateKind.LiveCallExists:
                return await EnterLiveAsync(created.Call.CallId, principal, body.RequestId, cancellationToken);
        }

        // P20: the room is placed after the call exists (T6), outside any transaction, and only then is the call announced
        // (the created call's hints). No node takes it: the call ends FAILED, announced to nobody, with no card; 503.
        (CallSnapshot? call, ProblemHttpResult? unplaced) = await PlaceAndAnnounceAsync(created.Call, cancellationToken);
        if (call is null)
        {
            return unplaced!;
        }

        (MediaSeat? seat, ProblemHttpResult? problem) = await IssueAsync(call, principal.UserId, cancellationToken);
        return seat is null
            ? problem!
            : TypedResults.Created((string?)null, JoinResponse(call, principal.UserId, seat));
    }

    private async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> RepeatStartAsync(
        Guid callId,
        SessionPrincipal principal,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        CallSnapshot? call = await _access.ReadVisibleAsync(callId, principal.UserId, cancellationToken);
        if (call is null)
        {
            return ChatProblems.NotFound();
        }

        if (!call.IsLive)
        {
            return CallProblem(call.SeatOf(principal.UserId)?.State == CallParticipantState.Removed ? CallAnswer.Removed : CallAnswer.Ended);
        }

        // The same request again: the same seat (a join with the request that holds it is a repeat). A seat another
        // request of the starter took over is that device's now.
        if (call.SeatOf(principal.UserId) is { State: CallParticipantState.Joined } seat && seat.SeatRequestId != requestId)
        {
            return CallProblem(CallAnswer.AnsweredElsewhere);
        }

        return await TakeSeatAsync(call, principal, requestId, static (user, request, session) => new CallJoinEvent(user, request, session), cancellationToken);
    }

    private async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> EnterLiveAsync(
        Guid callId,
        SessionPrincipal principal,
        Guid requestId,
        CancellationToken cancellationToken)
    {
        CallSnapshot? call = await _access.ReadVisibleAsync(callId, principal.UserId, cancellationToken);
        if (call is null)
        {
            return ChatProblems.NotFound();
        }

        // T3: a start that finds the call ringing this person is their accept; otherwise a join (which takes a seat over).
        return await TakeSeatAsync(
            call,
            principal,
            requestId,
            static (user, request, session) => new CallJoinEvent(user, request, session),
            cancellationToken,
            acceptWhenRinging: true);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Reads
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary><c>GET /api/v1/calls</c>.</summary>
    public async Task<Results<Ok<CallListResponse>, ProblemHttpResult>> ListAsync(SessionPrincipal principal, CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<LiveCallSummary> calls = await _store.ReadLiveCallsForUserAsync(principal.UserId, cancellationToken);
            return TypedResults.Ok(new CallListResponse([.. calls.Select(CallHttp.ToDto)], _time.GetUtcNow()));
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("GET /api/v1/calls", ex);
        }
    }

    /// <summary><c>GET /api/v1/calls/{id}</c>.</summary>
    public async Task<Results<Ok<CallResponse>, ProblemHttpResult>> GetAsync(string id, SessionPrincipal principal, CancellationToken cancellationToken)
    {
        if (!ChatHttp.TryParseId(id, out Guid callId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, principal.UserId, cancellationToken);
            return call is null
                ? ChatProblems.NotFound()
                : TypedResults.Ok(new CallResponse(CallHttp.ToDto(call, principal.UserId, withParticipants: true), _time.GetUtcNow()));
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("GET /api/v1/calls/{id}", ex);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Accept and locate
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary><c>POST /api/v1/calls/{id}/accept</c>.</summary>
    public async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> AcceptAsync(string id, SessionPrincipal principal, HttpContext context, CancellationToken cancellationToken)
    {
        if (await ReadSeatRequestAsync(context, cancellationToken) is not { } requestId)
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid callId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, principal.UserId, cancellationToken);
            if (call is null)
            {
                return ChatProblems.NotFound();
            }

            if (!TakeRequest(principal.UserId, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            // The state's answers (403 call_removed, 409 call_ended, 409 seat_moved, 422 call_full) come before 503: a node
            // without media answers 503 only through the transition's veto, like a node whose media nodes are all down.
            var answer = await TakeSeatAsync(call, principal, requestId, static (user, request, session) => new CallAcceptEvent(user, request, session), cancellationToken);
            return answer.Result switch
            {
                Ok<CallJoinResponse> ok => ok,
                Created<CallJoinResponse> created => TypedResults.Ok(created.Value),
                ProblemHttpResult problem => problem,
                _ => ChatProblems.Unavailable(),
            };
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("POST /api/v1/calls/{id}/accept", ex);
        }
    }

    /// <summary><c>POST /api/v1/calls/{id}/locate</c>: a fresh pair for the seat this request holds; moves a room off a dead node (T6).</summary>
    public async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> LocateAsync(string id, SessionPrincipal principal, HttpContext context, CancellationToken cancellationToken)
    {
        if (await ReadSeatRequestAsync(context, cancellationToken) is not { } requestId)
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid callId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, principal.UserId, cancellationToken);
            if (call is null)
            {
                return ChatProblems.NotFound();
            }

            if (!TakeRequest(principal.UserId, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            // REMOVED first, then ended, then the seat (the state machine's remark; the protocol's order).
            CallSeat? seat = call.SeatOf(principal.UserId);
            if (seat?.State == CallParticipantState.Removed)
            {
                return CallProblem(CallAnswer.Removed);
            }

            if (!call.IsLive)
            {
                return CallProblem(CallAnswer.Ended);
            }

            if (seat is not { State: CallParticipantState.Joined } || seat.SeatRequestId != requestId)
            {
                return CallProblem(CallAnswer.AnsweredElsewhere);
            }

            if (!MediaConfigured)
            {
                return MediaUnavailable();
            }

            // P29: on a healthy node, the room is asked for (once per call for a few seconds, CallRoomCheck); a room the node
            // lost (a restart between two probes) or another room than ours is placed again through the guarded path, and
            // every client is sent to the placement in force. A node that does not answer is no verdict: as before.
            if (call.MediaNode is { } node && call.MediaRoomId is { } roomId && IsHealthy(node))
            {
                CallRoomVerdict verdict = await RoomCheck.CheckAsync(call.CallId, new CallPlacement(node, roomId), (basis, ct) => VerifyRoomAsync(callId, basis, ct), cancellationToken);
                switch (verdict.State)
                {
                    case CallRoomState.Ended:
                        return CallProblem(CallAnswer.Ended);
                    case CallRoomState.NoNode:
                        return MediaUnavailable();
                    case CallRoomState.Present or CallRoomState.Replaced when verdict.Placement is { } placement:
                        call = call with { MediaNode = placement.NodeName, MediaRoomId = placement.RoomId };
                        break;
                }
            }

            (MediaSeat? media, ProblemHttpResult? problem, CallSnapshot placedCall) = await MediaForAsync(call, principal.UserId, cancellationToken);
            return media is null ? problem! : TypedResults.Ok(JoinResponse(placedCall, principal.UserId, media));
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("POST /api/v1/calls/{id}/locate", ex);
        }
    }

    /// <summary>P29's check, shared by every locate of one call for a few seconds (<see cref="CallRoomCheck"/>).</summary>
    private CallRoomCheck RoomCheck => LazyInitializer.EnsureInitialized(ref _roomCheck, () => new CallRoomCheck(_time));

    /// <summary>
    /// One run of P29's check for <paramref name="basis"/>: one single-room query to the node; when the room is gone or is
    /// another room than ours, the call is read again (a placement recorded meanwhile is taken as it is) and placed again
    /// through the guarded path that moves a room off a dead node (<see cref="PlaceAsync"/>).
    /// </summary>
    private async Task<CallRoomVerdict> VerifyRoomAsync(Guid callId, CallPlacement basis, CancellationToken cancellationToken)
    {
        if (Rooms is not { } rooms)
        {
            return new CallRoomVerdict(CallRoomState.Unknown, basis);
        }

        string? found;
        using (var limit = new CancellationTokenSource(CallRoomCheck.QueryLimit, _time))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token))
        {
            try
            {
                found = await rooms.RoomIdAsync(basis.NodeName, callId, linked.Token);
            }
            catch (MediaNodeUnavailableException)
            {
                return new CallRoomVerdict(CallRoomState.Unknown, basis);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // A node slow to answer one query: no verdict, and locate does not wait for the room service's retry.
                return new CallRoomVerdict(CallRoomState.Unknown, basis);
            }
        }

        if (string.Equals(found, basis.RoomId, StringComparison.Ordinal))
        {
            return new CallRoomVerdict(CallRoomState.Present, basis);
        }

        CallSnapshot? fresh = await _store.ReadAsync(callId, cancellationToken);
        if (fresh is not { IsLive: true })
        {
            return new CallRoomVerdict(CallRoomState.Ended, null);
        }

        if (fresh.MediaNode is not { } freshNode || fresh.MediaRoomId is not { } freshRoom)
        {
            return new CallRoomVerdict(CallRoomState.Unknown, basis);
        }

        if (!string.Equals(freshNode, basis.NodeName, StringComparison.Ordinal) || !string.Equals(freshRoom, basis.RoomId, StringComparison.Ordinal))
        {
            // Placed again meanwhile (the reconciliation, or another node's locate): that placement stands.
            return new CallRoomVerdict(CallRoomState.Replaced, new CallPlacement(freshNode, freshRoom));
        }

        Placed placed = await PlaceAsync(fresh, basis.NodeName, cancellationToken);
        if (placed.Ended)
        {
            return new CallRoomVerdict(CallRoomState.Ended, null);
        }

        if (placed.Placement is not { } placement)
        {
            return new CallRoomVerdict(CallRoomState.NoNode, null);
        }

        if (placed.Wrote)
        {
            string from = basis.NodeName;
            string to = placement.NodeName;
            CallJobsLog.LocateRoomRecreated(_logger, callId, from, to);
        }

        return new CallRoomVerdict(CallRoomState.Replaced, placement);
    }

    /// <summary>
    /// Takes (or repeats) a seat with <paramref name="eventFor"/> (an accept or a join), then hands out the seat's media
    /// pair. With <paramref name="acceptWhenRinging"/> a person whose row rings accepts instead (a start that met the
    /// live call). The answer is <c>200</c> with the pair, or the problem of the first step that failed.
    /// </summary>
    private async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> TakeSeatAsync(
        CallSnapshot call,
        SessionPrincipal principal,
        Guid requestId,
        Func<Guid, Guid, Guid, CallEvent> eventFor,
        CancellationToken cancellationToken,
        bool acceptWhenRinging = false)
    {
        Guid user = principal.UserId;
        Guid session = principal.SessionId;

        // A live call with no placement (its start's request died between the insert and the placement, or its placement
        // still runs) is placed, and announced, before anybody takes a seat in it: no hint of a seat may precede the call's
        // own announcement, and no seat is given in a call that cannot hand out media. Without a healthy media node the
        // transition's veto below answers (its state answers first, then 503), and the call stays as it is.
        if (NeedsPlacement(call) && MediaConfigured && AnyHealthy())
        {
            (CallSnapshot? placed, ProblemHttpResult? unplaced) = await PlaceAndAnnounceAsync(call, cancellationToken);
            if (placed is null)
            {
                return unplaced!;
            }

            call = placed;
        }

        CallTransitionResult result = await _transitions.RunAsync(
            call,
            snapshot => acceptWhenRinging && snapshot.SeatOf(user)?.State == CallParticipantState.Ringing
                ? new CallAcceptEvent(user, requestId, session)
                : eventFor(user, requestId, session),
            actor: user,
            veto: (_, decision) => decision.Answer != CallAnswer.Ok || (MediaConfigured && AnyHealthy()),
            cancellationToken);

        if (result.IsNotVisible || result.Call is null)
        {
            return ChatProblems.NotFound();
        }

        if (result.Vetoed)
        {
            return MediaUnavailable();
        }

        if (result.Answer is not (CallAnswer.Ok or CallAnswer.Repeat))
        {
            return CallProblem(result.Answer);
        }

        (MediaSeat? media, ProblemHttpResult? problem, CallSnapshot placedCall) = await MediaForAsync(result.Call, user, cancellationToken);
        return media is null ? problem! : TypedResults.Ok(JoinResponse(placedCall, user, media));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Decline, cancel, leave, end
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>decline</c>, <c>cancel</c>, <c>leave</c>, <c>end</c>: read (404), the action's own right where the protocol puts it
    /// before the bucket (cancel and end: 403), the bucket (429), then the transition; the present state is the answer.
    /// </summary>
    public async Task<Results<Ok<CallResponse>, ProblemHttpResult>> ActAsync(
        string id,
        SessionPrincipal principal,
        HttpContext context,
        CallAction action,
        CancellationToken cancellationToken)
    {
        if (!ChatHttp.TryParseId(id, out Guid callId))
        {
            return ChatProblems.NotFound();
        }

        Guid user = principal.UserId;
        Func<CallSnapshot, CallEvent> eventFor = action switch
        {
            CallAction.Decline => _ => new CallDeclineEvent(user),
            CallAction.Cancel => _ => new CallCancelEvent(user),
            CallAction.Leave => _ => new CallLeaveEvent(user),
            CallAction.End => _ => new CallEndEvent(user),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, user, cancellationToken);
            if (call is null)
            {
                return ChatProblems.NotFound();
            }

            if (!MayAct(call, user, action))
            {
                return ChatProblems.Forbidden();
            }

            if (!TakeRequest(user, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            CallTransitionResult result = await _transitions.RunAsync(call, eventFor, actor: user, veto: null, cancellationToken);
            if (result.IsNotVisible || result.Call is null)
            {
                return ChatProblems.NotFound();
            }

            return result.Answer == CallAnswer.NotAllowed
                ? ChatProblems.Forbidden()
                : TypedResults.Ok(new CallResponse(CallHttp.ToDto(result.Call, user, withParticipants: false), _time.GetUtcNow()));
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("POST /api/v1/calls/{id}/" + action.ToString().ToLowerInvariant(), ex);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Media
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The media pair of <paramref name="user"/>'s seat: on the call's node when it is healthy; otherwise the room is moved
    /// to a healthy node first (T6; guarded: the first request moves it, the others take its placement). A call never
    /// placed (its start's placement still running, or lost) is placed and announced here (<see cref="EnsurePlacedAsync"/>).
    /// </summary>
    private async Task<(MediaSeat? Seat, ProblemHttpResult? Problem, CallSnapshot Call)> MediaForAsync(CallSnapshot call, Guid user, CancellationToken cancellationToken)
    {
        if (call.MediaNode is null || call.MediaRoomId is null)
        {
            (CallSnapshot? placedCall, ProblemHttpResult? unplaced) = await EnsurePlacedAsync(call, cancellationToken);
            if (placedCall is null)
            {
                return (null, unplaced, call);
            }

            call = placedCall;
        }
        else if (!IsHealthy(call.MediaNode))
        {
            Placed placed = await PlaceAsync(call, call.MediaNode, cancellationToken);
            if (placed.Ended)
            {
                return (null, CallProblem(CallAnswer.Ended), call);
            }

            if (placed.Placement is null)
            {
                return (null, MediaUnavailable(), call);
            }

            call = call with { MediaNode = placed.Placement.NodeName, MediaRoomId = placed.Placement.RoomId };
        }

        (MediaSeat? seat, ProblemHttpResult? problem) = await IssueAsync(call, user, cancellationToken);
        return (seat, problem, call);
    }

    private async Task<(MediaSeat? Seat, ProblemHttpResult? Problem)> IssueAsync(CallSnapshot call, Guid user, CancellationToken cancellationToken)
    {
        if (Rooms is not { } rooms || call.MediaNode is not { } node || call.MediaRoomId is not { } roomId)
        {
            return (null, MediaUnavailable());
        }

        CallParticipantRole role = call.SeatOf(user)?.Role ?? CallStateMachine.DefaultRole(call, user);
        try
        {
            MediaSeat seat = await rooms.IssueSeatAsync(new MediaRoomRef(node, roomId, call.CallId), user, MediaGrants.For(role), cancellationToken);
            return (seat, null);
        }
        catch (MediaNodeUnavailableException)
        {
            return (null, MediaUnavailable());
        }
    }

    /// <summary>
    /// Creates the call's room on a healthy node (avoiding <paramref name="expectedNode"/>, the node it is leaving) and
    /// records it guarded by <paramref name="expectedNode"/>. The losing request of a race takes the winner's placement
    /// (a room it made on another node is deleted). A room moved away from a node that still answers is deleted there.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A room left on a node that does not answer is the reconciliation's; the placement stands.")]
    private async Task<Placed> PlaceAsync(CallSnapshot call, string? expectedNode, CancellationToken cancellationToken)
    {
        if (Rooms is not { } rooms)
        {
            return new Placed(null, Ended: false);
        }

        MediaRoomRef? created;
        try
        {
            created = await rooms.CreateRoomAsync(call.CallId, expectedNode, cancellationToken);
        }
        catch (MediaNodeUnavailableException)
        {
            created = null;
        }

        if (created is null)
        {
            return new Placed(null, Ended: false);
        }

        CallPlacement? winner = await _store.SetPlacementAsync(call.CallId, expectedNode, new CallPlacement(created.NodeName, created.RoomId), cancellationToken);
        if (winner is null)
        {
            await DeleteQuietlyAsync(rooms, created);
            return new Placed(null, Ended: true);
        }

        if (!string.Equals(winner.NodeName, created.NodeName, StringComparison.Ordinal))
        {
            await DeleteQuietlyAsync(rooms, created);
        }
        else if (expectedNode is not null && call.MediaRoomId is { } oldRoom && !string.Equals(expectedNode, winner.NodeName, StringComparison.Ordinal))
        {
            await DeleteQuietlyAsync(rooms, new MediaRoomRef(expectedNode, oldRoom, call.CallId));
        }

        bool wrote = string.Equals(winner.NodeName, created.NodeName, StringComparison.Ordinal) &&
            string.Equals(winner.RoomId, created.RoomId, StringComparison.Ordinal);
        if (wrote && expectedNode is not null && !string.Equals(expectedNode, winner.NodeName, StringComparison.Ordinal))
        {
            // This request moved the call (T6): said and counted as the shared placement step says and counts it
            // (MediaPlacements: 5307 and yanki.media.placements{result=moved}), so a move is visible whichever path made it.
            // In memory only: no statement is added to the path.
            _metrics?.Placement("moved");
            Guid callId = call.CallId;
            string from = expectedNode;
            string to = winner.NodeName;
            CallRequestsLog.RoomMoved(_logger, callId, from, to);
        }

        return new Placed(winner, Ended: false, Wrote: wrote);

        static async Task DeleteQuietlyAsync(IMediaRooms rooms, MediaRoomRef room)
        {
            try
            {
                await rooms.DeleteRoomAsync(room, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A node that does not answer keeps an empty room until LiveKit's own timeout.
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="call"/> is live, has no placement, and may still be placed: a ringing call whose ring
    /// deadline has passed is not (the transition rings it out, and it ends never announced).
    /// </summary>
    private bool NeedsPlacement(CallSnapshot call) =>
        call.IsLive && call.MediaNode is null &&
        !(call.State == CallState.Ringing && call.RingDeadline is { } deadline && _transitions.Now() >= deadline);

    /// <summary>
    /// A live call with no placement (docs/protocol.md, start's 503 row and the rule after the table): placed and announced
    /// by <see cref="PlaceAndAnnounceAsync"/> when a media node is healthy; otherwise 503 and the call is left to the next
    /// request (a node that cannot see a healthy media node does not end a call another node may place; an unplaced call
    /// nobody comes to is ended by the call jobs: the ring pass applies a ringing call's deadline, and the reconciliation
    /// ends, as failed, a call with no ring deadline once it is older than its UnplacedLimit, a minute; P20). A ringing
    /// call past its deadline is not placed: the caller's transition rings it out.
    /// </summary>
    private async Task<(CallSnapshot? Call, ProblemHttpResult? Problem)> EnsurePlacedAsync(CallSnapshot call, CancellationToken cancellationToken)
    {
        if (!NeedsPlacement(call))
        {
            return (call, null);
        }

        if (!MediaConfigured || !AnyHealthy())
        {
            return (null, MediaUnavailable());
        }

        return await PlaceAndAnnounceAsync(call, cancellationToken);
    }

    /// <summary>
    /// P20: places a call that has no placement and, when this request's room is the one recorded, announces it (the hints
    /// of a created call: every row and the conversation). Nothing announces a call before this. When no node takes the
    /// room, the call ends FAILED (<see cref="CallPlacementFailedEvent"/>): it was announced to nobody, so it gets no card
    /// and its end is told only to its conversation (<c>CallTransitions</c>, <c>CallHintPublisher</c>: a call whose
    /// <see cref="CallSnapshot.MediaNode"/> is null was never announced); the answer is 503.
    /// </summary>
    private async Task<(CallSnapshot? Call, ProblemHttpResult? Problem)> PlaceAndAnnounceAsync(CallSnapshot call, CancellationToken cancellationToken)
    {
        Placed placed = await PlaceAsync(call, expectedNode: null, cancellationToken);
        if (placed.Ended)
        {
            return (null, CallProblem(CallAnswer.Ended));
        }

        if (placed.Placement is null)
        {
            await _transitions.RunAsync(call.CallId, static _ => new CallPlacementFailedEvent(ExpectedNode: null), cancellationToken);
            return (null, MediaUnavailable());
        }

        CallSnapshot announced = call with { MediaNode = placed.Placement.NodeName, MediaRoomId = placed.Placement.RoomId };
        if (placed.Wrote)
        {
            await _transitions.PublishCreatedAsync(announced, cancellationToken);
        }

        return (announced, null);
    }

    private bool AnyHealthy() => Rooms?.Health.Any(static h => h.Healthy) == true;

    private bool IsHealthy(string node) =>
        Rooms?.Health.Any(h => h.Healthy && string.Equals(h.NodeName, node, StringComparison.Ordinal)) == true;

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private CallJoinResponse JoinResponse(CallSnapshot call, Guid user, MediaSeat seat) =>
        new(CallHttp.ToDto(call, user, withParticipants: false), new CallMediaDto(seat.SignalUrl, seat.Token), _time.GetUtcNow());

    private bool TakeRequest(Guid user, HttpContext context, [NotNullWhen(false)] out ProblemHttpResult? problem)
    {
        if (_requests.TryTake(user, _media.CallRequestsPerSecond, _media.CallRequestBurst, out TimeSpan retryAfter))
        {
            problem = null;
            return true;
        }

        problem = ChatProblems.RateLimited(context, retryAfter);
        return false;
    }

    /// <summary>
    /// The action's own right, checked before the bucket as the protocol orders it, whatever the call's state: cancel is
    /// the caller's; end for everyone is the caller's in a 1:1 call and a host's or co-host's in a meeting, nobody's in a
    /// group call (the state machine decides the same again on the row it writes).
    /// </summary>
    internal static bool MayAct(CallSnapshot call, Guid user, CallAction action) => action switch
    {
        CallAction.Cancel => user == call.StartedBy,
        CallAction.End => call.Kind switch
        {
            CallKind.Direct => user == call.StartedBy,
            CallKind.Meeting => call.SeatOf(user) is { State: not CallParticipantState.Removed, Role: CallParticipantRole.Host or CallParticipantRole.Cohost },
            _ => false,
        },
        _ => true,
    };

    private bool RingAllowed(CallStartContext start) =>
        start.Type == ConversationType.Dm || (start.Type == ConversationType.Group && start.MemberCount <= _media.RingLimit);

    /// <summary>The problem of a state machine's refusal (docs/protocol.md "Arama hata kodları (M5)").</summary>
    internal static ProblemHttpResult CallProblem(CallAnswer answer) => answer switch
    {
        CallAnswer.Removed => ChatProblems.Create(StatusCodes.Status403Forbidden, ChatProblems.Codes.CallRemoved, "Call Removed"),
        CallAnswer.Ended => ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.CallEnded, "Call Ended"),
        CallAnswer.AnsweredElsewhere => ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.SeatMoved, "Seat Moved"),
        CallAnswer.Full => ChatProblems.Create(StatusCodes.Status422UnprocessableEntity, ChatProblems.Codes.CallFull, "Call Full"),
        CallAnswer.NotAllowed => ChatProblems.Forbidden(),
        CallAnswer.NotInCall => ChatProblems.NotFound(),
        _ => ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.CallEnded, "Call Ended"),
    };

    private static ProblemHttpResult MediaUnavailable() =>
        ChatProblems.Create(StatusCodes.Status503ServiceUnavailable, ChatProblems.Codes.MediaUnavailable, "Media Unavailable");

    private ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(_logger, _unavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }

    /// <summary>The start's body: <c>requestId</c>, <c>mode</c>, optional <c>webinar</c> (only with <c>meeting</c>); null for any other shape.</summary>
    private static async Task<StartBody?> ReadStartAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ChatHttp.RequestBody read = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using JsonDocument? document = read.Document;
        if (document is null)
        {
            return null;
        }

        JsonElement root = document.RootElement;
        if (!ChatHttp.TryGetId(root, "requestId", out Guid requestId)
            || !root.TryGetProperty("mode", out JsonElement mode)
            || mode.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        CallStartMode? parsed = mode.GetString() switch
        {
            CallContract.ModeRing => CallStartMode.Ring,
            CallContract.ModeMeeting => CallStartMode.Meeting,
            _ => null,
        };
        if (parsed is not { } startMode)
        {
            return null;
        }

        bool webinar = false;
        if (root.TryGetProperty("webinar", out JsonElement flag) && flag.ValueKind != JsonValueKind.Null)
        {
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || (startMode == CallStartMode.Ring && flag.GetBoolean()))
            {
                return null;
            }

            webinar = flag.GetBoolean();
        }

        return new StartBody(requestId, startMode, webinar);
    }

    /// <summary>The body of accept and locate: <c>{"requestId"}</c>; null for any other shape.</summary>
    private static async Task<Guid?> ReadSeatRequestAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ChatHttp.RequestBody read = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using JsonDocument? document = read.Document;
        return document is not null && ChatHttp.TryGetId(document.RootElement, "requestId", out Guid requestId) ? requestId : null;
    }

    private sealed record StartBody(Guid RequestId, CallStartMode Mode, bool Webinar);

    /// <summary>A placement's outcome: the placement in force, the call found ended, and whether this request's room is the one recorded.</summary>
    private sealed record Placed(CallPlacement? Placement, bool Ended, bool Wrote = false);
}

/// <summary>The log lines of the call requests (5020–5029 of the calls' range). Call ids and node names; never a person.</summary>
internal static partial class CallRequestsLog
{
    /// <summary>5020: a request ("where is my call", an accept or a join) moved a call's room to another node.</summary>
    public const int RoomMovedId = YankiLogEventIds.CallsFirst + 20;

    [LoggerMessage(EventId = RoomMovedId, Level = LogLevel.Information,
        Message = "Call {CallId}'s room moved from media node {From} to {To} by a request.")]
    public static partial void RoomMoved(ILogger logger, Guid callId, string from, string to);
}

/// <summary>The call writes that answer the present state (<see cref="CallRequests.ActAsync"/>).</summary>
internal enum CallAction
{
    Decline,
    Cancel,
    Leave,
    End,
}
