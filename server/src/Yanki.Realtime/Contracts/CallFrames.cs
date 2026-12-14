using Yanki.Core.Calls;
using Yanki.Core.Ids;
using Yanki.Protocol.V1;
using DomainKind = Yanki.Core.Domain.CallKind;
using DomainOutcome = Yanki.Core.Domain.CallOutcome;
using DomainSeatState = Yanki.Core.Domain.CallParticipantState;
using DomainState = Yanki.Core.Domain.CallState;
using WireKind = Yanki.Protocol.V1.CallKind;
using WireOutcome = Yanki.Protocol.V1.CallOutcome;
using WireSeatState = Yanki.Protocol.V1.CallParticipantState;
using WireState = Yanki.Protocol.V1.CallState;

namespace Yanki.Realtime.Contracts;

/// <summary>
/// M5 (m5-calls; docs/protocol.md "Arama ipucu (T1)"): the call hint frame (<c>ServerFrame.callHint</c>) built from the
/// store's view of a call. Kind, state and outcome are mapped by name (the wire numbers of kind and state are the stored
/// ones plus one); a participant state has the same number on both sides. Pure.
/// </summary>
public static class CallFrames
{
    /// <summary>The hint's <c>ServerFrames.TypeTag</c> (the mesh routes hints on it, <c>ChatFrames.HintTypeTag</c>).</summary>
    public const string HintTypeTag = "callHint";

    /// <summary>
    /// The hint of <paramref name="call"/> at <paramref name="now"/>. With <paramref name="own"/> (the recipient's own
    /// row) the hint carries the recipient's state and, while a request holds their seat, its id: such a frame goes only
    /// to that person's own connections (P2). Without it, the conversation's hint: no field of any person.
    /// </summary>
    public static ServerFrame Hint(CallSnapshot call, CallSeat? own, DateTime now) =>
        new() { Id = UuidV7.Shared.Next().ToString("D"), CallHint = Body(call, own, now) };

    /// <summary>The <c>CallHint</c> body (also an entry of the reserved <c>CallList</c>).</summary>
    public static CallHint Body(CallSnapshot call, CallSeat? own, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(call);
        var hint = new CallHint
        {
            CallId = call.CallId.ToString("D"),
            ConversationId = call.ConversationId?.ToString("D") ?? string.Empty,
            Kind = Kind(call.Kind),
            State = State(call.State),
            Outcome = Outcome(call.Outcome),
            Version = call.Version,
            StartedBy = call.StartedBy.ToString("D"),
            RingRemainingMs = RingRemainingMs(call, now),
        };

        if (own is not null)
        {
            hint.OwnState = SeatState(own.State);
            if (own.State == DomainSeatState.Joined && own.SeatRequestId is { } request)
            {
                hint.SeatRequestId = request.ToString("D");
            }
        }

        return hint;
    }

    /// <summary>
    /// While a row of a live call rings: the milliseconds its ring has left (rounded up, at least 1 while any remain);
    /// 0 (absent on the wire) otherwise and once the deadline passed.
    /// </summary>
    public static uint RingRemainingMs(CallSnapshot call, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.State == DomainState.Ended || call.RingDeadline is not { } deadline || !AnyRinging(call))
        {
            return 0;
        }

        double left = (deadline - now).TotalMilliseconds;
        return left <= 0 ? 0 : (uint)Math.Min(uint.MaxValue, Math.Ceiling(left));
    }

    /// <summary>The wire kind of a stored kind.</summary>
    public static WireKind Kind(DomainKind kind) => kind switch
    {
        DomainKind.Direct => WireKind.Direct,
        DomainKind.Group => WireKind.Group,
        DomainKind.Meeting => WireKind.Meeting,
        _ => WireKind.Unspecified,
    };

    /// <summary>The wire state of a stored state.</summary>
    public static WireState State(DomainState state) => state switch
    {
        DomainState.Ringing => WireState.Ringing,
        DomainState.Active => WireState.Active,
        DomainState.Ended => WireState.Ended,
        _ => WireState.Unspecified,
    };

    /// <summary>The wire outcome of a stored outcome (none while the call lives).</summary>
    public static WireOutcome Outcome(DomainOutcome outcome) => outcome switch
    {
        DomainOutcome.Completed => WireOutcome.Completed,
        DomainOutcome.Missed => WireOutcome.Missed,
        DomainOutcome.Declined => WireOutcome.Declined,
        DomainOutcome.Cancelled => WireOutcome.Cancelled,
        DomainOutcome.Failed => WireOutcome.Failed,
        _ => WireOutcome.Unspecified,
    };

    /// <summary>The wire participant state of a stored one (the same numbers; "invited" is not used and has none).</summary>
    public static WireSeatState SeatState(DomainSeatState state) => state switch
    {
        DomainSeatState.Ringing => WireSeatState.Ringing,
        DomainSeatState.Joined => WireSeatState.Joined,
        DomainSeatState.Left => WireSeatState.Left,
        DomainSeatState.Declined => WireSeatState.Declined,
        DomainSeatState.Missed => WireSeatState.Missed,
        DomainSeatState.Removed => WireSeatState.Removed,
        _ => WireSeatState.Unspecified,
    };

    private static bool AnyRinging(CallSnapshot call)
    {
        foreach (CallSeat seat in call.Participants)
        {
            if (seat.State == DomainSeatState.Ringing)
            {
                return true;
            }
        }

        return false;
    }
}
