using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// The server runner of the golden flows (docs/protocol.md "Koşucular"): applies the seed, sets the limits,
/// runs the steps in order against an <see cref="IFlowHost"/> and closes the open connections at the end.
/// The same runner drives the realtime-only host (v1 flows) and the SQL-backed composition root
/// (<see cref="ServerFlowHost"/>, M2 flows, seeded by <see cref="SqlFlowSeeder"/>).
/// </summary>
internal sealed class FlowRunner
{
    private readonly FlowFixture _fixture;
    private readonly IFlowHost _host;
    private readonly Dictionary<string, Actor> _actors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _bindings = new(StringComparer.Ordinal);
    private FlowWorld _world = new();

    private FlowRunner(FlowFixture fixture, IFlowHost host)
    {
        _fixture = fixture;
        _host = host;
    }

    /// <summary>Runs <paramref name="fixture"/> on a host built for it by <paramref name="createHost"/>.</summary>
    public static async Task RunAsync(FlowFixture fixture, Func<FlowFixture, Task<IFlowHost>> createHost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(createHost);
        if (FlowServerSupport.WhyNotRun(fixture) is { } reason)
        {
            throw new InvalidOperationException($"{fixture.Name}: the server runner does not run this flow ({reason}).");
        }

        await using IFlowHost host = await createHost(fixture);
        var runner = new FlowRunner(fixture, host);
        try
        {
            runner._world = await host.PrepareAsync(fixture, cancellationToken);
            runner._world.Seed = fixture.Seed;
            int index = 0;
            foreach (FlowStep step in fixture.Steps)
            {
                try
                {
                    await runner.RunStepAsync(step, cancellationToken);
                }
                catch (Exception ex) when (ex is not FlowFailedException)
                {
                    throw new FlowFailedException($"{fixture.Name}: steps[{index}] ({step.Dir} {step.Actor ?? step.Action}): {ex.Message}", ex);
                }

                index++;
            }
        }
        finally
        {
            await runner.CloseAllAsync();
        }
    }

    private async Task RunStepAsync(FlowStep step, CancellationToken cancellationToken)
    {
        switch (step.Dir)
        {
            case "c2s":
                Actor sender = await OpenAsync(step.Actor!, cancellationToken);
                JsonElement json = FlowMatcher.Resolve(step.Json!.Value, _world, _bindings);
                await sender.Client!.SendTextAsync(json.GetRawText(), cancellationToken);
                break;

            case "s2c":
                await ExpectAsync(step, cancellationToken);
                break;

            case "barrier":
                Actor actor = Require(step.Actor!);
                long ts = Random.Shared.NextInt64(1, long.MaxValue);
                await actor.Client!.SendTextAsync("{\"ping\":{\"ts\":\"" + ts.ToString(CultureInfo.InvariantCulture) + "\"}}", cancellationToken);
                ServerFrame pong = await NextFrameAsync(actor, cancellationToken);
                Assert.True(
                    pong.BodyCase == ServerFrame.BodyOneofCase.Pong && pong.Pong.Ts == ts,
                    $"barrier: expected the Pong of the barrier but got {FrameCodec.ToJson(pong)}");

                // A paused replay runs detached: the barrier also waits until it stands at its pause point, so what
                // the fixture does next happens after the reads before that point (resume_live_gate_after_bound).
                await _host.Pauses.WaitAtPausePointAsync(UserOf(step.Actor!), TimeSpan.FromSeconds(10), cancellationToken);
                break;

            case "drop":
                Actor dropped = Require(step.Actor!);
                dropped.Client!.Socket.Abort();
                await dropped.Client.DisposeAsync();
                dropped.Client = null;
                break;

            case "http":
                await HttpAsync(step, cancellationToken);
                break;

            case "server-action":
                await ServerActionAsync(step, cancellationToken);
                break;

            case "client-action" or "client-expect":
                // Client runner only ("M3 ekleri"); a queued c2s is an ordinary c2s here.
                break;

            default:
                throw new InvalidOperationException($"Unknown step direction '{step.Dir}'.");
        }
    }

    private async Task ExpectAsync(FlowStep step, CancellationToken cancellationToken)
    {
        Actor actor = Require(step.Actor!);
        JsonElement raw = step.Raw;
        if (raw.TryGetProperty("close", out JsonElement close))
        {
            ServerMessage message = await ReceiveAsync(actor, cancellationToken);
            Assert.True(message.IsClose, $"expected a close but received {(message.Frame is null ? "nothing" : FrameCodec.ToJson(message.Frame))}");
            Assert.Equal(close.GetProperty("code").GetInt32(), (int)message.CloseStatus!.Value);
            await actor.Client!.DisposeAsync();
            actor.Client = null;
            return;
        }

        if (raw.TryGetProperty("json", out JsonElement single))
        {
            await MatchNextAsync(actor, FlowMatcher.Resolve(single, _world, _bindings), cancellationToken);
            return;
        }

        if (raw.TryGetProperty("unordered", out JsonElement unordered))
        {
            List<JsonElement> expected = [.. unordered.EnumerateArray().Select(e => FlowMatcher.Resolve(e, _world, _bindings))];
            var actual = new List<JsonElement>(expected.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                actual.Add(ToJson(await NextFrameAsync(actor, cancellationToken)));
            }

            Assert.True(FlowMatcher.TryMatchUnordered(expected, actual, _bindings, out string failure), failure);
            return;
        }

        JsonElement messages = raw.GetProperty("messages");
        foreach (JsonElement expectation in MessageExpectations(messages))
        {
            await MatchNextAsync(actor, expectation, cancellationToken);
        }
    }

    /// <summary>The frames of a <c>messages</c> step: the seeded messages fromSeq..toSeq, seq ascending.</summary>
    private IEnumerable<JsonElement> MessageExpectations(JsonElement messages)
    {
        string conversation = messages.GetProperty("conversation").GetString()!;
        FlowSeedConversation seed = _fixture.Seed.Conversations.Single(c => c.Name == conversation);
        string kind = messages.TryGetProperty("event", out JsonElement e) ? e.GetString()! : "messageAppended";
        string? path = messages.TryGetProperty("path", out JsonElement p) ? p.GetString() : null;
        List<FlowSeedMessages> batches = [.. seed.Messages.SelectMany(batch => Enumerable.Repeat(batch, batch.Count))];
        for (long seq = messages.GetProperty("fromSeq").GetInt64(); seq <= messages.GetProperty("toSeq").GetInt64(); seq++)
        {
            string seqText = seq.ToString(CultureInfo.InvariantCulture);
            FlowSeedMessages batch = batches[(int)seq - 1];
            FlowSeedEdit? edit = seed.Edits.LastOrDefault(e => e.Seq == seq);
            var message = new Dictionary<string, object?>
            {
                ["id"] = _world.Messages[(conversation, seq)].ToString("D"),
                ["conversationId"] = _world.Conversations[conversation].ToString("D"),
                ["seq"] = seqText,
                ["senderId"] = _world.Users[batch.Sender].ToString("D"),
                ["body"] = seed.Deleted.Contains(seq) ? FlowMatcher.Absent : edit?.Body ?? $"seed {seqText}",
            };

            // "M3 ekleri": a seeded reply also carries its root's id.
            if (batch.Parent is { } parent)
            {
                message["parentId"] = _world.Messages[(conversation, parent)].ToString("D");
            }
            var body = new Dictionary<string, object?> { ["message"] = message };
            if (path is not null)
            {
                body["path"] = path;
            }

            yield return JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["id"] = FlowMatcher.Present, [kind] = body });
        }
    }

    private async Task MatchNextAsync(Actor actor, JsonElement expected, CancellationToken cancellationToken)
    {
        JsonElement actual = ToJson(await NextFrameAsync(actor, cancellationToken));
        Assert.True(FlowMatcher.TryMatch(expected, actual, _bindings, out string failure), $"{failure}; frame: {actual.GetRawText()}");
    }

    private async Task HttpAsync(FlowStep step, CancellationToken cancellationToken)
    {
        JsonElement request = step.Raw.GetProperty("request");
        JsonElement response = step.Raw.GetProperty("response");
        using HttpClient client = _host.CreateHttpClient();
        string path = FlowMatcher.ResolveString(request.GetProperty("path").GetString()!, _world, _bindings);
        using var message = new HttpRequestMessage(new HttpMethod(request.GetProperty("method").GetString()!), new Uri(path, UriKind.Relative));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _world.Tokens[step.Actor!]);
        if (request.TryGetProperty("json", out JsonElement body))
        {
            message.Content = new StringContent(FlowMatcher.Resolve(body, _world, _bindings).GetRawText(), Encoding.UTF8, "application/json");
        }

        // M4 ("M4 ekleri"): a text body sent as its UTF-8 bytes, with the step's content-type (octet-stream by default),
        // and the step's other request headers.
        string? contentType = null;
        if (request.TryGetProperty("headers", out JsonElement requestHeaders))
        {
            foreach (JsonProperty header in requestHeaders.EnumerateObject())
            {
                string value = FlowMatcher.ResolveString(header.Value.GetString()!, _world, _bindings);
                if (header.Name == "content-type")
                {
                    contentType = value;
                }
                else
                {
                    message.Headers.TryAddWithoutValidation(header.Name, value);
                }
            }
        }

        if (request.TryGetProperty("body", out JsonElement textBody))
        {
            message.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(FlowMatcher.ResolveString(textBody.GetProperty("text").GetString()!, _world, _bindings)));
            message.Content.Headers.TryAddWithoutValidation("Content-Type", contentType ?? "application/octet-stream");
        }

        using HttpResponseMessage reply = await client.SendAsync(message, cancellationToken);
        string text = await reply.Content.ReadAsStringAsync(cancellationToken);
        if (response.TryGetProperty("text", out JsonElement expectedText))
        {
            Assert.True(string.Equals(expectedText.GetString(), text, StringComparison.Ordinal), $"expected the body \"{expectedText.GetString()}\" but got \"{text}\"");
        }
        Assert.True(response.GetProperty("status").GetInt32() == (int)reply.StatusCode, $"expected HTTP {response.GetProperty("status").GetInt32()} but got {(int)reply.StatusCode}: {text}");

        if (response.TryGetProperty("json", out JsonElement expectedJson))
        {
            using JsonDocument actual = JsonDocument.Parse(text);
            Assert.True(FlowMatcher.TryMatch(FlowMatcher.Resolve(expectedJson, _world, _bindings), actual.RootElement, _bindings, out string failure), $"{failure}; body: {text}");
        }

        if (response.TryGetProperty("headers", out JsonElement headers))
        {
            // The values as the server wrote them: the parsed view re-serializes some (Cache-Control's directives in its
            // own order), and a flow pins the bytes the protocol writes.
            var actualHeaders = reply.Headers.NonValidated.Concat(reply.Content.Headers.NonValidated)
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(", ", h.Value), StringComparer.Ordinal);
            JsonElement actual = JsonSerializer.SerializeToElement(actualHeaders);
            Assert.True(FlowMatcher.TryMatch(FlowMatcher.Resolve(headers, _world, _bindings), actual, _bindings, out string failure), failure);
        }
    }

    private async Task ServerActionAsync(FlowStep step, CancellationToken cancellationToken)
    {
        switch (step.Action)
        {
            case "drain":
                await _host.DrainAsync(cancellationToken);
                break;
            case "revoke-session":
                Actor actor = Require(step.Actor!);
                await _host.RevokeSessionAsync(actor.ConnectionId ?? throw new InvalidOperationException("The actor has no Welcome yet."), cancellationToken);
                break;
            case "pause-replay":
                _host.Pauses.Arm(UserOf(step.Actor!), afterBound: false);
                break;
            case "pause-replay-after-bound":
                _host.Pauses.Arm(UserOf(step.Actor!), afterBound: true);
                break;
            case "resume-replay":
                _host.Pauses.Resume(UserOf(step.Actor!));
                break;
            case "unavailable-next":
                _host.Faults.ArmUnavailable(UserOf(step.Actor!));
                break;
            case "lose-next-live":
                // One node per host: the actor's node is the host.
                _host.Faults.ArmLoseNextLive();
                break;
            case "index-sync":
                await _host.IndexSyncAsync(cancellationToken);
                break;
            case "scan-settle":
                await _host.ScanSettleAsync(step.Raw.TryGetProperty("verdict", out JsonElement verdict) ? verdict.GetString()! : "clean", cancellationToken);
                break;
            case "file-policy":
                await _host.SetUnscannedDownloadAllowedAsync(step.Raw.GetProperty("unscannedDownloadAllowed").GetBoolean(), cancellationToken);
                break;
            case "ring-expire":
                await _host.RingExpireAsync(step.Raw.TryGetProperty("call", out JsonElement expiring) ? CallOf(expiring) : null, cancellationToken);
                break;
            case "media-event":
                await _host.MediaEventAsync(
                    step.Raw.GetProperty("event").GetString()!,
                    CallOf(step.Raw.GetProperty("call")),
                    step.Raw.TryGetProperty("user", out JsonElement user) ? _world.Users[user.GetString()!] : null,
                    cancellationToken);
                break;
            default:
                throw new InvalidOperationException($"Unknown server action '{step.Action}'.");
        }
    }

    private Guid UserOf(string actor) => _world.Users[_fixture.Actors[actor] ?? actor];

    /// <summary>M5: the call a server action names (a <c>{{ref:…}}</c> bound by an earlier step's answer).</summary>
    private Guid CallOf(JsonElement call) =>
        Guid.TryParse(FlowMatcher.ResolveString(call.GetString()!, _world, _bindings), out Guid id)
            ? id
            : throw new InvalidOperationException("The action's \"call\" does not resolve to a call id.");

    private async Task<Actor> OpenAsync(string name, CancellationToken cancellationToken)
    {
        if (!_actors.TryGetValue(name, out Actor? actor))
        {
            _actors[name] = actor = new Actor();
        }

        actor.Client ??= await _host.ConnectAsync(cancellationToken);
        return actor;
    }

    private Actor Require(string name) =>
        _actors.TryGetValue(name, out Actor? actor) && actor.Client is not null
            ? actor
            : throw new InvalidOperationException($"Actor '{name}' has no open connection.");

    private static async Task<ServerFrame> NextFrameAsync(Actor actor, CancellationToken cancellationToken)
    {
        ServerMessage message = await ReceiveAsync(actor, cancellationToken);
        ServerFrame frame = message.Frame ?? throw new InvalidOperationException(
            $"expected a frame but the server closed with {(int?)message.CloseStatus} ({message.CloseDescription})");
        if (frame.BodyCase == ServerFrame.BodyOneofCase.Welcome && Guid.TryParse(frame.Welcome.SessionId, out Guid connectionId))
        {
            actor.ConnectionId = connectionId;
        }

        return frame;
    }

    /// <summary>
    /// The actor's next message, or a failure naming the wait: the test server's WebSocket does not end a receive when its
    /// token is cancelled, so a frame that never comes would hold the run instead of failing the flow.
    /// </summary>
    private static async Task<ServerMessage> ReceiveAsync(Actor actor, CancellationToken cancellationToken)
    {
        try
        {
            return await actor.Client!.ReceiveAsync(cancellationToken).WaitAsync(FrameWait, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"no frame within {FrameWait.TotalSeconds} s");
        }
    }

    private static readonly TimeSpan FrameWait = TimeSpan.FromSeconds(15);

    private static JsonElement ToJson(ServerFrame frame)
    {
        using JsonDocument document = JsonDocument.Parse(FrameCodec.ToJson(frame));
        return document.RootElement.Clone();
    }

    private async Task CloseAllAsync()
    {
        foreach (Actor actor in _actors.Values)
        {
            if (actor.Client is { } client)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await client.CloseAsync(timeout.Token);
                }
                catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or OperationCanceledException or InvalidOperationException
                    or IOException or ObjectDisposedException)
                {
                    // The server closed it already.
                }

                await client.DisposeAsync();
            }
        }
    }

    private sealed class Actor
    {
        public RealtimeTestClient? Client { get; set; }

        /// <summary><c>Welcome.sessionId</c> of the current connection (the server's connection id).</summary>
        public Guid? ConnectionId { get; set; }
    }
}

/// <summary>
/// Which flows a server runner runs (docs/protocol.md "M3 ekleri"): a client-only flow (<c>serverReplay: false</c>)
/// never; a flow above the feature level the server under test supports waits for the package that turns it on.
/// </summary>
internal static class FlowServerSupport
{
    /// <summary>
    /// The highest <c>featureLevel</c> the server runner runs: M5 since m5-contracts (as M4's contract raised it to 4 before
    /// m4-level4), so a wave-1 package's level-5 flow ran on the server runner the day it arrived; the build's own level
    /// since m5-level5. The level gates the announcement only (P19 b), so the host announces each flow's own level
    /// (<see cref="AnnouncedLevel"/>) and a frozen
    /// flow stays byte-identical when <c>NodeFeatureLevel.Current</c> moves: an M3 flow meets a node that announces 3, an
    /// M4 flow 4, an M5 flow 5.
    /// </summary>
    public const int SupportedFeatureLevel = FlowFixture.M5FeatureLevel;

    public const string ClientOnlyReason = "client-only flow (serverReplay: false): no server runner runs it";

    public const string AboveSupportedLevelReason = "featureLevel above 5: the server runner runs up to 5";

    /// <summary>
    /// The level the host announces for <paramref name="fixture"/>: the flow's own level when it names one (an M3 flow
    /// sees <c>featureLevel: 3</c>, an M4 flow 4), the node's default for a flow without one (M2 and v1 flows, which depend
    /// on no announced level: none expects <c>featureLevel</c> or an exact <c>Welcome</c>).
    /// </summary>
    public static int AnnouncedLevel(FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        return fixture.FeatureLevel > FlowFixture.DefaultFeatureLevel ? fixture.FeatureLevel : Yanki.Core.Hosting.NodeFeatureLevel.Current;
    }

    /// <summary>Why a server runner does not run <paramref name="fixture"/>, or null when it runs it.</summary>
    public static string? WhyNotRun(FlowFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        return !fixture.ServerReplay ? ClientOnlyReason
            : fixture.FeatureLevel > SupportedFeatureLevel ? AboveSupportedLevelReason
            : null;
    }
}

/// <summary>A flow did not run as written; the message names the flow and the step.</summary>
internal sealed class FlowFailedException(string message, Exception inner) : Exception(message, inner);
