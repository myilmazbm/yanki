using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Calls;

/// <summary>
/// The M5 call and meeting routes (docs/protocol.md "Arama uçları (T2, T3, T5, T6)", "Toplantılar (T9, K9)"): start in a
/// conversation, open a meeting by link, the list and the single read, accept, decline, cancel, leave, end for everyone,
/// join, locate (T6's "where is my call") and the host controls. Ownership: the routes, handler signatures, result unions
/// and endpoint metadata are frozen by m5-contracts (they produce the committed OpenAPI document). The bodies and
/// <see cref="CallEndpointServices"/> are m5-calls' (start, reads, accept, decline, cancel, leave, end, locate) and
/// m5-meetings' (meeting creation, join, host controls). Every body answers <c>501 not_implemented</c> until then.
/// </summary>
/// <remarks>
/// As in the chat API: path ids are bound as strings (a malformed id answers like a well-formed unknown one,
/// <c>404 not_found</c>); request bodies are read from <see cref="HttpContext.Request"/> (<c>ChatHttp.ReadObjectAsync</c>)
/// so that a malformed body is <c>400 bad_request</c> with the chat problem body; the <c>Accepts</c> metadata documents the
/// shapes. Errors are chat problems (<see cref="ChatProblems"/>) with the M5 codes of the protocol ("Arama hata kodları
/// (M5)"); a transient database failure is <c>503 unavailable</c>, no healthy media node <c>503 media_unavailable</c>.
/// A call that the caller may not see (not a member of its conversation; for a link meeting, no participant row and no
/// right secret) is <c>404</c> on every route, never <c>403</c>.
/// </remarks>
public static class CallEndpoints
{
    /// <summary>OpenAPI tag of every call and meeting endpoint.</summary>
    public const string Tag = "calls";

    /// <summary>The prefix of the call routes (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string CallsPath = "/calls";

    /// <summary>The prefix of the link meeting route (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string MeetingsPath = "/meetings";

    /// <summary>
    /// Registers <see cref="CallEndpointServices"/> (with <c>TryAdd</c>, so tests can pre-register fakes); called from
    /// <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c> (m5-contracts: <c>Modules.cs</c> is the lead's).
    /// </summary>
    public static IServiceCollection AddYankiCallEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<CallEndpointServices>(sp));
        return services;
    }

    /// <summary>Maps the call and meeting endpoints. Every endpoint requires a session.</summary>
    public static RouteGroupBuilder MapYankiCalls(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapPost("/conversations/{id}/calls", StartCallAsync)
            .WithName("CallsStart")
            .WithSummary("M5: starts a ringing call or a meeting in a conversation; a live call there is answered instead (201 new, 200 existing or repeated).")
            .Accepts<StartCallRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallStart))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status409Conflict,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapPost(MeetingsPath, CreateMeetingAsync)
            .WithName("CallsCreateMeeting")
            .WithSummary("M5: opens a meeting bound to no conversation, joined by its link; the creator is its host (201 new, 200 repeated).")
            .Accepts<CreateMeetingRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallStart))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status409Conflict,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapGet(CallsPath, ListCallsAsync)
            .WithName("CallsList")
            .WithSummary("M5: the caller's ringing and live calls and the live calls of the caller's conversations (read after every Welcome and ResyncRequired).")
            .ChatProblemResponses();

        group.MapGet(CallsPath + "/{id}", GetCallAsync)
            .WithName("CallsGet")
            .WithSummary("M5: one call with its participants and the caller's seat.")
            .ChatProblemResponses(StatusCodes.Status404NotFound);

        group.MapPost(CallsPath + "/{id}/accept", AcceptCallAsync)
            .WithName("CallsAccept")
            .WithSummary("M5: answers a ring; the request id takes a free seat, never one another request holds (a repeat gets a fresh token for the same seat).")
            .Accepts<CallSeatRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status409Conflict,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/decline", DeclineCallAsync)
            .WithName("CallsDecline")
            .WithSummary("M5: declines a ring; idempotent, answers the present state.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/cancel", CancelCallAsync)
            .WithName("CallsCancel")
            .WithSummary("M5: the caller gives up a ringing call; idempotent, answers the present state (an answered call is not ended).")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/leave", LeaveCallAsync)
            .WithName("CallsLeave")
            .WithSummary("M5: the caller leaves the call; idempotent, answers the present state.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/end", EndCallAsync)
            .WithName("CallsEnd")
            .WithSummary("M5: ends the call for everyone (the caller of a 1:1 call, a meeting's host or cohost; nobody in a group call); idempotent.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/join", JoinCallAsync)
            .WithName("CallsJoin")
            .WithSummary("M5: enters a live call or meeting (by membership, by a link meeting's secret, or as a person already in it); a new request id takes the seat over from another device.")
            .Accepts<JoinCallRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status409Conflict,
                StatusCodes.Status422UnprocessableEntity,
                StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/locate", LocateCallAsync)
            .WithName("CallsLocate")
            .WithSummary("M5: a fresh signalling address and token for the seat this request id holds; moves the room to a healthy media node when its node is gone (T6).")
            .Accepts<CallSeatRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status409Conflict,
                StatusCodes.Status429TooManyRequests);

        group.MapPost(CallsPath + "/{id}/participants/{userId}/mute", MuteParticipantAsync)
            .WithName("CallsMuteParticipant")
            .WithSummary("M5: a meeting's host or cohost mutes a participant's microphone (no remote unmute); idempotent.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapDelete(CallsPath + "/{id}/participants/{userId}", RemoveParticipantAsync)
            .WithName("CallsRemoveParticipant")
            .WithSummary("M5: a meeting's host or cohost removes a participant, who is kept out of the meeting; idempotent.")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status429TooManyRequests);

        group.MapPut(CallsPath + "/{id}/participants/{userId}/cohost", SetCohostAsync)
            .WithName("CallsSetCohost")
            .WithSummary("M5: the meeting's host makes a participant a cohost or takes it back; idempotent.")
            .Accepts<CallCohostRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.CallRequest))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status429TooManyRequests);

        return group;
    }

    /// <summary>Starts a call or a meeting in a conversation, or answers the live one.</summary>
    // M5 (T3, K8, P3): 201 new; 200 a live call of the conversation (the start joins it, or accepts it when it rings the
    // caller) or a repeated requestId. Order of answers: docs/protocol.md "Arama uçları". The body is m5-calls'.
    internal static async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> StartCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests
            ? await requests.StartAsync(id, principal, context, cancellationToken)
            : ChatProblems.NotImplemented();
    }

    /// <summary>Opens a meeting by link.</summary>
    // M5 (T9, K9, P4): 201 new; 200 a repeated requestId. The body is m5-meetings' (CallRequests.Meetings.cs).
    internal static async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> CreateMeetingAsync(
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests
            ? await requests.CreateMeetingAsync(principal, context, cancellationToken)
            : ChatProblems.NotImplemented();
    }

    /// <summary>The caller's ringing and live calls.</summary>
    // M5 (T1 a, T11): the read after every Welcome and every ResyncRequired; measured before the level freezes
    // (docs/m5-plan.md T1, exit line 9). The body is m5-calls'.
    internal static async Task<Results<Ok<CallListResponse>, ProblemHttpResult>> ListCallsAsync(
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests ? await requests.ListAsync(principal, cancellationToken) : ChatProblems.NotImplemented();
    }

    /// <summary>One call.</summary>
    // M5 (T1, T3): 404 for whoever may not see it. The body is m5-calls'.
    internal static async Task<Results<Ok<CallResponse>, ProblemHttpResult>> GetCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests ? await requests.GetAsync(id, principal, cancellationToken) : ChatProblems.NotImplemented();
    }

    /// <summary>Accepts a ringing call.</summary>
    // M5 (T3, T5): the body is m5-calls'.
    internal static async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> AcceptCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests ? await requests.AcceptAsync(id, principal, context, cancellationToken) : ChatProblems.NotImplemented();
    }

    /// <summary>Declines a ring.</summary>
    // M5 (T3): the body is m5-calls'.
    internal static Task<Results<Ok<CallResponse>, ProblemHttpResult>> DeclineCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken) =>
        ActAsync(id, context, services, CallAction.Decline, cancellationToken);

    /// <summary>Cancels a ringing call.</summary>
    // M5 (T3): the body is m5-calls'.
    internal static Task<Results<Ok<CallResponse>, ProblemHttpResult>> CancelCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken) =>
        ActAsync(id, context, services, CallAction.Cancel, cancellationToken);

    /// <summary>Leaves a call.</summary>
    // M5 (T3): the body is m5-calls'.
    internal static Task<Results<Ok<CallResponse>, ProblemHttpResult>> LeaveCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken) =>
        ActAsync(id, context, services, CallAction.Leave, cancellationToken);

    /// <summary>Ends a call for everyone.</summary>
    // M5 (T3, T9): the body is m5-calls' (a ringing call's caller) and m5-meetings' (a meeting's host or cohost).
    internal static Task<Results<Ok<CallResponse>, ProblemHttpResult>> EndCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken) =>
        ActAsync(id, context, services, CallAction.End, cancellationToken);

    /// <summary>Joins a live call or meeting.</summary>
    // M5 (T5, T9, K9): the body is m5-meetings' (CallRequests.Meetings.cs).
    internal static async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> JoinCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests ? await requests.JoinAsync(id, principal, context, cancellationToken) : ChatProblems.NotImplemented();
    }

    /// <summary>Hands the seat of this request a fresh media pair.</summary>
    // M5 (T5, T6): the body is m5-calls' (the move to another node through m5-livekit's seam).
    internal static async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> LocateCallAsync(
        string id,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests ? await requests.LocateAsync(id, principal, context, cancellationToken) : ChatProblems.NotImplemented();
    }

    /// <summary>Mutes a participant's microphone.</summary>
    // M5 (T5, T9): the body is m5-meetings'.
    internal static async Task<Results<Ok<CallResponse>, ProblemHttpResult>> MuteParticipantAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests
            ? await requests.MuteAsync(id, userId, principal, context, cancellationToken)
            : ChatProblems.NotImplemented();
    }

    /// <summary>Removes a participant from a meeting.</summary>
    // M5 (T5, T9): the body is m5-meetings'.
    internal static async Task<Results<Ok<CallResponse>, ProblemHttpResult>> RemoveParticipantAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests
            ? await requests.RemoveAsync(id, userId, principal, context, cancellationToken)
            : ChatProblems.NotImplemented();
    }

    /// <summary>Makes a participant a cohost, or takes it back.</summary>
    // M5 (T9): the body is m5-meetings'.
    internal static async Task<Results<Ok<CallResponse>, ProblemHttpResult>> SetCohostAsync(
        string id,
        string userId,
        HttpContext context,
        [FromServices] CallEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests
            ? await requests.SetCohostAsync(id, userId, principal, context, cancellationToken)
            : ChatProblems.NotImplemented();
    }

    /// <summary>Decline, cancel, leave and end: the present state is the answer.</summary>
    private static async Task<Results<Ok<CallResponse>, ProblemHttpResult>> ActAsync(
        string id,
        HttpContext context,
        CallEndpointServices services,
        CallAction action,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        return services.Requests is { } requests
            ? await requests.ActAsync(id, principal, context, action, cancellationToken)
            : ChatProblems.NotImplemented();
    }
}

/// <summary>
/// Everything the call handler bodies depend on, injected as one parameter so that adding a dependency never changes a
/// frozen handler signature. m5-calls owns this file (m5-meetings adds what its bodies need). Singleton, registered by
/// <see cref="CallEndpoints.AddYankiCallEndpoints"/>.
/// </summary>
/// <remarks>
/// The call module (<see cref="CallsRegistration.AddYankiCalls"/>: the store, the transitions, the hints) is resolved on
/// first use: a node where it is not registered yet answers every call route <c>501 not_implemented</c>, as in wave 0,
/// instead of failing to resolve this parameter.
/// </remarks>
public sealed class CallEndpointServices(IServiceProvider services)
{
    private readonly Lazy<CallRequests?> _requests = new(() =>
        services.GetService<Yanki.Data.Calls.CallTransitions>() is null ? null : ActivatorUtilities.CreateInstance<CallRequests>(services).WithMeetings(services));

    /// <summary>The call routes' bodies; null when the call module is not registered on this node.</summary>
    internal CallRequests? Requests => _requests.Value;
}
