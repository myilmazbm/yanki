using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Media;

namespace Yanki.Data.Calls;

/// <summary>
/// M5 (m5-calls): the one way a call changes: read, decide (<see cref="CallStateMachine.Decide"/>), write guarded
/// (<see cref="ICallStore.ApplyAsync"/>, or <see cref="ICallAccessStore.ApplyAsMemberAsync"/> for a person's request), decide
/// again on what a lost write found, and only after the commit publish the hints (<see cref="ICallHints"/>) and carry
/// out the decision's effects on the media side (<see cref="IMediaRooms"/>). No SQL transaction is open while the
/// hints go out or the media side is called. Every race of the protocol is two decisions in a row on the same row, in
/// the order the database committed them.
/// </summary>
/// <remarks>
/// <para><b>Who uses it.</b> The call endpoints, <see cref="IMediaEvents"/> (<see cref="CallMediaEvents"/>), and the
/// packages that change calls after this one: m5-calls-jobs (the ring deadline with <see cref="CallRingTimeoutEvent"/>,
/// the reconciliation's absences and session ends) and m5-meetings (the host controls, joins). A caller that has no
/// snapshot yet uses <see cref="RunAsync(Guid, Func{CallSnapshot, CallEvent}, CancellationToken)"/>.</para>
/// <para><b>Effects</b> run in the order: hints, then the media side (remove with the revocation, disconnect without it,
/// publish permission, the role's signal (P50), mute, room deletion: each as the decision says, never read from the row),
/// then the card's trigger (<see cref="ICallEndedObserver"/>, m5-calls-jobs) when the call ended in a conversation (also
/// one never placed: the observer decides that it leaves no card, P20). A failing media call is logged and left to the reconciliation (T4); it never fails the request that committed.</para>
/// </remarks>
public sealed class CallTransitions
{
    /// <summary>Rounds of "lost, decide again" before the request is answered as a transient failure.</summary>
    internal const int MaxRounds = 8;

    private readonly ICallStore _store;
    private readonly ICallAccessStore _access;
    private readonly ICallHints _hints;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lazy<IMediaRooms?> _rooms;
    private readonly Lazy<ICallEndedObserver?> _ended;

    /// <summary>Creates the runner.</summary>
    public CallTransitions(
        ICallStore store,
        ICallAccessStore access,
        ICallHints hints,
        IOptions<MediaOptions> options,
        IServiceProvider services,
        TimeProvider time,
        ILogger<CallTransitions> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _access = access;
        _hints = hints;
        _services = services;
        _time = time;
        _logger = logger;
        Rules = new CallRules(options.Value.ParticipantLimit, CallRules.Default.SeatConnectGrace);
        _rooms = new Lazy<IMediaRooms?>(() => _services.GetService<IMediaRooms>());
        _ended = new Lazy<ICallEndedObserver?>(() => _services.GetService<ICallEndedObserver>());
    }

    /// <summary>The state machine's settings (the participant limit of <c>Yanki:Media</c>).</summary>
    public CallRules Rules { get; }

    /// <summary>The media side, when this node has one (null: no media integration registered).</summary>
    public IMediaRooms? Rooms => _rooms.Value;

    /// <summary>The node's clock as the call tables store it (UTC, whole milliseconds: <c>datetime2(3)</c>).</summary>
    public DateTime Now() => SqlTime.UtcNow(_time);

    /// <summary>Reads the call and runs the event on it for the server (no person's right is proven).</summary>
    /// <returns>The outcome; <see cref="CallTransitionResult.Call"/> null when there is no such call.</returns>
    public async Task<CallTransitionResult> RunAsync(Guid callId, Func<CallSnapshot, CallEvent> eventFor, CancellationToken cancellationToken)
    {
        CallSnapshot? call = await _store.ReadAsync(callId, cancellationToken);
        return call is null
            ? CallTransitionResult.Gone
            : await RunAsync(call, eventFor, actor: null, veto: null, cancellationToken);
    }

    /// <summary>
    /// Runs the event made by <paramref name="eventFor"/> on <paramref name="basis"/> and on whatever a lost write found.
    /// </summary>
    /// <param name="basis">The call as last read.</param>
    /// <param name="eventFor">The event for a snapshot (the same request, possibly with values read from the snapshot).</param>
    /// <param name="actor">The person whose request this is (their right to see the call is proven by the write); null for the server.</param>
    /// <param name="veto">
    /// Asked before a write (with the snapshot and the decision): false answers without writing, as
    /// <see cref="CallTransitionResult.Vetoed"/> (for example "no healthy media node" before a seat is taken).
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<CallTransitionResult> RunAsync(
        CallSnapshot basis,
        Func<CallSnapshot, CallEvent> eventFor,
        Guid? actor,
        Func<CallSnapshot, CallDecision, bool>? veto,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(eventFor);
        CallSnapshot call = basis;
        for (int round = 0; round < MaxRounds; round++)
        {
            DateTime now = Now();
            CallDecision decision = CallStateMachine.Decide(call, eventFor(call), now, Rules);
            if (!decision.Write)
            {
                // Nothing of ours changes, but the media side may still have to act: a person connected without a seat
                // (a removed one coming back with an old token, T5) is removed again.
                if (decision.Effects.DropsAnyone || decision.Effects.MuteMicrophone is not null)
                {
                    await EffectsAsync(call, call, decision, cancellationToken);
                }

                return new CallTransitionResult(decision.Answer, call, decision, Applied: false);
            }

            if (veto is not null && !veto(call, decision))
            {
                return new CallTransitionResult(decision.Answer, call, decision, Applied: false) { Vetoed = true };
            }

            CallSnapshot? after;
            IReadOnlyList<CallSeatChange> changes;
            bool applied;
            if (actor is { } person)
            {
                CallAccessApplyResult written = await _access.ApplyAsMemberAsync(call, decision, person, now, cancellationToken);
                if (written.NotVisible)
                {
                    return CallTransitionResult.NotVisible;
                }

                (applied, after, changes) = (written.Applied, written.Call, written.Changes);
            }
            else
            {
                CallApplyResult written = await _store.ApplyAsync(call, decision, now, cancellationToken);
                (applied, after, changes) = (written.Applied, written.Call, written.Changes);
            }

            if (after is null)
            {
                return CallTransitionResult.Gone;
            }

            if (applied)
            {
                await AfterCommitAsync(call, after, decision, changes, cancellationToken);
                return new CallTransitionResult(decision.Answer, after, decision, Applied: true);
            }

            call = after;
        }

        CallLog.TooManyRounds(_logger, basis.CallId, MaxRounds);
        throw new DataUnavailableException(DataUnavailableException.DefaultMessage) { Failure = DataFailure.Unknown };
    }

    /// <summary>
    /// The hints of a created call (every row is new), then nothing else: a new call has no media effect yet. Called once
    /// the call's room is placed (P20): <paramref name="created"/> carries the placement, or no hint goes out.
    /// </summary>
    public ValueTask PublishCreatedAsync(CallSnapshot created, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(created);
        var changes = new List<CallSeatChange>(created.Participants.Count);
        foreach (CallSeat seat in created.Participants)
        {
            changes.Add(new CallSeatChange(
                seat.UserId, From: null, seat.State, seat.Role, seat.SeatRequestId, seat.SeatSessionId, seat.MediaSessionId,
                SeatTaken: seat.State == Core.Domain.CallParticipantState.Joined, RemovedBy: null));
        }

        return _hints.PublishAsync(created, changes, cancellationToken);
    }

    /// <summary>What follows a commit: hints, media effects, the card's trigger. Never throws for a delivery or media failure.</summary>
    private async Task AfterCommitAsync(CallSnapshot before, CallSnapshot after, CallDecision decision, IReadOnlyList<CallSeatChange> changes, CancellationToken cancellationToken)
    {
        await _hints.PublishAsync(after, changes, cancellationToken);
        await EffectsAsync(before, after, decision, cancellationToken);
    }

    /// <summary>The decision's media effects, then the card's trigger. Never throws for a media failure.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "After the commit nothing may fail the request: the card's recovery read finds the call again.")]
    private async Task EffectsAsync(CallSnapshot before, CallSnapshot after, CallDecision decision, CancellationToken cancellationToken)
    {
        CallEffects effects = decision.Effects;
        IMediaRooms? rooms = Rooms;
        string? node = after.MediaNode ?? before.MediaNode;
        string? roomId = after.MediaRoomId ?? before.MediaRoomId;
        if (rooms is not null && node is not null && roomId is not null)
        {
            var room = new MediaRoomRef(node, roomId, after.CallId);
            // P28, P30: the decision says why each person is dropped, and so whether the revocation moment is written; the
            // row is not read for it (a demoted webinar co-host's seat stays JOINED and must still be revoked, a person whose
            // membership ended is LEFT and must be too).
            foreach (Guid user in effects.RemoveFromRoom)
            {
                await MediaAsync(after.CallId, "remove", () => rooms.RemoveParticipantAsync(room, user, cancellationToken));
            }

            foreach (Guid user in effects.DisconnectFromRoom)
            {
                await MediaAsync(after.CallId, "disconnect", () => rooms.DisconnectParticipantAsync(room, user, cancellationToken));
            }

            foreach (KeyValuePair<Guid, bool> change in effects.SetCanPublish)
            {
                await MediaAsync(after.CallId, "publish", () => rooms.SetCanPublishAsync(room, change.Key, change.Value, cancellationToken));
            }

            // P50: the role is changed whatever happens here; a signal that fails is logged (5000, "role") and the person
            // learns the role at their page's next read of the call (the reconciliation does not repeat it).
            foreach (KeyValuePair<Guid, Core.Domain.CallParticipantRole> change in effects.SignalRole)
            {
                await MediaAsync(after.CallId, "role", () => rooms.SetRoleSignalAsync(room, change.Key, change.Value, after.Version, cancellationToken));
            }

            if (effects.MuteMicrophone is { } muted)
            {
                await MediaAsync(after.CallId, "mute", () => rooms.MuteMicrophoneAsync(room, muted, cancellationToken));
            }

            if (effects.DeleteRoom)
            {
                await MediaAsync(after.CallId, "delete", () => rooms.DeleteRoomAsync(room, cancellationToken));
            }
        }

        // Also a call that never had a placement (P20: announced to nobody): the observer sees MediaNode null, writes no card
        // and records that none is due, so the card's recovery does not read the call again.
        if (effects.WriteCard && _ended.Value is { } observer)
        {
            try
            {
                await observer.CallEndedAsync(after, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The card's own recovery (ICallStore.ReadUncardedAsync) finds the call again.
                CallLog.CardTriggerFailed(_logger, after.CallId, ex);
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A media node that does not answer is the reconciliation's; the commit stands.")]
    private async Task MediaAsync(Guid callId, string effect, Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A media node that does not answer is the reconciliation's (T4); the commit stands.
            CallLog.MediaEffectFailed(_logger, callId, effect, ex.GetType().Name);
        }
    }
}

/// <summary>What <see cref="CallTransitions.RunAsync(CallSnapshot, Func{CallSnapshot, CallEvent}, Guid?, Func{CallSnapshot, CallDecision, bool}?, CancellationToken)"/> did.</summary>
/// <param name="Answer">The state machine's answer to the request.</param>
/// <param name="Call">The call after the write (applied), or as last found (not applied); null when the call is gone or not visible.</param>
/// <param name="Decision">The decision that was written or answered; null when the call is gone or not visible.</param>
/// <param name="Applied">The decision was written and its hints and effects followed.</param>
public sealed record CallTransitionResult(CallAnswer Answer, CallSnapshot? Call, CallDecision? Decision, bool Applied)
{
    /// <summary>There is no such call.</summary>
    public static CallTransitionResult Gone { get; } = new(CallAnswer.Ignored, null, null, Applied: false);

    /// <summary>The person may not see the call (answered as for an unknown call: 404).</summary>
    public static CallTransitionResult NotVisible { get; } = new(CallAnswer.NotInCall, null, null, Applied: false) { IsNotVisible = true };

    /// <summary>The veto refused the write.</summary>
    public bool Vetoed { get; init; }

    /// <summary>The person may not see the call.</summary>
    public bool IsNotVisible { get; init; }
}

/// <summary>
/// M5 (m5-calls → m5-calls-jobs): told after the commit that ended a call of a conversation, so the call card is written
/// (T10). Optional: <see cref="CallTransitions"/> calls it when registered. A failure is logged; the card's recovery
/// read (<see cref="ICallStore.ReadUncardedAsync"/>) finds the call again. Also told of a call that never had a placement
/// (<see cref="CallSnapshot.MediaNode"/> null): it was announced to nobody, so the observer writes no card for it and
/// records on the call's row that none is due (P20).
/// </summary>
public interface ICallEndedObserver
{
    /// <summary>The call ended (its state is ended; it belongs to a conversation).</summary>
    ValueTask CallEndedAsync(CallSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>Log lines of the call code in <c>Yanki.Data</c> (5000–5009). Call ids and counts only.</summary>
internal static partial class CallLog
{
    [LoggerMessage(EventId = 5000, Level = LogLevel.Warning,
        Message = "Call {CallId}: the media side's {Effect} failed after the commit ({Error}); the reconciliation repairs it (a role signal is not repeated: the client reads the role later).")]
    public static partial void MediaEffectFailed(ILogger logger, Guid callId, string effect, string error);

    [LoggerMessage(EventId = 5001, Level = LogLevel.Warning,
        Message = "Call {CallId}: {Rounds} guarded writes in a row lost against other writers; the request is answered as unavailable.")]
    public static partial void TooManyRounds(ILogger logger, Guid callId, int rounds);

    [LoggerMessage(EventId = 5002, Level = LogLevel.Warning,
        Message = "Call {CallId}: the card's trigger failed after the end; the card's recovery finds the call again.")]
    public static partial void CardTriggerFailed(ILogger logger, Guid callId, Exception exception);

    [LoggerMessage(EventId = 5003, Level = LogLevel.Information,
        Message = "Call {CallId}: a media event from another placement or a stale session was ignored ({Event}).")]
    public static partial void MediaEventIgnored(ILogger logger, Guid callId, string @event);
}
