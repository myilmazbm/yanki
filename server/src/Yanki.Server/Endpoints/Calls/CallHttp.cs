using System.Buffers.Text;
using Yanki.Core.Calls;
using Yanki.Core.Domain;

namespace Yanki.Server.Endpoints.Calls;

/// <summary>
/// M5 (m5-calls): the call objects of the HTTP answers (docs/protocol.md "Arama uçları": "Arama nesnesi"), from the
/// store's view. A person's own fields (<c>seat</c>, the link meeting's <c>secret</c>) are written only into an answer to
/// that person; another person's seat request is never written.
/// </summary>
internal static class CallHttp
{
    /// <summary>
    /// The call as <paramref name="viewer"/> sees it; with <paramref name="withParticipants"/> every participant row
    /// (<c>GET /api/v1/calls/{id}</c> only).
    /// </summary>
    public static CallDto ToDto(CallSnapshot call, Guid viewer, bool withParticipants)
    {
        ArgumentNullException.ThrowIfNull(call);
        CallSeat? own = call.SeatOf(viewer);
        bool ringing = call.State != CallState.Ended && call.Participants.Any(static p => p.State == CallParticipantState.Ringing);
        return new CallDto(
            call.CallId,
            Kind(call.Kind),
            State(call.State),
            call.Version,
            call.StartedBy,
            Utc(call.StartedAt),
            call.ConversationId,
            Outcome(call.Outcome),
            call.State == CallState.Ringing || call.AnsweredAt is not { } answered ? null : Utc(answered),
            call.EndedAt is { } ended && call.State == CallState.Ended ? Utc(ended) : null,
            ringing && call.RingDeadline is { } deadline ? Utc(deadline) : null,
            call.Webinar,
            call.ConversationId is null ? call.Title : null,
            Secret(call, own),
            own is null ? null : Seat(own.State, own.Role, own.SeatRequestId),
            withParticipants ? [.. call.Participants.Select(static p => new CallParticipantDto(p.UserId, SeatState(p.State), Role(p.Role)))] : null);
    }

    /// <summary>One entry of <c>GET /api/v1/calls</c> (no participants, no outcome: the call lives).</summary>
    public static CallDto ToDto(LiveCallSummary call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return new CallDto(
            call.CallId,
            Kind(call.Kind),
            State(call.State),
            call.Version,
            call.StartedBy,
            Utc(call.StartedAt),
            call.ConversationId,
            RingDeadline: call.RingDeadline is { } deadline ? Utc(deadline) : null,
            Webinar: call.Webinar,
            Seat: call.MyState is { } state ? Seat(state, call.MyRole ?? CallParticipantRole.Participant, call.MySeatRequestId) : null);
    }

    /// <summary>The caller's seat object; the request id only while it holds the seat.</summary>
    public static CallSeatDto Seat(CallParticipantState state, CallParticipantRole role, Guid? request) =>
        new(SeatState(state), Role(role), state == CallParticipantState.Joined ? request : null);

    public static CallKindDto Kind(CallKind kind) => kind switch
    {
        CallKind.Direct => CallKindDto.Direct,
        CallKind.Group => CallKindDto.Group,
        CallKind.Meeting => CallKindDto.Meeting,
        _ => CallKindDto.Unspecified,
    };

    public static CallStateDto State(CallState state) => state switch
    {
        CallState.Ringing => CallStateDto.Ringing,
        CallState.Active => CallStateDto.Active,
        CallState.Ended => CallStateDto.Ended,
        _ => CallStateDto.Unspecified,
    };

    public static CallOutcomeDto Outcome(CallOutcome outcome) => outcome switch
    {
        CallOutcome.Completed => CallOutcomeDto.Completed,
        CallOutcome.Missed => CallOutcomeDto.Missed,
        CallOutcome.Declined => CallOutcomeDto.Declined,
        CallOutcome.Cancelled => CallOutcomeDto.Cancelled,
        CallOutcome.Failed => CallOutcomeDto.Failed,
        _ => CallOutcomeDto.None,
    };

    public static CallParticipantStateDto SeatState(CallParticipantState state) => state switch
    {
        CallParticipantState.Ringing => CallParticipantStateDto.Ringing,
        CallParticipantState.Joined => CallParticipantStateDto.Joined,
        CallParticipantState.Left => CallParticipantStateDto.Left,
        CallParticipantState.Declined => CallParticipantStateDto.Declined,
        CallParticipantState.Missed => CallParticipantStateDto.Missed,
        CallParticipantState.Removed => CallParticipantStateDto.Removed,
        _ => CallParticipantStateDto.Unspecified,
    };

    public static CallRoleDto Role(CallParticipantRole role) => role switch
    {
        CallParticipantRole.Host => CallRoleDto.Host,
        CallParticipantRole.Cohost => CallRoleDto.Cohost,
        CallParticipantRole.Viewer => CallRoleDto.Viewer,
        _ => CallRoleDto.Participant,
    };

    /// <summary>A record time (UTC by the records' contract) as an offset.</summary>
    public static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>P4: a link meeting's secret, only to a person with a row in it that is not removed.</summary>
    private static string? Secret(CallSnapshot call, CallSeat? own) =>
        call.LinkSecret is { Length: CallContract.LinkSecretBytes } secret && own is not null && own.State != CallParticipantState.Removed
            ? Base64Url.EncodeToString(secret)
            : null;
}
