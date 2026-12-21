using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Yanki.WsLoad;

/// <summary>
/// M5 line 9's call load (docs/m5-plan.md 1.3 line 9, P57 c; docs/load-tools.md "M5 eklemeleri"): <c>--call-rate</c>
/// calls are set up per second, open loop, each in a DM whose two members are connected clients of the run, and each
/// does on the wire what a device does, without media: the caller starts the call (<c>POST
/// /api/v1/conversations/{id}/calls</c>, <c>mode: ring</c>); the callee's connection receives the ring hint
/// (<c>callHint</c>, own state <c>RINGING</c>); then, by the drawn plan, the callee accepts after one to three seconds
/// and one of the two hangs up (<c>leave</c>) after <c>--call-talk</c>, or the callee declines after one to three seconds,
/// or the caller cancels after two to five seconds, or nobody answers and the server's ring pass ends the call at its
/// deadline. Both parties then receive the end hint (state <c>ENDED</c>, its outcome) and the call card
/// (<c>MESSAGE_KIND_CALL</c>) in their DM. The media pair in the answers is never used: no seat ever has a media session,
/// so the P48 rule (a seat without media is ended 45 s after it was taken) would end an answered call that outlived it;
/// a call that the server ends before the load's hang-up is counted (<c>endedByServer</c>) and fails the run.
/// </summary>
/// <remarks>
/// A client is a party of at most one call of the load at a time (<see cref="VirtualClient.CallBusy"/>), so a DM never
/// has two (the server's one-live-call rule is never what refuses a start). Distributions are of the calls whose start
/// was intended in the steady window; every call of the traffic counts for the checks. Ids are from the one UUIDv7
/// source; no token, media token or address is written anywhere.
/// </remarks>
internal sealed class CallTraffic(LoadOptions options, RunContext context)
{
    private const int CallerSide = 0;
    private const int CalleeSide = 1;
    private const int StateEnded = 3;
    private const int OwnRinging = 1;

    /// <summary>How many hints for another call the report lists with both ids.</summary>
    private const int AnotherCallKept = 5;
    private static readonly TimeSpan RingWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EndWait = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<Guid, CallRun> _byConversation = new();
    private readonly ConcurrentDictionary<string, long> _errors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CallRun, byte> _running = new();
    private (Guid Conversation, VirtualClient A, VirtualClient B)[] _pairs = [];
    private readonly long[] _planned = new long[4];
    private readonly long[] _outcomes = new long[6];
    private int _live;
    private int _liveMin = int.MaxValue;
    private int _liveMax;
    private long _liveSum;
    private long _liveSamples;

    // Counters (every call of the traffic).
    private long _issued;
    private long _noPair;
    private long _started;
    private long _startFailures;
    private long _ringMissing;
    private long _writeFailures;
    private long _endMissing;
    private long _cardMissing;
    private long _outcomeMismatch;
    private long _endedByServer;
    private long _cardsSeen;
    private long _hintsForAnotherCall;
    private readonly (Guid RunCall, Guid HintCall, int State, int Outcome)[] _anotherCall = new (Guid, Guid, int, int)[AnotherCallKept];
    private long _steadyScheduled;
    private long _steadyNoPair;

    /// <summary>The plans a call can draw, in report order.</summary>
    internal static readonly string[] PlanNames = ["answered", "declined", "cancelled", "unanswered"];

    /// <summary>The outcome each plan must end with (wire numbers of <c>CallOutcome</c>).</summary>
    private static readonly int[] ExpectedOutcome = [1, 3, 4, 2];

    public Histogram StartMs { get; } = new();

    public Histogram InviteToRingMs { get; } = new();

    public Histogram AcceptMs { get; } = new();

    public Histogram HangUpMs { get; } = new();

    public Histogram EndToEndHintMs { get; } = new();

    public Histogram EndToCardMs { get; } = new();

    /// <summary>
    /// <c>--call-ring-gaps</c> (the re-announce measure, docs/m5-plan.md P36's follow-up): the time between two ring hints
    /// (own state <c>RINGING</c>) of one call on the callee's connection, the first hint included; steady calls only.
    /// </summary>
    public Histogram RingGapMs { get; } = new();

    private long _ringGapsOver5s;

    /// <summary>
    /// <c>--call-ring-gaps</c>: from a call's last ring hint to its end hint on the callee's connection (a call whose
    /// re-announces stopped for good shows here, not among the gaps); steady calls only.
    /// </summary>
    public Histogram LastRingToEndMs { get; } = new();

    /// <summary>
    /// The bound <see cref="LastRingToEndMs"/> is counted against (docs/m5-plan.md P70): the announce (every node, every
    /// 3 s) and the ring-out (the claimed pass: 3 s interval, claimed within 1 s, plus the pass) run on separate
    /// schedules, so in ordinary operation the last ring hint can come up to 3 + 3 + 1 s and a pass before the end hint.
    /// The constants live in Yanki.Realtime (<c>CallRingAnnouncer.Interval</c>) and Yanki.Server (the ring pass's job),
    /// which the tool does not reference: written as a number here.
    /// </summary>
    internal static readonly TimeSpan LastRingToEndBound = TimeSpan.FromSeconds(8);

    private long _lastRingToEndOver8s;

    /// <summary>The DM pairs found (both members are clients of this run).</summary>
    public int Pairs => _pairs.Length;

    /// <summary>Pairs the callers from the clients' DMs; call once the ramp is over.</summary>
    public void Start(IReadOnlyList<VirtualClient> clients)
    {
        var first = new Dictionary<Guid, int>();
        var pairs = new List<(Guid, VirtualClient, VirtualClient)>();
        for (int i = 0; i < clients.Count; i++)
        {
            VirtualClient client = clients[i];
            if (client.Device != 0 || !client.Synced)
            {
                continue;
            }

            foreach (Guid dm in client.DmIds)
            {
                if (first.TryGetValue(dm, out int other))
                {
                    pairs.Add((dm, clients[other], client));
                    first.Remove(dm);
                }
                else
                {
                    first[dm] = i;
                }
            }
        }

        _pairs = [.. pairs];
    }

    /// <summary>The pacer's issue for the call stream: one call at <paramref name="intended"/>, run off the pacer thread.</summary>
    public void Issue(long intended)
    {
        bool steady = context.Metrics.InSteady(intended);
        Interlocked.Increment(ref _issued);
        if (steady)
        {
            Interlocked.Increment(ref _steadyScheduled);
        }

        if (!TryTakePair(out (Guid Conversation, VirtualClient A, VirtualClient B) pair))
        {
            Interlocked.Increment(ref _noPair);
            if (steady)
            {
                Interlocked.Increment(ref _steadyNoPair);
            }

            return;
        }

        bool callerIsA = Random.Shared.Next(2) == 0;
        double draw = Random.Shared.NextDouble();
        int plan = draw < options.CallDeclineShare ? 1
            : draw < options.CallDeclineShare + options.CallCancelShare ? 2
            : draw < options.CallDeclineShare + options.CallCancelShare + options.CallMissShare ? 3
            : 0;
        CallRun run = Register(pair.Conversation, callerIsA ? pair.A : pair.B, callerIsA ? pair.B : pair.A, plan, intended, steady);
        ThreadPool.UnsafeQueueUserWorkItem(static state => _ = state.Self.RunAsync(state.Run), (Self: this, Run: run), preferLocal: false);
    }

    /// <summary>A call of the load in <paramref name="conversation"/>: the run its frames are matched to (tests start none).</summary>
    internal CallRun Register(Guid conversation, VirtualClient caller, VirtualClient callee, int plan, long intended, bool steady)
    {
        var run = new CallRun(conversation, caller, callee, plan, intended, steady);
        _byConversation[conversation] = run;
        _running[run] = 0;
        Interlocked.Increment(ref _planned[plan]);
        return run;
    }

    /// <summary>A run's end (its <see cref="RunAsync"/>'s last step): the conversation and both clients are free again.</summary>
    internal void Finish(CallRun run)
    {
        if (Interlocked.Exchange(ref run.LiveCounted, 2) == 1)
        {
            Interlocked.Decrement(ref _live);
        }

        _byConversation.TryRemove(new KeyValuePair<Guid, CallRun>(run.Conversation, run));
        Volatile.Write(ref run.Caller.CallBusy, 0);
        Volatile.Write(ref run.Callee.CallBusy, 0);
        _running.TryRemove(run, out _);
    }

    /// <summary>
    /// Call hints that reached a party of a run in the run's conversation but were about another call (see
    /// <see cref="CallRun.Takes"/>): not applied to the run. In ordinary operation a ring stop of the previous call in
    /// the same DM (docs/m5-plan.md P70 b) can arrive after the next call started; docs/m5-measurements.md section 24.
    /// </summary>
    public long HintsForAnotherCall => Interlocked.Read(ref _hintsForAnotherCall);

    /// <summary>The first <see cref="AnotherCallKept"/> of those hints: the run's call and the hint's.</summary>
    internal IReadOnlyList<(Guid RunCall, Guid HintCall, int State, int Outcome)> FirstHintsForAnotherCall =>
        [.. _anotherCall.Take((int)Math.Min(HintsForAnotherCall, AnotherCallKept))];

    /// <summary>A <c>callHint</c> on <paramref name="client"/>'s connection.</summary>
    public void OnHint(VirtualClient client, ServerFrameView frame, long now)
    {
        if (!_byConversation.TryGetValue(frame.ConversationId, out CallRun? run))
        {
            return;
        }

        int side = ReferenceEquals(client, run.Caller) ? CallerSide : ReferenceEquals(client, run.Callee) ? CalleeSide : -1;
        if (side < 0)
        {
            return;
        }

        if (!run.Takes(frame.CallId, frame.CallState == StateEnded))
        {
            long n = Interlocked.Increment(ref _hintsForAnotherCall);
            if (n <= AnotherCallKept)
            {
                _anotherCall[n - 1] = (run.CallId, frame.CallId, frame.CallState, frame.CallOutcome);
            }

            return;
        }

        if (options.CallRingGaps && run.Steady && side == CalleeSide && frame.CallOwnState == OwnRinging && frame.CallState != StateEnded
            && Interlocked.Exchange(ref run.LastRingAt, now) is var previous and > 0)
        {
            RingGapMs.RecordTicks(now - previous);
            if (now - previous > Ticks.Of(TimeSpan.FromSeconds(5)))
            {
                Interlocked.Increment(ref _ringGapsOver5s);
            }
        }

        if (side == CalleeSide && frame.CallOwnState == OwnRinging && frame.CallState != StateEnded
            && Interlocked.CompareExchange(ref run.RingAt, now, 0) == 0)
        {
            if (run.Steady)
            {
                InviteToRingMs.RecordTicks(now - run.Intended);
            }

            run.Ringing.TrySetResult();
        }

        if (frame.CallState == StateEnded && Interlocked.CompareExchange(ref run.EndedAt[side], now, 0) == 0)
        {
            if (options.CallRingGaps && run.Steady && side == CalleeSide && Volatile.Read(ref run.LastRingAt) is var last and > 0)
            {
                LastRingToEndMs.RecordTicks(now - last);
                if (now - last > Ticks.Of(LastRingToEndBound))
                {
                    Interlocked.Increment(ref _lastRingToEndOver8s);
                }
            }

            if (Interlocked.Exchange(ref run.LiveCounted, 2) == 1)
            {
                Interlocked.Decrement(ref _live);
            }

            if (frame.CallOutcome > 0)
            {
                Interlocked.CompareExchange(ref run.Outcome, frame.CallOutcome, 0);
            }

            if (run.Plan == 0 && Volatile.Read(ref run.HangUpAt) == 0)
            {
                Interlocked.Exchange(ref run.EndedBeforeHangUp, 1);
            }

            run.Ended[side].TrySetResult();
        }
    }

    /// <summary>A call card (<c>MESSAGE_KIND_CALL</c>) appended in <paramref name="conversation"/> on <paramref name="client"/>'s connection.</summary>
    public void OnCard(VirtualClient client, Guid conversation, long now)
    {
        Interlocked.Increment(ref _cardsSeen);
        if (!_byConversation.TryGetValue(conversation, out CallRun? run))
        {
            return;
        }

        int side = ReferenceEquals(client, run.Caller) ? CallerSide : ReferenceEquals(client, run.Callee) ? CalleeSide : -1;
        if (side >= 0 && Interlocked.CompareExchange(ref run.CardAt[side], now, 0) == 0)
        {
            run.Card[side].TrySetResult();
        }
    }

    /// <summary>Samples the calls that live on the server (from the start's 201 to the first end hint); once a second.</summary>
    public async Task SampleAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (!context.Metrics.InSteady(Stopwatch.GetTimestamp()))
            {
                continue;
            }

            int live = Volatile.Read(ref _live);
            _liveMin = Math.Min(_liveMin, live);
            _liveMax = Math.Max(_liveMax, live);
            _liveSum += live;
            _liveSamples++;
        }
    }

    /// <summary>Waits for the calls still running when the traffic stopped (a ring lasts the server's ringSeconds).</summary>
    public async Task DrainAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        long deadline = Stopwatch.GetTimestamp() + Ticks.Of(limit);
        while (!_running.IsEmpty && Stopwatch.GetTimestamp() < deadline)
        {
            await Task.Delay(250, cancellationToken);
        }
    }

    /// <summary>Calls still running when the report is written (a failed check).</summary>
    public int Unfinished => _running.Count;

    private bool TryTakePair(out (Guid Conversation, VirtualClient A, VirtualClient B) pair)
    {
        pair = default;
        if (_pairs.Length == 0)
        {
            return false;
        }

        for (int attempt = 0; attempt < 64; attempt++)
        {
            (Guid conversation, VirtualClient a, VirtualClient b) = _pairs[Random.Shared.Next(_pairs.Length)];
            if (!a.Welcomed || !b.Welcomed || a.Rehoming || b.Rehoming)
            {
                continue;
            }

            if (Interlocked.CompareExchange(ref a.CallBusy, 1, 0) != 0)
            {
                continue;
            }

            if (Interlocked.CompareExchange(ref b.CallBusy, 1, 0) != 0)
            {
                Volatile.Write(ref a.CallBusy, 0);
                continue;
            }

            pair = (conversation, a, b);
            return true;
        }

        return false;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed call is counted, never fatal to the run.")]
    private async Task RunAsync(CallRun run)
    {
        CancellationToken stop = CancellationToken.None;
        try
        {
            long sent = Stopwatch.GetTimestamp();
            string start = string.Create(CultureInfo.InvariantCulture, $"{{\"requestId\":\"{Yanki.Core.Ids.UuidV7.Shared.Next():D}\",\"mode\":\"ring\"}}");
            HttpOutcome<Guid> started = await Write(run.Caller, $"api/v1/conversations/{run.Conversation:D}/calls", start, run.Intended, stop);
            if (started.Status != HttpStatusCode.Created || started.Body == Guid.Empty)
            {
                Interlocked.Increment(ref _startFailures);
                CountError("start", started.Status);
                return;
            }

            if (run.Steady)
            {
                StartMs.RecordTicks(started.ElapsedTicks);
            }

            run.Started(started.Body);
            Interlocked.Increment(ref _started);
            if (Interlocked.CompareExchange(ref run.LiveCounted, 1, 0) == 0)
            {
                Interlocked.Increment(ref _live);
            }

            string call = $"api/v1/calls/{run.CallId:D}";
            bool rang = await Within(run.Ringing.Task, RingWait);
            if (!rang && run.Plan != 2)
            {
                Interlocked.Increment(ref _ringMissing);
            }

            switch (run.Plan)
            {
                case 0:
                    await Task.Delay(Random.Shared.Next(1_000, 3_001), stop);
                    string accept = string.Create(CultureInfo.InvariantCulture, $"{{\"requestId\":\"{Yanki.Core.Ids.UuidV7.Shared.Next():D}\"}}");
                    HttpOutcome<Guid> accepted = await Write(run.Callee, call + "/accept", accept, Stopwatch.GetTimestamp(), stop);
                    if (accepted.Status != HttpStatusCode.OK)
                    {
                        Interlocked.Increment(ref _writeFailures);
                        CountError("accept", accepted.Status);
                    }
                    else if (run.Steady)
                    {
                        AcceptMs.RecordTicks(accepted.ElapsedTicks);
                    }

                    await Task.Delay(options.CallTalk, stop);
                    await HangUp(run, Random.Shared.Next(2) == 0 ? run.Caller : run.Callee, call + "/leave", "leave", stop);
                    break;
                case 1:
                    await Task.Delay(Random.Shared.Next(1_000, 3_001), stop);
                    await HangUp(run, run.Callee, call + "/decline", "decline", stop);
                    break;
                case 2:
                    long at = sent + Ticks.Of(TimeSpan.FromMilliseconds(Random.Shared.Next(2_000, 5_001)));
                    await LoadRunner.DelayUntilAsync(at, stop);
                    await HangUp(run, run.Caller, call + "/cancel", "cancel", stop);
                    break;
                default:
                    // Nobody answers: the server's ring pass ends the call at its deadline (ringSeconds, announced at Welcome).
                    break;
            }

            TimeSpan endWait = run.Plan == 3 ? TimeSpan.FromSeconds(30) + EndWait + EndWait : EndWait;
            bool ended = await Within(Task.WhenAll(run.Ended[CallerSide].Task, run.Ended[CalleeSide].Task), endWait);
            if (!ended)
            {
                Interlocked.Increment(ref _endMissing);
            }

            long endFrom = run.HangUpAt != 0 ? run.HangUpAt : Math.Min(Nonzero(run.EndedAt[CallerSide]), Nonzero(run.EndedAt[CalleeSide]));
            if (run.Steady && run.HangUpAt != 0)
            {
                foreach (long endedAt in run.EndedAt)
                {
                    if (endedAt != 0)
                    {
                        EndToEndHintMs.RecordTicks(endedAt - run.HangUpAt);
                    }
                }
            }

            bool carded = await Within(Task.WhenAll(run.Card[CallerSide].Task, run.Card[CalleeSide].Task), EndWait);
            if (!carded)
            {
                Interlocked.Increment(ref _cardMissing);
            }

            if (run.Steady && endFrom is > 0 and < long.MaxValue)
            {
                foreach (long cardAt in run.CardAt)
                {
                    if (cardAt != 0)
                    {
                        EndToCardMs.RecordTicks(cardAt - endFrom);
                    }
                }
            }

            int outcome = Volatile.Read(ref run.Outcome);
            if (outcome is > 0 and < 6)
            {
                Interlocked.Increment(ref _outcomes[outcome]);
            }

            if (ended && outcome != ExpectedOutcome[run.Plan])
            {
                Interlocked.Increment(ref _outcomeMismatch);
            }

            if (run.EndedBeforeHangUp != 0)
            {
                Interlocked.Increment(ref _endedByServer);
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _writeFailures);
            CountError("call", 0);
        }
        finally
        {
            Finish(run);
        }
    }

    private async Task HangUp(CallRun run, VirtualClient who, string path, string name, CancellationToken cancellationToken)
    {
        long at = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref run.HangUpAt, at);
        HttpOutcome<Guid> result = await Write(who, path, null, at, cancellationToken);
        if (result.Status != HttpStatusCode.OK)
        {
            Interlocked.Increment(ref _writeFailures);
            CountError(name, result.Status);
        }
        else if (run.Steady)
        {
            HangUpMs.RecordTicks(result.ElapsedTicks);
        }
    }

    private Task<HttpOutcome<Guid>> Write(VirtualClient who, string path, string? body, long startTicks, CancellationToken cancellationToken) =>
        context.HttpFor(who.Endpoint).CallWriteAsync(path, who.Token, body, startTicks, cancellationToken);

    private void CountError(string step, HttpStatusCode status) =>
        _errors.AddOrUpdate(step + ":" + ((int)status).ToString(CultureInfo.InvariantCulture), 1, static (_, n) => n + 1);

    private static long Nonzero(long ticks) => ticks == 0 ? long.MaxValue : ticks;

    private static async Task<bool> Within(Task task, TimeSpan limit)
    {
        try
        {
            await task.WaitAsync(limit);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// The judgement of the call load. Invalid: the call stream's starts that found an idle pair are not within the rate
    /// tolerance of the target (the generator could not apply the load). Failed checks (the product): a start that did not
    /// answer 201, a ring hint that did not reach the callee within 10 s, a write (accept, decline, cancel, leave) that did
    /// not answer 200, an end hint missing at either party, a card missing at either party, an outcome other than the
    /// plan's, an answered call the server ended before the load hung up (P48), a call still running at the end.
    /// </summary>
    public void Evaluate(double steadySeconds, Thresholds t, List<string> invalid, List<Check> checks)
    {
        double target = options.CallRate;
        double achieved = steadySeconds > 0 ? (_steadyScheduled - _steadyNoPair) / steadySeconds : 0;
        if (Math.Abs(achieved - target) > target * t.RateTolerance)
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture,
                $"calls: {achieved:F2} starts/s with an idle pair is not within {t.RateTolerance:P0} of {target:F2}/s ({_steadyNoPair} of {_steadyScheduled} steady starts found no idle pair among {_pairs.Length})"));
        }

        checks.Add(new Check("calls.startFailures", _startFailures, 0, _startFailures == 0));
        checks.Add(new Check("calls.ringMissing", _ringMissing, 0, _ringMissing == 0));
        checks.Add(new Check("calls.writeFailures", _writeFailures, 0, _writeFailures == 0));
        checks.Add(new Check("calls.endHintMissing", _endMissing, 0, _endMissing == 0));
        checks.Add(new Check("calls.cardMissing", _cardMissing, 0, _cardMissing == 0));
        checks.Add(new Check("calls.outcomeMismatch", _outcomeMismatch, 0, _outcomeMismatch == 0));
        checks.Add(new Check("calls.endedByServer", _endedByServer, 0, _endedByServer == 0));
        checks.Add(new Check("calls.unfinished", Unfinished, 0, Unfinished == 0));
    }

    public void Write(Utf8JsonWriter json, double steadySeconds)
    {
        json.WriteStartObject("calls");
        json.WriteNumber("targetRate", options.CallRate);
        json.WriteNumber("achievedRate", steadySeconds > 0 ? Math.Round((_steadyScheduled - _steadyNoPair) / steadySeconds, 3) : 0);
        json.WriteNumber("talkSeconds", options.CallTalk.TotalSeconds);
        json.WriteStartObject("shares");
        json.WriteNumber("declined", options.CallDeclineShare);
        json.WriteNumber("cancelled", options.CallCancelShare);
        json.WriteNumber("unanswered", options.CallMissShare);
        json.WriteEndObject();
        json.WriteNumber("pairs", _pairs.Length);
        json.WriteNumber("issued", _issued);
        json.WriteNumber("noIdlePair", _noPair);
        json.WriteNumber("started", _started);
        json.WriteStartObject("planned");
        for (int i = 0; i < PlanNames.Length; i++)
        {
            json.WriteNumber(PlanNames[i], _planned[i]);
        }

        json.WriteEndObject();
        json.WriteStartObject("outcomes");
        for (int i = 1; i < FrameCodec.CallOutcomes.Length; i++)
        {
            json.WriteNumber(FrameCodec.CallOutcomes[i].ToLowerInvariant(), _outcomes[i]);
        }

        json.WriteEndObject();
        json.WriteStartObject("liveInSteady");
        json.WriteNumber("samples", _liveSamples);
        json.WriteNumber("min", _liveSamples == 0 ? 0 : _liveMin);
        json.WriteNumber("average", _liveSamples == 0 ? 0 : Math.Round(_liveSum / (double)_liveSamples, 1));
        json.WriteNumber("max", _liveMax);
        json.WriteEndObject();
        WriteDist(json, "startMs", StartMs);
        WriteDist(json, "inviteToRingMs", InviteToRingMs);
        WriteDist(json, "acceptMs", AcceptMs);
        WriteDist(json, "hangUpMs", HangUpMs);
        WriteDist(json, "hangUpToEndHintMs", EndToEndHintMs);
        WriteDist(json, "endToCardMs", EndToCardMs);
        if (options.CallRingGaps)
        {
            WriteDist(json, "reannounceGapMs", RingGapMs);
            json.WriteNumber("reannounceGapsOver5s", _ringGapsOver5s);
            WriteDist(json, "lastRingToEndMs", LastRingToEndMs);
            json.WriteNumber("lastRingToEndOver8s", _lastRingToEndOver8s);
        }

        json.WriteNumber("cardsSeen", _cardsSeen);
        json.WriteNumber("hintsForAnotherCall", HintsForAnotherCall);
        json.WriteStartArray("hintsForAnotherCallFirst");
        foreach ((Guid runCall, Guid hintCall, int state, int outcome) in FirstHintsForAnotherCall)
        {
            json.WriteStartObject();
            json.WriteString("runCall", runCall);
            json.WriteString("hintCall", hintCall);
            json.WriteString("state", FrameCodec.CallStates[Math.Clamp(state, 0, FrameCodec.CallStates.Length - 1)]);
            json.WriteString("outcome", FrameCodec.CallOutcomes[Math.Clamp(outcome, 0, FrameCodec.CallOutcomes.Length - 1)]);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteNumber("startFailures", _startFailures);
        json.WriteNumber("ringMissing", _ringMissing);
        json.WriteNumber("writeFailures", _writeFailures);
        json.WriteNumber("endHintMissing", _endMissing);
        json.WriteNumber("cardMissing", _cardMissing);
        json.WriteNumber("outcomeMismatch", _outcomeMismatch);
        json.WriteNumber("endedByServer", _endedByServer);
        json.WriteNumber("unfinished", Unfinished);
        json.WriteStartObject("errors");
        foreach ((string key, long count) in _errors.OrderBy(static e => e.Key, StringComparer.Ordinal))
        {
            json.WriteNumber(key, count);
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>One console line of the call load.</summary>
    public string Line(double steadySeconds) => string.Create(CultureInfo.InvariantCulture,
        $"calls: {(steadySeconds > 0 ? (_steadyScheduled - _steadyNoPair) / steadySeconds : 0):F2}/s of {options.CallRate}/s, {_started} started, live {(_liveSamples == 0 ? 0 : _liveMin)}-{_liveMax} (avg {(_liveSamples == 0 ? 0 : _liveSum / (double)_liveSamples):F1}); invite to ring p50 {InviteToRingMs.PercentileMs(50):F1} / p99 {InviteToRingMs.PercentileMs(99):F1} / max {InviteToRingMs.MaxMs:F1} ms; failures: start {_startFailures}, ring {_ringMissing}, write {_writeFailures}, end {_endMissing}, card {_cardMissing}, outcome {_outcomeMismatch}, ended by server {_endedByServer}; hints for another call {HintsForAnotherCall}{string.Concat(FirstHintsForAnotherCall.Select(static h => string.Create(CultureInfo.InvariantCulture, $" (run {h.RunCall:D}, hint {h.HintCall:D})")))}{(options.CallRingGaps ? string.Create(CultureInfo.InvariantCulture, $"; ring gaps p50 {RingGapMs.PercentileMs(50):F0} / p95 {RingGapMs.PercentileMs(95):F0} / max {RingGapMs.MaxMs:F0} ms, {_ringGapsOver5s} over 5 s; last ring to end max {LastRingToEndMs.MaxMs:F0} ms, {_lastRingToEndOver8s} over 8 s") : string.Empty)}");

    private static void WriteDist(Utf8JsonWriter json, string name, Histogram histogram)
    {
        json.WriteStartObject(name);
        json.WriteNumber("count", histogram.Count);
        WriteMs(json, "p50", histogram.PercentileMs(50));
        WriteMs(json, "p95", histogram.PercentileMs(95));
        WriteMs(json, "p99", histogram.PercentileMs(99));
        WriteMs(json, "max", histogram.MaxMs);
        json.WriteEndObject();
    }

    private static void WriteMs(Utf8JsonWriter json, string name, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            json.WriteNull(name);
        }
        else
        {
            json.WriteNumber(name, Math.Round(value, 3));
        }
    }

    /// <summary>One call of the load.</summary>
    internal sealed class CallRun(Guid conversation, VirtualClient caller, VirtualClient callee, int plan, long intended, bool steady)
    {
        private readonly Lock _gate = new();
        private Guid _callId;

        public Guid Conversation { get; } = conversation;

        public VirtualClient Caller { get; } = caller;

        public VirtualClient Callee { get; } = callee;

        public int Plan { get; } = plan;

        public long Intended { get; } = intended;

        public bool Steady { get; } = steady;

        /// <summary>The run's call (<see cref="Guid.Empty"/> until the start's 201 or the call's first hint).</summary>
        public Guid CallId
        {
            get
            {
                lock (_gate)
                {
                    return _callId;
                }
            }
        }

        public long RingAt;

        public long LastRingAt;

        public long HangUpAt;

        public int Outcome;

        public int EndedBeforeHangUp;

        /// <summary>0 not yet live, 1 counted live, 2 no longer.</summary>
        public int LiveCounted;

        public readonly long[] EndedAt = new long[2];

        public readonly long[] CardAt = new long[2];

        public TaskCompletionSource Ringing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource[] Ended { get; } =
            [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];

        public TaskCompletionSource[] Card { get; } =
            [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];

        /// <summary>The start's 201 named the call: from now on only its frames are the run's.</summary>
        public void Started(Guid callId)
        {
            lock (_gate)
            {
                _callId = callId;
            }
        }

        /// <summary>
        /// Whether a hint about <paramref name="hintCall"/> in the run's conversation is the run's. A known call id must
        /// match. Before the 201 the ring hint can arrive first: a hint that is not an end then names the run's call; an
        /// end cannot be the run's own (no plan ends its call before it rang or the start answered), so it is another
        /// call's (the previous call of the DM, docs/m5-plan.md P70 b). A hint without a call id is taken.
        /// </summary>
        public bool Takes(Guid hintCall, bool ended)
        {
            if (hintCall == Guid.Empty)
            {
                return true;
            }

            lock (_gate)
            {
                if (_callId == Guid.Empty)
                {
                    if (ended)
                    {
                        return false;
                    }

                    _callId = hintCall;
                }

                return _callId == hintCall;
            }
        }
    }
}
