using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Yanki.Tools.Shared;

namespace Yanki.WsLoad;

/// <summary>
/// M5 (m5-measure-drill; docs/m5-plan.md exit line 4, P48, P57 d): <c>yanki-wsload drill</c>, the drill run's clients.
/// Each step is made once with fresh people (a DM pair of the seeded users, the caller on node 0 and the callee on node
/// 1), timed on the wire as a device sees it, and written with its bound: <c>a1</c> a client cut for ten seconds while it
/// rings sees the call on its return; <c>a2</c> the same when the call ended while it was away; <c>b1</c> an accept on one
/// device stops the ring on the person's other device; <c>b2</c> no device rings past the server's deadline by more than
/// two seconds; <c>c1</c> a lost departure (<c>participant_joined</c> posted by the driver, the participant never in LiveKit,
/// LiveKit sends no webhook) and <c>c2</c> a lost room end (the room deleted in LiveKit, no webhook) end the call;
/// <c>d1</c> the node that published the ring dies (the driver kills node 0) and the callee on node 1 rings again;
/// <c>d2</c> the mesh link is dropped (the test nodes' fault switch) before the call starts and the callee on the other
/// node rings anyway (<c>d2</c> the link stays down 20 s, <c>d3</c> it comes back at once); <c>d4</c> the callee rings, the
/// link drops and the caller cancels: how long the callee's device rings on. What the clients cannot do they ask of <c>yanki-cluster drill</c> through files in
/// <c>--control</c> (<see cref="Drill.AskAsync"/>). Exit 0 every step within its bound, 1 otherwise, 2 usage, 3 the drill
/// could not be set up.
/// </summary>
internal static class DrillRunner
{
    private const int Ringing = 1;
    private const int Ended = 3;
    private const int OwnRinging = 1;
    private static readonly TimeSpan RingWait = TimeSpan.FromSeconds(10);
    private static int _requests;

    public static async Task<int> RunAsync(string[] args, byte[] secret, TextWriter output, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            values[args[i]] = args[i + 1];
        }

        if (!values.TryGetValue("--endpoints", out string? endpointList) || !values.TryGetValue("--steps", out string? stepList)
            || !values.TryGetValue("--control", out string? control))
        {
            await output.WriteLineAsync("drill needs --endpoints <ws node 0>,<ws node 1> --steps <a1,a2,b1,b2,c1,c2,d1,d2,d3,d4> --control <folder> [--users 400] [--report <file>]");
            return 2;
        }

        Uri[] endpoints = [.. endpointList.Split(',').Select(static e => new Uri(e))];
        int users = values.TryGetValue("--users", out string? u) ? int.Parse(u, CultureInfo.InvariantCulture) : 400;
        string[] steps = stepList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        using var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 64 };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        ChatHttp[] http = [.. endpoints.Select(e => new ChatHttp(client, new UriBuilder(e) { Scheme = "http", Path = "/", Query = string.Empty }.Uri))];
        var context = new Drill(secret, endpoints, http, control, output);

        List<(long Caller, long Callee)> pairs;
        try
        {
            pairs = await PairsAsync(context, users, steps.Length, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            await output.WriteLineAsync("drill: could not find DM pairs: " + ex.Message);
            return 3;
        }

        var results = new List<StepResult>();
        for (int s = 0; s < steps.Length; s++)
        {
            (long caller, long callee) = pairs[s];
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"drill step {steps[s]}: users {caller} -> {callee}"));
            StepResult result;
            try
            {
                result = steps[s] switch
                {
                    "a1" => await CutWhileRingingAsync(context, caller, callee, endsWhileAway: false, cancellationToken),
                    "a2" => await CutWhileRingingAsync(context, caller, callee, endsWhileAway: true, cancellationToken),
                    "b1" => await AcceptStopsOtherDeviceAsync(context, caller, callee, cancellationToken),
                    "b2" => await RingEndsAtDeadlineAsync(context, caller, callee, cancellationToken),
                    "c1" => await LostWebhookAsync(context, caller, callee, roomEnd: false, cancellationToken),
                    "c2" => await LostWebhookAsync(context, caller, callee, roomEnd: true, cancellationToken),
                    "d1" => await PublisherDiesAsync(context, caller, callee, cancellationToken),
                    "d2" => await LinkDropsAsync(context, caller, callee, TimeSpan.FromSeconds(20), cancellationToken),
                    "d3" => await LinkDropsAsync(context, caller, callee, TimeSpan.Zero, cancellationToken),
                    "d4" => await CancelWhileLinkDownAsync(context, caller, callee, cancellationToken),
                    _ => new StepResult(steps[s], "unknown step", null, null, false),
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                result = new StepResult(steps[s], "the step failed: " + ex.GetType().Name + ": " + ex.Message, null, null, false);
            }

            results.Add(result);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"drill step {result.Step}: {(result.Within ? "within" : "OUTSIDE")} measured {result.MeasuredMs?.ToString("F0", CultureInfo.InvariantCulture) ?? "-"} ms, bound {result.BoundMs?.ToString("F0", CultureInfo.InvariantCulture) ?? "-"} ms; {result.What}"));
        }

        if (values.TryGetValue("--report", out string? report))
        {
            await using FileStream file = File.Create(report);
            await using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("format", "yanki-wsload-drill/1");
            json.WriteStartArray("steps");
            foreach (StepResult r in results)
            {
                json.WriteStartObject();
                json.WriteString("step", r.Step);
                json.WriteString("what", r.What);
                if (r.MeasuredMs is { } m)
                {
                    json.WriteNumber("measuredMs", Math.Round(m, 1));
                }

                if (r.BoundMs is { } b)
                {
                    json.WriteNumber("boundMs", b);
                }

                json.WriteBoolean("within", r.Within);
                json.WriteStartObject("details");
                foreach ((string key, string value) in r.Details)
                {
                    json.WriteString(key, value);
                }

                json.WriteEndObject();
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return results.All(static r => r.Within) ? 0 : 1;
    }

    // ---- the steps -------------------------------------------------------------------------------------------------

    /// <summary>(a) The callee's connection is cut for ten seconds while it rings; on its return it sees the call (or that it ended).</summary>
    private static async Task<StepResult> CutWhileRingingAsync(Drill d, long callerOrdinal, long calleeOrdinal, bool endsWhileAway, CancellationToken ct)
    {
        string step = endsWhileAway ? "a2" : "a1";
        await using DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient callee = await d.ConnectAsync("callee", calleeOrdinal, 0, node: 1, ct);
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        CallSeen? rang = await callee.WaitAsync(s => s.CallId == call && IsRinging(s), RingWait, ct);
        if (rang is null)
        {
            return new StepResult(step, "the callee never rang before the cut", null, null, false);
        }

        long cut = Stopwatch.GetTimestamp();
        callee.Cut();
        if (endsWhileAway)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            await caller.WriteAsync($"api/v1/calls/{call:D}/cancel", null, ct);
        }

        await LoadRunner.DelayUntilAsync(cut + Ticks.Of(TimeSpan.FromSeconds(10)), ct);
        long back = Stopwatch.GetTimestamp();
        await callee.ConnectAsync(ct);
        long welcome = callee.LastWelcome;
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cutSeconds"] = Ms(back - cut, 0, 1000),
            ["welcomeAfterReturnMs"] = Ms(welcome - back),
        };
        if (!endsWhileAway)
        {
            CallSeen? seen = await callee.WaitAsync(s => s.Ticks >= welcome && s.CallId == call && IsRinging(s), RingWait, ct);
            await caller.WriteAsync($"api/v1/calls/{call:D}/cancel", null, ct);
            if (seen is null)
            {
                return new StepResult(step, "the returning callee did not see the ringing call", null, null, false, details);
            }

            details["seenBy"] = seen.FromList ? "the calls read after Welcome" : "a ring hint";
            details["ringLeftMs"] = seen.RemainingMs.ToString(CultureInfo.InvariantCulture);
            details["seenAfterReturnMs"] = Ms(seen.Ticks - back);
            return new StepResult(step, "Welcome to the ringing call seen (rings on with time left)", ToMs(seen.Ticks - welcome), null, seen.RemainingMs > 0, details);
        }

        ListRead? read = await callee.WaitReadAsync(welcome, RingWait, ct);
        if (read is null)
        {
            return new StepResult(step, "the returning callee's calls read did not come", null, null, false, details);
        }

        bool gone = !read.Calls.Contains(call);
        details["listedAfterEnd"] = (!gone).ToString();
        details["seenAfterReturnMs"] = Ms(read.Ticks - back);
        return new StepResult(step, "Welcome to the calls read that no longer lists the call (ended: the client stops and closes it)", ToMs(read.Ticks - welcome), null, gone, details);
    }

    /// <summary>(b) An accept on one device stops the ring on the person's other device within a second.</summary>
    private static async Task<StepResult> AcceptStopsOtherDeviceAsync(Drill d, long callerOrdinal, long calleeOrdinal, CancellationToken ct)
    {
        await using DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient answering = await d.ConnectAsync("callee-d0", calleeOrdinal, 0, node: 1, ct);
        await using DrillClient other = await d.ConnectAsync("callee-d1", calleeOrdinal, 1, node: 0, ct);
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        CallSeen? r0 = await answering.WaitAsync(s => s.CallId == call && IsRinging(s), RingWait, ct);
        CallSeen? r1 = await other.WaitAsync(s => s.CallId == call && IsRinging(s), RingWait, ct);
        if (r0 is null || r1 is null)
        {
            return new StepResult("b1", "a device of the callee never rang", null, null, false);
        }

        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        Guid request = Yanki.Core.Ids.UuidV7.Shared.Next();
        long accepted = Stopwatch.GetTimestamp();
        HttpOutcome<Guid> accept = await answering.WriteAsync($"api/v1/calls/{call:D}/accept", $"{{\"requestId\":\"{request:D}\"}}", ct);
        CallSeen? stopped = await other.WaitAsync(
            s => s.Ticks > accepted && s.CallId == call && !s.FromList && (!IsRinging(s) || s.SeatRequest != Guid.Empty),
            TimeSpan.FromSeconds(5),
            ct);
        await caller.WriteAsync($"api/v1/calls/{call:D}/leave", null, ct);
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["acceptStatus"] = ((int)accept.Status).ToString(CultureInfo.InvariantCulture),
            ["acceptAnsweredMs"] = Ms(accept.ElapsedTicks),
            ["answeringDevice"] = "node 1",
            ["otherDevice"] = "node 0",
        };
        if (stopped is null)
        {
            return new StepResult("b1", "the other device did not stop ringing within 5 s", null, 1000, false, details);
        }

        details["otherOwnState"] = FrameCodec.CallParticipantStates[stopped.Own];
        details["seatRequestIsTheAccept"] = (stopped.SeatRequest == request).ToString();
        double ms = ToMs(stopped.Ticks - accepted);
        return new StepResult("b1", "accept sent to the other device's stopping hint", ms, 1000, accept.Status == HttpStatusCode.OK && ms <= 1000, details);
    }

    /// <summary>(b) No device rings more than two seconds past the deadline the server gave.</summary>
    private static async Task<StepResult> RingEndsAtDeadlineAsync(Drill d, long callerOrdinal, long calleeOrdinal, CancellationToken ct)
    {
        await using DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient d0 = await d.ConnectAsync("callee-d0", calleeOrdinal, 0, node: 1, ct);
        await using DrillClient d1 = await d.ConnectAsync("callee-d1", calleeOrdinal, 1, node: 0, ct);
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        DateTime? deadline = await caller.RingDeadlineAsync(call, ct);
        if (deadline is null)
        {
            return new StepResult("b2", "the call has no ring deadline", null, null, false);
        }

        TimeSpan wait = deadline.Value - DateTime.UtcNow + TimeSpan.FromSeconds(20);
        CallSeen? e0 = await d0.WaitAsync(s => s.CallId == call && !s.FromList && s.State == Ended, wait, ct);
        CallSeen? e1 = await d1.WaitAsync(s => s.CallId == call && !s.FromList && s.State == Ended, TimeSpan.FromSeconds(5), ct);
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        double worst = double.MinValue;
        foreach ((string name, DrillClient device, CallSeen? end) in new[] { ("d0 (node 1)", d0, e0), ("d1 (node 0)", d1, e1) })
        {
            List<CallSeen> rings = [.. device.Of(call).Where(static s => !s.FromList && IsRinging(s) && s.RemainingMs >= 0)];
            if (rings.Count == 0)
            {
                return new StepResult("b2", $"{name} never rang", null, 2000, false, details);
            }

            // Rule 4: the ring ends at the first hint's arrival plus its time left; a later hint may only bring it forward.
            double effective = rings.Min(s => (s.Utc.AddMilliseconds(s.RemainingMs) - deadline.Value).TotalMilliseconds);
            double latest = rings.Max(s => (s.Utc.AddMilliseconds(s.RemainingMs) - deadline.Value).TotalMilliseconds);
            worst = Math.Max(worst, effective);
            details[name + " ringHints"] = rings.Count.ToString(CultureInfo.InvariantCulture);
            details[name + " ringEndPastDeadlineMs"] = effective.ToString("F1", CultureInfo.InvariantCulture);
            details[name + " latestHintEndPastDeadlineMs"] = latest.ToString("F1", CultureInfo.InvariantCulture);
            details[name + " lastRingHintBeforeDeadlineMs"] = (deadline.Value - rings.Max(static s => s.Utc)).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
            details[name + " endHintPastDeadlineMs"] = end is null ? "none" : (end.Utc - deadline.Value).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
            details[name + " endOwnState"] = end is null ? "none" : FrameCodec.CallParticipantStates[end.Own];
        }

        return new StepResult("b2", "the device's own ring end (rule 4) past the server's ring deadline, worst device", worst, 2000, worst <= 2000 && e0 is not null && e1 is not null, details);
    }

    /// <summary>(c) A lost webhook does not leave the call hanging: a lost departure, or a lost room end.</summary>
    private static async Task<StepResult> LostWebhookAsync(Drill d, long callerOrdinal, long calleeOrdinal, bool roomEnd, CancellationToken ct)
    {
        string step = roomEnd ? "c2" : "c1";
        await using DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient callee = await d.ConnectAsync("callee", calleeOrdinal, 0, node: 1, ct);
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        if (await callee.WaitAsync(s => s.CallId == call && IsRinging(s), RingWait, ct) is null)
        {
            return new StepResult(step, "the callee never rang", null, null, false);
        }

        HttpOutcome<Guid> accept = await callee.WriteAsync($"api/v1/calls/{call:D}/accept", $"{{\"requestId\":\"{Yanki.Core.Ids.UuidV7.Shared.Next():D}\"}}", ct);
        if (accept.Status != HttpStatusCode.OK)
        {
            return new StepResult(step, "the accept failed", null, null, false);
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        DateTime from;
        if (!roomEnd)
        {
            // Both seats get a media session that LiveKit does not hold: from here both participants are gone, unannounced.
            string a = await d.AskAsync($"joined {call:D} {caller.UserId:D}", ct);
            string b = await d.AskAsync($"joined {call:D} {callee.UserId:D}", ct);
            from = Answered(b);
            details["joinedPosted"] = a.Split(' ')[^1] + "/" + b.Split(' ')[^1];

            // The route answers 200 once the event is queued: read the seats to see both hold the posted session.
            string seats = "none";
            for (int i = 0; i < 25 && !seats.EndsWith("posted 2", StringComparison.Ordinal); i++)
            {
                seats = (await d.AskAsync($"seats {call:D}", ct)).Split(' ', 3)[^1];
                await Task.Delay(200, ct);
            }

            details["seatsAfterPost"] = seats;
            if (!seats.EndsWith("posted 2", StringComparison.Ordinal))
            {
                return new StepResult(step, "the seats do not both hold the posted media session", null, 105_000, false, details);
            }
        }
        else
        {
            string deleted = await d.AskAsync($"delete-room {call:D}", ct);
            from = Answered(deleted);
            details["deleted"] = deleted.Split(' ', 4)[^1];
        }

        DateTime? remade = null;
        CallSeen? end = null;
        DateTime giveUp = from + TimeSpan.FromSeconds(200);
        while (DateTime.UtcNow < giveUp)
        {
            end = await caller.WaitAsync(s => s.CallId == call && !s.FromList && s.State == Ended, TimeSpan.FromSeconds(2), ct);
            if (end is not null)
            {
                break;
            }

            if (roomEnd && remade is null && (await d.AskAsync($"room {call:D}", ct)).Split(' ')[^1] is var sid && sid != "none")
            {
                remade = DateTime.UtcNow;
                details["roomMadeAgainAfterMs"] = (remade.Value - from).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
            }
        }

        if (end is null)
        {
            return new StepResult(step, "the call did not end within 200 s", null, 105_000, false, details);
        }

        CallSeen? calleeEnd = await callee.WaitAsync(s => s.CallId == call && !s.FromList && s.State == Ended, TimeSpan.FromSeconds(5), ct);
        details["outcome"] = FrameCodec.CallOutcomes[end.Outcome];
        details["calleeEndAfterMs"] = calleeEnd is null ? "none" : (calleeEnd.Utc - from).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
        details["roomAtEnd"] = (await d.AskAsync($"room {call:D}", ct)).Split(' ')[^1];
        double ms = (end.Utc - from).TotalMilliseconds;
        string what = roomEnd
            ? "room deleted in LiveKit (room_finished lost) to the caller's end hint"
            : "participants gone unannounced (participant_left lost) to the caller's end hint";
        return new StepResult(step, what, ms, 105_000, ms <= 105_000, details);
    }

    /// <summary>(d) The node that published the ring dies while it rings: the callee on the other node rings within ten seconds.</summary>
    private static async Task<StepResult> PublisherDiesAsync(Drill d, long callerOrdinal, long calleeOrdinal, CancellationToken ct)
    {
        DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient callee = await d.ConnectAsync("callee", calleeOrdinal, 0, node: 1, ct);
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        if (await callee.WaitAsync(s => s.CallId == call && IsRinging(s), RingWait, ct) is null)
        {
            return new StepResult("d1", "the callee never rang", null, null, false);
        }

        await Task.Delay(TimeSpan.FromMilliseconds(1500), ct);
        string killed = await d.AskAsync("kill 0", ct);
        // The driver's stamp just before TerminateProcess ("... killed at <utc>, exited ..."), else its answer's time.
        DateTime at = killed.Split(' ') is var words && Array.IndexOf(words, "at") is var i and > 0
            && DateTime.TryParse(words[i + 1].TrimEnd(','), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime stamped)
            ? stamped
            : Answered(killed);
        caller.Cut();
        CallSeen? again = await callee.WaitAsync(s => s.Utc > at && s.CallId == call && !s.FromList && IsRinging(s), TimeSpan.FromSeconds(15), ct);
        List<CallSeen> rings = [.. callee.Of(call).Where(static s => !s.FromList && IsRinging(s))];
        DateTime lastBefore = rings.Where(s => s.Utc <= at).Select(static s => s.Utc).DefaultIfEmpty(at).Max();
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["killed"] = killed.Split(' ', 4)[^1],
            ["lastRingBeforeKillMs"] = (at - lastBefore).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
        };
        await callee.WriteAsync($"api/v1/calls/{call:D}/decline", null, ct);
        await caller.DisposeAsync();
        if (again is null)
        {
            return new StepResult("d1", "the callee did not ring again within 15 s of the kill", null, 10_000, false, details);
        }

        details["gapAcrossKillMs"] = (again.Utc - lastBefore).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture);
        details["ringLeftMs"] = again.RemainingMs.ToString(CultureInfo.InvariantCulture);
        double ms = (again.Utc - at).TotalMilliseconds;
        return new StepResult("d1", "node 0 (publisher) killed to the callee's next ring hint on node 1", ms, 10_000, ms <= 10_000, details);
    }

    /// <summary>
    /// (d) The link between the nodes drops; a call starts on node 0: the callee on node 1 rings within ten seconds. The link
    /// stays down <paramref name="hold"/> from the start (<c>d2</c>: 20 s, a lasting partition) or is let back at once after
    /// the start (<c>d3</c>: a drop the link recovers from by itself, the dialler's own wait).
    /// </summary>
    private static async Task<StepResult> LinkDropsAsync(Drill d, long callerOrdinal, long calleeOrdinal, TimeSpan hold, CancellationToken ct)
    {
        string step = hold > TimeSpan.Zero ? "d2" : "d3";
        await using DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient callee = await d.ConnectAsync("callee", calleeOrdinal, 0, node: 1, ct);
        string partition = Path.Combine(d.Control, "partition");
        await File.WriteAllTextAsync(partition, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ct);
        long held = Stopwatch.GetTimestamp();
        while (Directory.GetFiles(d.Control, "partitioned-*").Length < 2)
        {
            if (Stopwatch.GetElapsedTime(held) > TimeSpan.FromSeconds(10))
            {
                File.Delete(partition);
                return new StepResult(step, "the nodes did not take the partition (is the run started with --mesh-faults?)", null, 10_000, false);
            }

            await Task.Delay(50, ct);
        }

        // The markers mean both nodes hold the partition and their links are gone; the wait keeps the earlier runs' timing.
        await Task.Delay(TimeSpan.FromSeconds(3), ct);
        long start = Stopwatch.GetTimestamp();
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        if (hold == TimeSpan.Zero)
        {
            File.Delete(partition);
        }

        // Wait for the first ring as long as the link is held down (at least 15 s), so a late ring is timed too.
        TimeSpan ringWait = hold > TimeSpan.FromSeconds(15) ? hold : TimeSpan.FromSeconds(15);
        CallSeen? rang = await callee.WaitAsync(s => s.Ticks > start && s.CallId == call && IsRinging(s), ringWait, ct);
        await LoadRunner.DelayUntilAsync(start + Ticks.Of(hold), ct);
        File.Delete(partition);
        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["partitionHeldAfterStartSeconds"] = hold.TotalSeconds.ToString(CultureInfo.InvariantCulture) };
        if (rang is not null)
        {
            details["seenBy"] = rang.FromList ? "a calls read (after ResyncRequired or Welcome)" : "a ring hint";
            details["ringLeftMs"] = rang.RemainingMs.ToString(CultureInfo.InvariantCulture);
        }

        List<CallSeen> rings = [.. callee.Of(call).Where(static s => !s.FromList && IsRinging(s))];
        details["ringHintsWithinHold"] = rings.Count(s => s.Ticks < start + Ticks.Of(hold)).ToString(CultureInfo.InvariantCulture);
        details["largestGapMs"] = rings.Count < 2 ? "-" : rings.Zip(rings.Skip(1)).Max(static p => (p.Second.Utc - p.First.Utc).TotalMilliseconds).ToString("F0", CultureInfo.InvariantCulture);
        await caller.WriteAsync($"api/v1/calls/{call:D}/cancel", null, ct);
        CallSeen? end = await callee.WaitAsync(s => s.CallId == call && !s.FromList && s.State == Ended, TimeSpan.FromSeconds(20), ct);
        details["endAfterCancelSeen"] = (end is not null).ToString();
        details["cardAfterStartMs"] = callee.CardAfter(d.DmOf(callerOrdinal, calleeOrdinal), start) is { } card ? Ms(card - start, 0) : "none";
        if (rang is null)
        {
            return new StepResult(step, string.Create(CultureInfo.InvariantCulture, $"the callee did not ring within {ringWait.TotalSeconds:F0} s of the start with the link down"), null, 10_000, false, details);
        }

        double ms = ToMs(rang.Ticks - start);
        return new StepResult(step, "call start on node 0 (link down) to the callee's first ring on node 1", ms, 10_000, ms <= 10_000, details);
    }

    /// <summary>
    /// (d) The callee rings, then the link between the nodes drops and the caller (node 0) cancels: the end cannot cross the
    /// link, so the callee's device on node 1 rings on until its own ring end (rule 4) or until an end reaches it.
    /// </summary>
    private static async Task<StepResult> CancelWhileLinkDownAsync(Drill d, long callerOrdinal, long calleeOrdinal, CancellationToken ct)
    {
        await using DrillClient caller = await d.ConnectAsync("caller", callerOrdinal, 0, node: 0, ct);
        await using DrillClient callee = await d.ConnectAsync("callee", calleeOrdinal, 0, node: 1, ct);
        Guid call = await StartAsync(caller, d.DmOf(callerOrdinal, calleeOrdinal), ct);
        if (await callee.WaitAsync(s => s.CallId == call && IsRinging(s), RingWait, ct) is null)
        {
            return new StepResult("d4", "the callee never rang", null, null, false);
        }

        string partition = Path.Combine(d.Control, "partition");
        await File.WriteAllTextAsync(partition, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture), ct);
        long held = Stopwatch.GetTimestamp();
        while (Directory.GetFiles(d.Control, "partitioned-*").Length < 2)
        {
            if (Stopwatch.GetElapsedTime(held) > TimeSpan.FromSeconds(10))
            {
                File.Delete(partition);
                return new StepResult("d4", "the nodes did not take the partition (is the run started with --mesh-faults?)", null, null, false);
            }

            await Task.Delay(50, ct);
        }

        DateTime cancelled = DateTime.UtcNow;
        long cancelTicks = Stopwatch.GetTimestamp();
        HttpOutcome<Guid> cancel = await caller.WriteAsync($"api/v1/calls/{call:D}/cancel", null, ct);
        List<CallSeen> before = [.. callee.Of(call).Where(static s => !s.FromList && IsRinging(s) && s.RemainingMs >= 0)];
        DateTime ringEnd = before.Min(static s => s.Utc.AddMilliseconds(s.RemainingMs));
        CallSeen? end = await callee.WaitAsync(s => s.Ticks > cancelTicks && s.CallId == call && s.State == Ended, ringEnd - DateTime.UtcNow + TimeSpan.FromSeconds(3), ct);
        File.Delete(partition);
        long healed = Stopwatch.GetTimestamp();
        CallSeen? afterHeal = end ?? await callee.WaitAsync(s => s.Ticks > cancelTicks && s.CallId == call && s.State == Ended, TimeSpan.FromSeconds(10), ct);
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        DateTime stopped = end is not null && end.Utc < ringEnd ? end.Utc : ringEnd;
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cancelStatus"] = ((int)cancel.Status).ToString(CultureInfo.InvariantCulture),
            ["ringLeftAtCancelMs"] = (ringEnd - cancelled).TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
            ["stoppedBy"] = end is not null && end.Utc < ringEnd ? "an end reaching the device" : "the device's own ring end (rule 4)",
            ["ringHintsAfterCancel"] = callee.Of(call).Count(s => !s.FromList && s.Ticks > cancelTicks && IsRinging(s)).ToString(CultureInfo.InvariantCulture),
            ["endAfterLinkBack"] = afterHeal is null ? "none" : afterHeal.FromList ? "by a calls read" : "by a hint",
            ["cardAfterLinkBackMs"] = callee.CardAfter(d.DmOf(callerOrdinal, calleeOrdinal), cancelTicks) is { } card ? Ms(card - healed, 0) : "none",
        };
        return new StepResult("d4", "cancel (link down) to the moment the callee's device stops ringing", (stopped - cancelled).TotalMilliseconds, null, cancel.Status == HttpStatusCode.OK, details);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static bool IsRinging(CallSeen s) => s.Own == OwnRinging && s.State is Ringing or 2;

    private static async Task<Guid> StartAsync(DrillClient caller, Guid dm, CancellationToken ct)
    {
        string body = $"{{\"requestId\":\"{Yanki.Core.Ids.UuidV7.Shared.Next():D}\",\"mode\":\"ring\"}}";
        HttpOutcome<Guid> started = await caller.WriteAsync($"api/v1/conversations/{dm:D}/calls", body, ct);
        return started.Status == HttpStatusCode.Created && started.Body != Guid.Empty
            ? started.Body
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"the start answered {(int)started.Status}"));
    }

    /// <summary>Pairs for the steps: DMs whose two members are among the first <paramref name="users"/> seeded users, each person used once.</summary>
    private static async Task<List<(long, long)>> PairsAsync(Drill d, int users, int needed, CancellationToken ct)
    {
        var firstMember = new Dictionary<Guid, long>();
        var used = new HashSet<long>();
        var pairs = new List<(long, long)>();
        for (long ordinal = 0; ordinal < users && pairs.Count < needed; ordinal++)
        {
            if (used.Contains(ordinal))
            {
                continue;
            }

            HttpOutcome<List<SyncRow>> sync = await d.Http[0].SyncAsync(LoadSessionTokens.DeriveToken(d.Secret, ordinal), Stopwatch.GetTimestamp(), ct);
            if (!sync.Ok)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"/sync of user {ordinal} answered {(int)sync.Status}"));
            }

            foreach (SyncRow row in sync.Body!.Where(static r => r.Type == "dm"))
            {
                if (firstMember.TryGetValue(row.Id, out long other) && !used.Contains(other) && !used.Contains(ordinal))
                {
                    pairs.Add((other, ordinal));
                    d.Dms[(other, ordinal)] = row.Id;
                    used.Add(other);
                    used.Add(ordinal);
                    break;
                }

                firstMember.TryAdd(row.Id, ordinal);
            }
        }

        return pairs.Count >= needed
            ? pairs
            : throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{pairs.Count} DM pairs among the first {users} users; {needed} needed"));
    }

    private static DateTime Answered(string answer) =>
        answer.Split(' ') is [_, var utc, ..] && DateTime.TryParse(utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime at)
            ? at
            : DateTime.UtcNow;

    private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static string Ms(long ticks, int decimals = 1, double divide = 1) =>
        (ToMs(ticks) / divide).ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>One step's result: what was timed, the time, its bound (null where the line names none), and whether it is within.</summary>
    private sealed record StepResult(string Step, string What, double? MeasuredMs, double? BoundMs, bool Within, Dictionary<string, string>? DetailMap = null)
    {
        public Dictionary<string, string> Details { get; } = DetailMap ?? [];
    }

    /// <summary>What every step shares: the secret, the nodes, the DMs found, the control folder.</summary>
    private sealed class Drill(byte[] secret, Uri[] endpoints, ChatHttp[] http, string control, TextWriter output)
    {
        public byte[] Secret { get; } = secret;

        public ChatHttp[] Http { get; } = http;

        public string Control { get; } = control;

        public Dictionary<(long, long), Guid> Dms { get; } = [];

        public Guid DmOf(long a, long b) => Dms.TryGetValue((a, b), out Guid id) ? id : Dms[(b, a)];

        public async Task<DrillClient> ConnectAsync(string label, long ordinal, int device, int node, CancellationToken ct)
        {
            string token = device == 0 ? LoadSessionTokens.DeriveToken(Secret, ordinal) : LoadSessionTokens.DeriveToken(Secret, ordinal, device);
            var client = new DrillClient(label, ordinal, device, token, endpoints[node], Http[node]);
            await client.ConnectAsync(ct);
            return client;
        }

        /// <summary>Asks the driver (<c>yanki-cluster drill</c>) for <paramref name="request"/> and waits for its answer (30 s).</summary>
        public async Task<string> AskAsync(string request, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref _requests);
            string name = Path.Combine(Control, n.ToString("D4", CultureInfo.InvariantCulture));
            await File.WriteAllTextAsync(name + ".tmp", request, ct);
            File.Move(name + ".tmp", name + ".req");
            long asked = Stopwatch.GetTimestamp();
            while (!File.Exists(name + ".done"))
            {
                if (Stopwatch.GetElapsedTime(asked) > TimeSpan.FromSeconds(30))
                {
                    throw new TimeoutException("the driver did not answer " + request);
                }

                await Task.Delay(20, ct);
            }

            string answer = await File.ReadAllTextAsync(name + ".done", ct);
            await output.WriteLineAsync($"  asked {request}: {answer}");
            return answer.StartsWith("ok ", StringComparison.Ordinal) ? answer : throw new InvalidOperationException(answer);
        }
    }
}
