using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Media;
using Yanki.Core.Sessions;
using Yanki.Data.Calls;
using Yanki.Server.Endpoints.Chat;
using Yanki.Server.Endpoints.Meetings;

namespace Yanki.Server.Endpoints.Calls;

/// <summary>
/// M5 (m5-meetings; T5, T9, K9, P4, P11, P14, P28): the bodies of the meeting routes: opening a meeting by link, joining a
/// live call or meeting (by membership, by the link's secret, or as a person already in it), and the host controls (mute,
/// remove, co-host). Every change goes through <see cref="CallTransitions"/> and the state machine, which decides it in
/// SQL first (one guarded statement that raises the call's version); the media side is called only after the commit.
/// </summary>
/// <remarks>
/// <para><b>The link's secret</b> (P4) is made here (32 random bytes), stored as it is, compared in constant time
/// (<see cref="CryptographicOperations.FixedTimeEquals"/>) and handed back only in the call object of a person with a row
/// that is not removed (<see cref="CallHttp"/>). It is never logged, never in an error text, never in a metric. A wrong
/// secret and a meeting that does not exist cost the same (the same seek, the same comparison against a stand-in of the
/// same length) and answer the same <c>404</c>.</para>
/// <para><b>LiveKit down during a control.</b> Remove and co-host are SQL's decision first: the answer is <c>200</c> with
/// the new state; the room is caught up by the reconciliation (a removed person found in the room is removed again; P28's
/// second shield, a viewer found publishing losing it, is not built yet: a demotion whose drop was lost leaves the person
/// publishing, CallMembershipBackstopTests). Mute has no state of ours to carry it out later: it answers
/// <c>503 media_unavailable</c> when the media node does not take it.</para>
/// </remarks>
internal sealed partial class CallRequests
{
    /// <summary>The stand-in a given secret is compared with when there is no stored one (same length, never equal in practice).</summary>
    private static readonly byte[] NoSecret = RandomNumberGenerator.GetBytes(CallContract.LinkSecretBytes);

    private SqlMeetingStore? _meetings;
    private int _maxTitle = new ChatOptions().MaxGroupTitleLength;

    private SqlMeetingStore Meetings => _meetings ?? throw new InvalidOperationException("The meeting reads are not attached.");

    /// <summary>Attaches what the meeting bodies need besides the call module (once, before the first request).</summary>
    internal CallRequests WithMeetings(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _meetings = services.GetService<SqlMeetingStore>() ?? ActivatorUtilities.CreateInstance<SqlMeetingStore>(services);
        _maxTitle = services.GetService<IOptions<ChatOptions>>()?.Value.MaxGroupTitleLength ?? _maxTitle;
        return this;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Link meeting
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary><c>POST /api/v1/meetings</c>: a meeting bound to no conversation, joined by its link; the creator is its host.</summary>
    public async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> CreateMeetingAsync(
        SessionPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        // biçim → 400
        if (await ReadMeetingAsync(context, cancellationToken) is not { } body)
        {
            return ChatProblems.BadRequest();
        }

        // başlık sınırı → 422
        if (body.Title is { } title && (CodePoints(title) > _maxTitle || title.Length > CallBounds.TitleMaxUnits))
        {
            return ChatProblems.LimitExceeded();
        }

        try
        {
            // medya yapılandırılmamış → 503
            if (!MediaConfigured)
            {
                return MediaUnavailable();
            }

            // aynı anahtar → 200 (bittiyse 409)
            if (await Meetings.ReadStartedAsync(principal.UserId, body.RequestId, cancellationToken) is { } repeated)
            {
                return await RepeatStartAsync(repeated, principal, body.RequestId, cancellationToken);
            }

            // başlatma kovası → 429; only a 201 draws (the start's rule)
            double rate = _media.CallStartsPerMinute / 60d;
            if (!_starts.TryTake(principal.UserId, rate, _media.CallStartBurst, out TimeSpan retryAfter))
            {
                return ChatProblems.RateLimited(context, retryAfter);
            }

            Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult> made;
            try
            {
                made = await OpenMeetingAsync(body, principal, cancellationToken);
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
            return Unavailable("POST /api/v1/meetings", ex);
        }
    }

    /// <summary>The creation's steps after the bucket: the healthy-node check, the insert, the placement, the hints, the seat's pair.</summary>
    private async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> OpenMeetingAsync(
        MeetingBody body,
        SessionPrincipal principal,
        CancellationToken cancellationToken)
    {
        // sağlıklı düğüm yok → 503, nothing written
        if (!AnyHealthy())
        {
            return MediaUnavailable();
        }

        DateTime now = _transitions.Now();
        var request = new NewCall(
            CallKind.Meeting,
            ConversationId: null,
            principal.UserId,
            body.RequestId,
            principal.SessionId,
            RingDeadline: null,
            body.Webinar,
            body.Title,
            RandomNumberGenerator.GetBytes(CallContract.LinkSecretBytes),
            Ring: [],
            now);
        CallCreateResult created = await _store.CreateAsync(request, cancellationToken);
        if (created.Kind != CallCreateKind.Created)
        {
            // The same request raced itself: the first creation's meeting is the answer.
            return await RepeatStartAsync(created.Call.CallId, principal, body.RequestId, cancellationToken);
        }

        // P20, the start's own path: placed first, announced after with the placement (a created call's hints without one
        // tell nobody); a meeting no node takes ends FAILED, announced to nobody, and answers 503.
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

    // ---------------------------------------------------------------------------------------------------------------
    // Join
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>POST /api/v1/calls/{id}/join</c>: takes (or repeats, or takes over from another device) a seat in a live call
    /// the person may see, or in a link meeting whose secret they give. A person whose row rings accepts.
    /// </summary>
    public async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> JoinAsync(string id, SessionPrincipal principal, HttpContext context, CancellationToken cancellationToken)
    {
        // biçim → 400
        if (await ReadJoinAsync(context, cancellationToken) is not { } body)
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
                return await JoinBySecretAsync(callId, body, principal, context, cancellationToken);
            }

            // arama kovası → 429, then the state's answers (403 call_removed, 409 call_ended, 422 call_full) and 503
            if (!TakeRequest(principal.UserId, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            return AsOk(await SeatAsync(call, principal, body.RequestId, actor: principal.UserId, cancellationToken));
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("POST /api/v1/calls/{id}/join", ex);
        }
    }

    /// <summary>
    /// A person who may not see the call yet: only a link meeting's right secret admits them. The call bucket is drawn
    /// first, before anything about the call is read, so attempts are limited per person whatever they guess; a wrong
    /// secret, a missing one and a call that does not exist (or belongs to a conversation) answer the same <c>404</c>
    /// after the same work.
    /// </summary>
    /// <remarks>
    /// The protocol's join row (the lead's decision): for a person who cannot see the call the bucket answers 429 before
    /// the 404, since a 404 that costs nothing would leave guessing unlimited; link joins share the call request bucket
    /// (<c>CallRequestsPerSecond</c>, <c>CallRequestBurst</c>) and have no setting of their own.
    /// </remarks>
    private async Task<Results<Ok<CallJoinResponse>, ProblemHttpResult>> JoinBySecretAsync(
        Guid callId,
        JoinBody body,
        SessionPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!TakeRequest(principal.UserId, context, out ProblemHttpResult? limited))
        {
            return limited;
        }

        byte[]? stored = await Meetings.ReadLinkSecretAsync(callId, cancellationToken);
        bool given = CallContract.TryDecodeLinkSecret(body.Secret, out byte[] secret);
        bool equal = CryptographicOperations.FixedTimeEquals(stored ?? NoSecret, given ? secret : NoSecret);
        if (!equal || stored is null || !given)
        {
            return ChatProblems.NotFound();
        }

        CallSnapshot? call = await _store.ReadAsync(callId, cancellationToken);
        if (call is null || call.ConversationId is not null)
        {
            return ChatProblems.NotFound();
        }

        // The secret proved the right to take a seat: the write needs no row of the person (actor null).
        return AsOk(await SeatAsync(call, principal, body.RequestId, actor: null, cancellationToken));
    }

    /// <summary>
    /// A join (an accept when the person's row rings) through the transitions, with the media veto of the call routes,
    /// then the seat's media pair. <paramref name="actor"/> proves the person's right to see the call in the write; null
    /// when the link's secret proved it.
    /// </summary>
    private async Task<Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult>> SeatAsync(
        CallSnapshot call,
        SessionPrincipal principal,
        Guid requestId,
        Guid? actor,
        CancellationToken cancellationToken)
    {
        if (actor is not null)
        {
            return await TakeSeatAsync(
                call,
                principal,
                requestId,
                static (user, request, session) => new CallJoinEvent(user, request, session),
                cancellationToken,
                acceptWhenRinging: true);
        }

        // P20, as the call routes do it (TakeSeatAsync): a meeting left unplaced by its creation's request that died is
        // placed and announced before a seat is taken in it.
        if (NeedsPlacement(call) && MediaConfigured && AnyHealthy())
        {
            (CallSnapshot? placed, ProblemHttpResult? unplaced) = await PlaceAndAnnounceAsync(call, cancellationToken);
            if (placed is null)
            {
                return unplaced!;
            }

            call = placed;
        }

        Guid user = principal.UserId;
        Guid session = principal.SessionId;
        CallTransitionResult result = await _transitions.RunAsync(
            call,
            _ => new CallJoinEvent(user, requestId, session),
            actor: null,
            veto: (_, decision) => decision.Answer != CallAnswer.Ok || (MediaConfigured && AnyHealthy()),
            cancellationToken);
        if (result.Call is null)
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
    // Host controls
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>POST /api/v1/calls/{id}/participants/{userId}/mute</c>: a host or co-host mutes a seated participant's
    /// microphone at LiveKit (no remote unmute; no state of ours changes, so no version and no hint).
    /// </summary>
    /// <remarks>
    /// The caller's right is decided on the snapshot read at the start and nothing is written, so there is no guarded
    /// statement to decide it again: a co-host demoted or removed between that read and the media call still mutes once.
    /// Accepted: the muted person unmutes, nothing persistent changes, and a guarded no-op write would raise the version,
    /// which a mute must not do. Remove, co-host and end are decided again on the written row.
    /// </remarks>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A media node that does not take the mute is answered 503; nothing of ours changed to carry out later.")]
    public async Task<Results<Ok<CallResponse>, ProblemHttpResult>> MuteAsync(
        string id,
        string userId,
        SessionPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!ChatHttp.TryParseId(id, out Guid callId) || !ChatHttp.TryParseId(userId, out Guid target))
        {
            return ChatProblems.NotFound();
        }

        Guid user = principal.UserId;
        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, user, cancellationToken);
            if (call is null)
            {
                return ChatProblems.NotFound();
            }

            // çalan arama ya da çağıran host/cohost değil → 403
            if (!MayControl(call, user))
            {
                return ChatProblems.Forbidden();
            }

            if (!TakeRequest(user, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            // The state machine's verdict on the snapshot (it never writes for a mute): the target's row, and whether the
            // target is seated at all.
            CallDecision decision = CallStateMachine.Decide(call, new CallMuteEvent(user, target), _transitions.Now(), _transitions.Rules);
            switch (decision.Answer)
            {
                case CallAnswer.NotAllowed:
                    return ChatProblems.Forbidden();
                case CallAnswer.NotInCall:
                    return ChatProblems.NotFound();
                case CallAnswer.Ok when decision.Effects.MuteMicrophone is { } muted && call.MediaNode is { } node && call.MediaRoomId is { } room:
                    if (Rooms is not { } rooms)
                    {
                        return MediaUnavailable();
                    }

                    try
                    {
                        await rooms.MuteMicrophoneAsync(new MediaRoomRef(node, room, call.CallId), muted, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        MeetingLog.MuteFailed(_logger, call.CallId, ex.GetType().Name);
                        return MediaUnavailable();
                    }

                    break;
            }

            return TypedResults.Ok(new CallResponse(CallHttp.ToDto(call, user, withParticipants: false), _time.GetUtcNow()));
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("POST /api/v1/calls/{id}/participants/{userId}/mute", ex);
        }
    }

    /// <summary>
    /// <c>DELETE /api/v1/calls/{id}/participants/{userId}</c>: a host or co-host removes a participant, who is kept out
    /// (the row says removed, by whom and when; dropped at LiveKit with the revocation written; their devices are told).
    /// </summary>
    public async Task<Results<Ok<CallResponse>, ProblemHttpResult>> RemoveAsync(
        string id,
        string userId,
        SessionPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!ChatHttp.TryParseId(id, out Guid callId) || !ChatHttp.TryParseId(userId, out Guid target))
        {
            return ChatProblems.NotFound();
        }

        Guid user = principal.UserId;
        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, user, cancellationToken);
            if (call is null)
            {
                return ChatProblems.NotFound();
            }

            // çalan arama, çağıran host/cohost değil, hedef host ya da çağıranın kendisi → 403
            if (!MayControl(call, user) || target == user || call.SeatOf(target)?.Role == CallParticipantRole.Host)
            {
                return ChatProblems.Forbidden();
            }

            if (!TakeRequest(user, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            // Decided again on the row the write finds: a co-host demoted meanwhile loses the write and is refused.
            CallTransitionResult result = await _transitions.RunAsync(call, _ => new CallRemoveEvent(user, target), actor: user, veto: null, cancellationToken);
            return ControlAnswer(result, user);
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("DELETE /api/v1/calls/{id}/participants/{userId}", ex);
        }
    }

    /// <summary>
    /// <c>PUT /api/v1/calls/{id}/participants/{userId}/cohost</c>: the host makes a participant a co-host or takes it back.
    /// In a webinar a promotion is granted on the live connection; a demotion drops the person with the revocation and
    /// keeps the seat, and the client comes back as a viewer through "where is my call" (P28).
    /// </summary>
    public async Task<Results<Ok<CallResponse>, ProblemHttpResult>> SetCohostAsync(
        string id,
        string userId,
        SessionPrincipal principal,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        // biçim → 400
        if (await ReadCohostAsync(context, cancellationToken) is not { } cohost)
        {
            return ChatProblems.BadRequest();
        }

        if (!ChatHttp.TryParseId(id, out Guid callId) || !ChatHttp.TryParseId(userId, out Guid target))
        {
            return ChatProblems.NotFound();
        }

        Guid user = principal.UserId;
        try
        {
            CallSnapshot? call = await _access.ReadVisibleAsync(callId, user, cancellationToken);
            if (call is null)
            {
                return ChatProblems.NotFound();
            }

            // çalan arama, çağıran host değil ya da hedef kendisi → 403
            if (!MayControl(call, user) || call.SeatOf(user)?.Role != CallParticipantRole.Host || target == user)
            {
                return ChatProblems.Forbidden();
            }

            if (!TakeRequest(user, context, out ProblemHttpResult? limited))
            {
                return limited;
            }

            CallTransitionResult result = await _transitions.RunAsync(call, _ => new CallSetCohostEvent(user, target, cohost), actor: user, veto: null, cancellationToken);
            return ControlAnswer(result, user);
        }
        catch (DataUnavailableException ex)
        {
            return Unavailable("PUT /api/v1/calls/{id}/participants/{userId}/cohost", ex);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A host or co-host of a meeting who was not removed (the checks before the bucket; the state machine decides again).</summary>
    internal static bool MayControl(CallSnapshot call, Guid user) =>
        call.Kind == CallKind.Meeting &&
        call.SeatOf(user) is { State: not CallParticipantState.Removed, Role: CallParticipantRole.Host or CallParticipantRole.Cohost };

    /// <summary>The answer of a remove or co-host change: the call as the write left it, or the refusal.</summary>
    private Results<Ok<CallResponse>, ProblemHttpResult> ControlAnswer(CallTransitionResult result, Guid user)
    {
        if (result.IsNotVisible || result.Call is null)
        {
            return ChatProblems.NotFound();
        }

        return result.Answer switch
        {
            CallAnswer.NotAllowed => ChatProblems.Forbidden(),
            CallAnswer.NotInCall or CallAnswer.Removed => ChatProblems.NotFound(),
            _ => TypedResults.Ok(new CallResponse(CallHttp.ToDto(result.Call, user, withParticipants: false), _time.GetUtcNow())),
        };
    }

    private static Results<Ok<CallJoinResponse>, ProblemHttpResult> AsOk(Results<Created<CallJoinResponse>, Ok<CallJoinResponse>, ProblemHttpResult> answer) =>
        answer.Result switch
        {
            Ok<CallJoinResponse> ok => ok,
            Created<CallJoinResponse> created => TypedResults.Ok(created.Value),
            ProblemHttpResult problem => problem,
            _ => ChatProblems.Unavailable(),
        };

    private static int CodePoints(string text)
    {
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    /// <summary>The creation's body: <c>requestId</c>, optional non-empty string <c>title</c>, optional boolean <c>webinar</c>.</summary>
    private static async Task<MeetingBody?> ReadMeetingAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ChatHttp.RequestBody read = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using JsonDocument? document = read.Document;
        if (document is null || !ChatHttp.TryGetId(document.RootElement, "requestId", out Guid requestId))
        {
            return null;
        }

        JsonElement root = document.RootElement;
        string? title = null;
        if (root.TryGetProperty("title", out JsonElement titleValue) && titleValue.ValueKind != JsonValueKind.Null)
        {
            if (titleValue.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(titleValue.GetString()))
            {
                return null;
            }

            title = titleValue.GetString();
        }

        bool webinar = false;
        if (root.TryGetProperty("webinar", out JsonElement flag) && flag.ValueKind != JsonValueKind.Null)
        {
            if (flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return null;
            }

            webinar = flag.GetBoolean();
        }

        return new MeetingBody(requestId, title, webinar);
    }

    /// <summary>The join's body: <c>requestId</c> and an optional string <c>secret</c> (its shape is checked with the secret).</summary>
    private static async Task<JoinBody?> ReadJoinAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ChatHttp.RequestBody read = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using JsonDocument? document = read.Document;
        if (document is null || !ChatHttp.TryGetId(document.RootElement, "requestId", out Guid requestId))
        {
            return null;
        }

        string? secret = null;
        if (document.RootElement.TryGetProperty("secret", out JsonElement value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            secret = value.GetString();
        }

        return new JoinBody(requestId, secret);
    }

    /// <summary>The co-host body: <c>{"cohost": true | false}</c>.</summary>
    private static async Task<bool?> ReadCohostAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ChatHttp.RequestBody read = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using JsonDocument? document = read.Document;
        return document is not null &&
            document.RootElement.TryGetProperty("cohost", out JsonElement value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
    }

    private sealed record MeetingBody(Guid RequestId, string? Title, bool Webinar)
    {
        public override string ToString() => $"MeetingBody {{ Webinar = {Webinar} }}";
    }

    private sealed record JoinBody(Guid RequestId, string? Secret)
    {
        /// <summary>Never prints the secret.</summary>
        public override string ToString() => "JoinBody";
    }
}
