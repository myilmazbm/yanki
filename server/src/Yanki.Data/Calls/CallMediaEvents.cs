using Microsoft.Extensions.Logging;
using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Core.Media;

namespace Yanki.Data.Calls;

/// <summary>
/// M5 (m5-calls; T4–T6): <see cref="IMediaEvents"/>: what LiveKit's webhook (m5-livekit) and the reconciliation
/// (m5-calls-jobs) report, applied through the state machine and the store with <see cref="CallTransitions"/>, then the
/// hints and the effects. Every event carries its node and room id as a <see cref="CallPlacement"/>, so an event of
/// another node or room than the call's placement is ignored by the state machine on every snapshot it is decided on,
/// and the store's guard makes a decision taken before a move lose (T6).
/// </summary>
/// <remarks>
/// A connection reported for a person who holds no seat in a call bound to a conversation (webhook or reconciliation, the
/// same path) costs one more read: whether the person is still a member of that conversation (a primary key seek,
/// <see cref="SqlMeetingStore.IsMemberAsync"/>). A former member's connection is dropped with the revocation each time it is
/// found (<see cref="CallMediaJoinedEvent.OutsideConversation"/>), so a revocation lost at the end of membership is written
/// again by the next report; anyone else's connection without a seat is only disconnected (P30).
/// </remarks>
public sealed class CallMediaEvents(CallTransitions transitions, ICallStore store, SqlMeetingStore meetings, ILogger<CallMediaEvents> logger) : IMediaEvents
{
    /// <inheritdoc />
    public Task<MediaEventOutcome> ParticipantJoinedAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CallContract.IsLiveKitId(mediaSessionId)
            ? ApplyAsync(source, new CallMediaJoinedEvent(Placement(source), userId, mediaSessionId), "joined", cancellationToken)
            : Task.FromResult(MediaEventOutcome.Ignored);
    }

    /// <inheritdoc />
    public Task<MediaEventOutcome> ParticipantLeftAsync(MediaEventSource source, Guid userId, string mediaSessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CallContract.IsLiveKitId(mediaSessionId)
            ? ApplyAsync(source, new CallMediaLeftEvent(Placement(source), userId, mediaSessionId), "left", cancellationToken)
            : Task.FromResult(MediaEventOutcome.Ignored);
    }

    /// <inheritdoc />
    public Task<MediaEventOutcome> ParticipantAbsentAsync(MediaEventSource source, Guid userId, string? expectedMediaSessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return expectedMediaSessionId is null || CallContract.IsLiveKitId(expectedMediaSessionId)
            ? ApplyAsync(source, new CallMediaAbsentEvent(Placement(source), userId, expectedMediaSessionId), "absent", cancellationToken)
            : Task.FromResult(MediaEventOutcome.Ignored);
    }

    /// <inheritdoc />
    public Task<MediaEventOutcome> RoomFinishedAsync(MediaEventSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ApplyAsync(source, new CallRoomFinishedEvent(Placement(source)), "room_finished", cancellationToken);
    }

    private async Task<MediaEventOutcome> ApplyAsync(MediaEventSource source, CallMediaEvent mediaEvent, string name, CancellationToken cancellationToken)
    {
        if (!CallContract.IsMediaNodeName(source.NodeName) || !CallContract.IsLiveKitId(source.RoomId))
        {
            return MediaEventOutcome.Ignored;
        }

        CallSnapshot? call = await store.ReadAsync(source.CallId, cancellationToken);
        if (call is null)
        {
            return MediaEventOutcome.UnknownCall;
        }

        if (mediaEvent is CallMediaJoinedEvent joined &&
            call.ConversationId is { } conversation &&
            call.SeatOf(joined.UserId)?.State is not (CallParticipantState.Joined or CallParticipantState.Removed) &&
            !await meetings.IsMemberAsync(conversation, joined.UserId, cancellationToken))
        {
            // P36 with the lead's rule for a lost revocation: no seat and no longer a member of the call's conversation.
            mediaEvent = joined with { OutsideConversation = true };
        }

        CallTransitionResult result = await transitions.RunAsync(call, _ => mediaEvent, actor: null, veto: null, cancellationToken);
        if (result.Call is null)
        {
            return MediaEventOutcome.UnknownCall;
        }

        if (result.Applied)
        {
            return MediaEventOutcome.Applied;
        }

        if (result.Answer == CallAnswer.Ignored)
        {
            CallLog.MediaEventIgnored(logger, source.CallId, name);
        }

        return MediaEventOutcome.Ignored;
    }

    private static CallPlacement Placement(MediaEventSource source) => new(source.NodeName, source.RoomId);
}
