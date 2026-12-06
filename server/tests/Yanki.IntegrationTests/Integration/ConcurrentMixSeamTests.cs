using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using Yanki.Core.Diagnostics;
using Yanki.IntegrationTests.Data;
using Yanki.Protocol.V1;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Integration;

/// <summary>
/// Exit criterion §1.3 item 2, the server half, with every kind of write (docs/m3-plan.md P22 item 2): 100 actors spread
/// over three real nodes send, edit their own messages, delete and add and remove reactions on one conversation at the
/// same time, among requests the server must refuse. <c>seq</c> and <c>rev</c> stay gapless and monotonic per
/// conversation, a refused request takes neither, and every node's watcher sees what docs/protocol.md promises.
/// </summary>
public sealed class ConcurrentMixSeamTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int Actors = 100;

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(180);

    /// <summary>How long a watcher waits for its next live event of the mix before it asks <c>/changes</c>.</summary>
    private static readonly TimeSpan LiveQuiet = TimeSpan.FromSeconds(10);

    /// <summary>The kinds whose overlap in time the test measures.</summary>
    private enum Kind
    {
        Send = 0,
        Edit = 1,
        Delete = 2,
        Reaction = 3,
    }

    /// <summary>
    /// One actor's twelve requests in the mix. The schedule is rotated by the actor's index, so at any moment the actors
    /// are at different steps; no step depends on another step of the mix (its targets were made in the set-up).
    /// </summary>
    private enum Step
    {
        Send1,
        EditOwn1,
        AddThumbsUp,
        DeleteOwn,
        Send2,
        RemoveParty,
        EditOwn2,
        AddGrin,
        Send3,
        RefusedEditOfOthers,
        RefusedSecondDelete,
        RefusedReactionOnDeleted,
    }

    [RequiresSqlServerFact]
    public async Task Hundred_actors_mixing_sends_edits_deletes_and_reactions_leave_seq_and_rev_gapless()
    {
        using var cts = new CancellationTokenSource(Deadline);
        CancellationToken ct = cts.Token;

        // m4-files-integration D: a ResyncRequired under load failed this test once (2026-12-05, a whole-suite run) and the
        // frame does not say why; the nodes' counter does (one closed reason per send path). Recorded so the next failure
        // names its cause, this test's three nodes apart from any other node in the process; the assertion is unchanged.
        // Whether the failure can be made deterministic stays open until a failure has named its reason.
        using var resyncs = new ResyncReasonRecorder();
        Guid[] users = await fixture.CreateUsersAsync(Actors + 3, "mix-", ct);
        Guid[] observers = users[Actors..];

        await using SeamCluster cluster = await SeamCluster.StartAsync(fixture.ConnectionString, 3);
        resyncs.Own(Enumerable.Range(0, cluster.Count).Select(i => (object)cluster[i].Services.GetRequiredService<IMeterFactory>()));
        string ownerToken = await cluster.IssueTokenAsync(users[0], ct);
        Guid conversation = await cluster.CreateGroupAsync(0, ownerToken, users[1..], ct);
        string conversationId = conversation.ToString("D");

        var watcherTokens = new string[3];
        var watcherClients = new RealtimeTestClient[3];
        var actorClients = new RealtimeTestClient[Actors];
        var watchers = new List<FramePump>();
        var actors = new List<FramePump>();
        try
        {
            for (int node = 0; node < 3; node++)
            {
                watcherTokens[node] = await cluster.IssueTokenAsync(observers[node], ct);
                watcherClients[node] = await cluster.ConnectAsync(node, watcherTokens[node], ct);
            }

            actorClients[0] = await cluster.ConnectAsync(0, ownerToken, ct);
            for (int i = 1; i < Actors; i++)
            {
                actorClients[i] = await cluster.ConnectAsync(i % 3, await cluster.IssueTokenAsync(users[i], ct), ct);
            }

            // The links are up (a message crossed live to every node) before anything is written.
            long probes = await WarmUpAsync(actorClients[0], conversation, watcherClients, ct);
            watchers.AddRange(watcherClients.Select(c => new FramePump(c)));
            actors.AddRange(actorClients.Select(c => new FramePump(c)));

            // Set-up, not counted: every actor's message to edit (S), to delete (T), and one already deleted (D); then
            // every actor's party reaction on S of the actor two places on, which the mix removes.
            var editable = new string[Actors];
            var deletable = new string[Actors];
            var deleted = new string[Actors];
            var deletedRevs = new long[Actors];
            var seqOf = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            await Task.WhenAll(actors.Select((actor, i) => Task.Run(
                async () =>
                {
                    async Task<string> SendSetUpAsync(string body)
                    {
                        Ack ack = AckOf(await actor.RequestAsync(Send(conversationId, body), ct));
                        seqOf[ack.Id] = ack.Seq;
                        return ack.Id;
                    }

                    editable[i] = await SendSetUpAsync($"s-{i}");
                    deletable[i] = await SendSetUpAsync($"t-{i}");
                    deleted[i] = await SendSetUpAsync($"d-{i}");
                    deletedRevs[i] = AckOf(await actor.RequestAsync(Delete(conversationId, deleted[i]), ct)).Rev;
                },
                ct)));
            await Task.WhenAll(actors.Select((actor, i) => Task.Run(
                async () => AckOf(await actor.RequestAsync(React(conversationId, editable[(i + 2) % Actors], "🎉", add: true), ct)),
                ct)));
            (long baseSeq, long baseRev) = await CountersAsync(conversation, ct);
            Assert.Equal(probes + (3 * Actors), baseSeq);
            Assert.Equal(2 * Actors, baseRev);

            (Kind, ClientFrame, string? Target) Request(Step step, int i) => step switch
            {
                Step.Send1 or Step.Send2 or Step.Send3 => (Kind.Send, Send(conversationId, "mix"), null),
                Step.EditOwn1 => (Kind.Edit, Edit(conversationId, editable[i], $"s-{i}-edit-1"), editable[i]),
                Step.EditOwn2 => (Kind.Edit, Edit(conversationId, editable[i], $"s-{i}-edit-2"), editable[i]),
                Step.DeleteOwn => (Kind.Delete, Delete(conversationId, deletable[i]), deletable[i]),
                Step.AddThumbsUp => (Kind.Reaction, React(conversationId, editable[(i + 1) % Actors], "👍", add: true), editable[(i + 1) % Actors]),
                Step.RemoveParty => (Kind.Reaction, React(conversationId, editable[(i + 2) % Actors], "🎉", add: false), editable[(i + 2) % Actors]),
                Step.AddGrin => (Kind.Reaction, React(conversationId, editable[(i + 3) % Actors], "😀", add: true), editable[(i + 3) % Actors]),
                Step.RefusedEditOfOthers => (Kind.Edit, Edit(conversationId, editable[(i + 1) % Actors], $"not-{i}"), editable[(i + 1) % Actors]),
                Step.RefusedSecondDelete => (Kind.Delete, Delete(conversationId, deleted[i]), deleted[i]),
                Step.RefusedReactionOnDeleted => (Kind.Reaction, React(conversationId, deleted[(i + 1) % Actors], "👍", add: true), deleted[(i + 1) % Actors]),
                _ => throw new ArgumentOutOfRangeException(nameof(step)),
            };

            // The mix. Every actor waits at the gate, then runs its schedule from its own rotation.
            var ackedSeqs = new ConcurrentBag<long>();
            var ackedRevs = new ConcurrentBag<long>();
            var ackedRevsOf = new ConcurrentDictionary<string, ConcurrentBag<long>>(StringComparer.Ordinal);
            var lastEditBody = new string[Actors];
            var refusals = new ConcurrentBag<string>();
            var inFlight = new int[4];
            int mostKindsAtOnce = 0;
            Step[] schedule = Enum.GetValues<Step>();
            using var gate = new SemaphoreSlim(0, Actors);
            Task[] mixing = [.. actors.Select((actor, i) => Task.Run(
                async () =>
                {
                    await gate.WaitAsync(ct);
                    for (int k = 0; k < schedule.Length; k++)
                    {
                        Step step = schedule[(i + k) % schedule.Length];
                        (Kind kind, ClientFrame frame, string? target) = Request(step, i);
                        bool counted = step is not (Step.RefusedEditOfOthers or Step.RefusedSecondDelete or Step.RefusedReactionOnDeleted);
                        if (counted)
                        {
                            Interlocked.Increment(ref inFlight[(int)kind]);
                            int kinds = 0;
                            for (int j = 0; j < inFlight.Length; j++)
                            {
                                kinds += Volatile.Read(ref inFlight[j]) > 0 ? 1 : 0;
                            }

                            InterlockedMax(ref mostKindsAtOnce, kinds);
                        }

                        ServerFrame answer;
                        try
                        {
                            answer = await actor.RequestAsync(frame, ct);
                        }
                        finally
                        {
                            if (counted)
                            {
                                Interlocked.Decrement(ref inFlight[(int)kind]);
                            }
                        }

                        string label = string.Create(CultureInfo.InvariantCulture, $"actor {i} {step}");
                        switch (step)
                        {
                            case Step.Send1 or Step.Send2 or Step.Send3:
                                ackedSeqs.Add(AckOf(answer, label).Seq);
                                break;
                            case Step.RefusedEditOfOthers:
                                refusals.Add(ErrorOf(answer, ErrorCode.Forbidden, label));
                                break;
                            case Step.RefusedReactionOnDeleted:
                                refusals.Add(ErrorOf(answer, ErrorCode.NotFound, label));
                                break;
                            case Step.RefusedSecondDelete:
                                // Already deleted: the current rev, no new one (docs/protocol.md "Silme (M3)").
                                Assert.Equal(deletedRevs[i], AckOf(answer, label).Rev);
                                refusals.Add(label);
                                break;
                            default:
                                long rev = AckOf(answer, label).Rev;
                                Assert.True(rev > 0, label);
                                ackedRevs.Add(rev);
                                ackedRevsOf.GetOrAdd(target!, _ => []).Add(rev);
                                if (kind == Kind.Edit)
                                {
                                    // An actor's own edits run one after the other, so the later one's body is the one kept.
                                    lastEditBody[i] = frame.EditMessage.Body;
                                }

                                break;
                        }
                    }
                },
                ct))];
            gate.Release(Actors);
            await Task.WhenAll(mixing);

            // 3 sends and 6 changes per actor; the 3 refusals per actor take nothing.
            long[] expectedSeqs = [.. Enumerable.Range(1, 3 * Actors).Select(n => baseSeq + n)];
            long[] expectedRevs = [.. Enumerable.Range(1, 6 * Actors).Select(n => baseRev + n)];
            Assert.Equal(expectedSeqs, ackedSeqs.Order());
            Assert.Equal(expectedRevs, ackedRevs.Order());
            Assert.Equal(3 * Actors, refusals.Count);
            Assert.Equal((expectedSeqs[^1], expectedRevs[^1]), await CountersAsync(conversation, ct));

            // The four kinds were in flight together, not one kind after another.
            Assert.Equal(4, mostKindsAtOnce);

            // Every message: the stored rev is the highest acked for it (a change that collided with another on the same
            // message was neither overwritten nor left the row behind a later ack, so /changes and resync see it), the
            // body is its owner's later edit, and the reactions are exactly the ones added and not removed.
            Dictionary<long, (long Rev, string? Body, bool Deleted)> stored = await MessagesAsync(conversation, ct);
            ILookup<long, (string Emoji, Guid User)> reactions = await ReactionsAsync(conversation, ct);
            for (int i = 0; i < Actors; i++)
            {
                string label = string.Create(CultureInfo.InvariantCulture, $"actor {i}");
                (long rev, string? body, bool isDeleted) = stored[seqOf[editable[i]]];
                Assert.Equal(5, ackedRevsOf[editable[i]].Count);
                Assert.Equal(ackedRevsOf[editable[i]].Max(), rev);
                Assert.False(isDeleted, label);
                Assert.Equal(lastEditBody[i], body);
                (string, Guid)[] expectedReactions =
                [
                    ("👍", users[(i + Actors - 1) % Actors]),
                    ("😀", users[(i + Actors - 3) % Actors]),
                ];
                Assert.Equal(
                    expectedReactions.Order(),
                    reactions[seqOf[editable[i]]].Order());

                (rev, _, isDeleted) = stored[seqOf[deletable[i]]];
                Assert.True(isDeleted, label);
                Assert.Equal(ackedRevsOf[deletable[i]].Single(), rev);
                Assert.Empty(reactions[seqOf[deletable[i]]]);

                // Refused: the already deleted message keeps its rev and takes no reaction.
                (rev, _, isDeleted) = stored[seqOf[deleted[i]]];
                Assert.True(isDeleted, label);
                Assert.Equal(deletedRevs[i], rev);
                Assert.Empty(reactions[seqOf[deleted[i]]]);
            }

            // Every node: the appended messages in seq order (the sequencer, T2), and every change once at least, in any
            // order (MessageChanged does not pass the sequencer, docs/protocol.md "Abonelik ve teslim"). Nothing else:
            // a refused request made no event, neither with a new rev (the sets above) nor with its current one: the watcher
            // has read every frame since before the set-up, so a change at or below the baseline seen twice is a stray
            // re-broadcast (WatchAsync). Blind spot: a stray whose original set-up event this node never got (a mesh drop
            // loses live changes by design, docs/m3-plan.md §1.2) is indistinguishable from that original. A rev that did not
            // come live is asked of /changes, as a client does after such a drop (CatchUpAsync).
            var messageOfRev = new Dictionary<long, string>();
            foreach ((string message, ConcurrentBag<long> revs) in ackedRevsOf)
            {
                foreach (long rev in revs)
                {
                    messageOfRev.Add(rev, message);
                }
            }

            for (int node = 0; node < watchers.Count; node++)
            {
                (List<long> appended, HashSet<long> live) = await WatchLiveAsync(watchers[node], conversationId, baseSeq, baseRev, expectedSeqs.Length, expectedRevs, resyncs.Describe, ct);
                Assert.Equal(expectedSeqs, appended);
                var missing = new HashSet<long>(expectedRevs);
                missing.ExceptWith(live);
                HashSet<long> caughtUp = missing.Count == 0
                    ? []
                    : await CatchUpAsync(cluster, node, watcherTokens[node], conversationId, missing, messageOfRev, ct);
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"watcher on node {node}: {live.Count} revs live, {caughtUp.Count} through /changes{(caughtUp.Count == 0 ? string.Empty : $" ({string.Join(", ", caughtUp.Order())})")}"));
                Assert.Equal(expectedRevs, live.Concat(caughtUp).Order());
            }
        }
        finally
        {
            foreach (FramePump pump in watchers.Concat(actors))
            {
                await pump.DisposeAsync();
            }

            foreach (RealtimeTestClient? client in watcherClients.Skip(watchers.Count).Concat(actorClients.Skip(actors.Count)))
            {
                if (client is not null)
                {
                    await client.DisposeAsync();
                }
            }
        }
    }

    /// <summary>
    /// The reasons (tag <c>reason</c>) of every <c>ResyncRequired</c> counted in this test process while it lives, kept
    /// apart by the meter's scope: a host's meters are made by its own <see cref="IMeterFactory"/>, so a measurement whose
    /// meter came from one of this test's nodes' factories is this test's; every other one is another test's node
    /// running at the same time, reported separately.
    /// </summary>
    private sealed class ResyncReasonRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(object? Scope, string Reason)> _reasons = new();
        private volatile object[] _own = [];

        public ResyncReasonRecorder()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == YankiInstruments.Meters.Realtime && instrument.Name == YankiInstruments.Delivery.ResyncRequired)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            {
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == YankiInstruments.Tags.Reason)
                    {
                        _reasons.Enqueue((instrument.Meter.Scope, tag.Value as string ?? "?"));
                    }
                }
            });
            _listener.Start();
        }

        /// <summary>The meter factories of this test's nodes.</summary>
        public void Own(IEnumerable<object> meterFactories) => _own = [.. meterFactories];

        public string Describe()
        {
            object[] own = _own;
            (object? Scope, string Reason)[] all = [.. _reasons];
            string Group(IEnumerable<string> reasons)
            {
                string text = string.Join(", ", reasons.GroupBy(static r => r).Select(static g => $"{g.Key} x{g.Count()}"));
                return text.Length == 0 ? "none" : text;
            }

            bool IsOwn((object? Scope, string Reason) r) => r.Scope is not null && own.Any(o => ReferenceEquals(o, r.Scope));
            return $"this test's nodes: {Group(all.Where(IsOwn).Select(static r => r.Reason))}; " +
                $"other nodes in the process: {Group(all.Where(r => !IsOwn(r)).Select(static r => r.Reason))}";
        }

        public void Dispose() => _listener.Dispose();
    }

    private static ClientFrame Send(string conversationId, string body) => new()
    {
        SendMessage = new SendMessage { ConversationId = conversationId, ClientMsgId = Guid.NewGuid().ToString("D"), Body = body },
    };

    private static ClientFrame Edit(string conversationId, string messageId, string body) => new()
    {
        EditMessage = new EditMessage { ConversationId = conversationId, MessageId = messageId, Body = body },
    };

    private static ClientFrame Delete(string conversationId, string messageId) => new()
    {
        DeleteMessage = new DeleteMessage { ConversationId = conversationId, MessageId = messageId },
    };

    private static ClientFrame React(string conversationId, string messageId, string emoji, bool add) => add
        ? new ClientFrame { AddReaction = new AddReaction { ConversationId = conversationId, MessageId = messageId, Emoji = emoji } }
        : new ClientFrame { RemoveReaction = new RemoveReaction { ConversationId = conversationId, MessageId = messageId, Emoji = emoji } };

    private static Ack AckOf(ServerFrame answer, string label = "set-up")
    {
        Assert.True(answer.BodyCase == ServerFrame.BodyOneofCase.Ack, $"{label}: {answer}");
        return answer.Ack;
    }

    private static string ErrorOf(ServerFrame answer, ErrorCode code, string label)
    {
        Assert.True(answer.BodyCase == ServerFrame.BodyOneofCase.Error && answer.Error.Code == code, $"{label}: {answer}");
        return label;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen = Volatile.Read(ref target);
        while (value > seen)
        {
            int previous = Interlocked.CompareExchange(ref target, value, seen);
            if (previous == seen)
            {
                return;
            }

            seen = previous;
        }
    }

    /// <summary>
    /// Reads a watcher until it has every expected seq and rev above the baseline, or until it has read nothing of them
    /// for <see cref="LiveQuiet"/>: the appended seqs in arrival order and the set of revs received live. A
    /// <c>ResyncRequired</c> fails the test, and so does a change at or below the baseline seen twice: the watcher's pump
    /// has read every frame since before the set-up, so the second one is a stray re-broadcast.
    /// </summary>
    private static async Task<(List<long> Appended, HashSet<long> Live)> WatchLiveAsync(
        FramePump watcher,
        string conversationId,
        long baseSeq,
        long baseRev,
        int appendCount,
        long[] expectedRevs,
        Func<string> resyncReasons,
        CancellationToken ct)
    {
        var appended = new List<long>(appendCount);
        var live = new HashSet<long>();
        var missing = new HashSet<long>(expectedRevs);
        var setUpChanges = new HashSet<long>();

        void Take(ServerFrame frame)
        {
            Assert.True(frame.BodyCase != ServerFrame.BodyOneofCase.ResyncRequired, $"ResyncRequired at {DateTime.UtcNow:O} (ResyncRequired the nodes counted: {resyncReasons()}): {frame}");
            if (frame.BodyCase == ServerFrame.BodyOneofCase.MessageAppended
                && frame.MessageAppended.Message.ConversationId == conversationId
                && frame.MessageAppended.Message.Seq > baseSeq)
            {
                appended.Add(frame.MessageAppended.Message.Seq);
            }
            else if (frame.BodyCase == ServerFrame.BodyOneofCase.MessageChanged
                && frame.MessageChanged.Message.ConversationId == conversationId)
            {
                long rev = frame.MessageChanged.Message.Rev;
                if (rev <= baseRev)
                {
                    Assert.True(setUpChanges.Add(rev), $"a set-up change seen twice: {frame}");
                }
                else
                {
                    live.Add(rev);
                    missing.Remove(rev);
                }
            }
        }

        while (appended.Count < appendCount || missing.Count > 0)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quiet.CancelAfter(LiveQuiet);
            ServerFrame frame;
            try
            {
                frame = await watcher.NextAsync(quiet.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Nothing more is coming live; a client asks /changes for what it lacks (the caller).
                break;
            }

            Take(frame);
        }

        // Whatever else the server had queued for this watcher up to now (a stray event would be here).
        foreach (ServerFrame frame in await DrainAsync(watcher, ct))
        {
            Take(frame);
        }

        return (appended, live);
    }

    /// <summary>
    /// What a client does for the revs it did not receive live (docs/protocol.md: a live change lost after a mesh drop is
    /// caught up through <c>/changes</c>, not re-sent): asks the watcher's node for the changes after its last complete rev,
    /// every page. A missing rev counts as caught up when its message comes back at that rev or a later one (the endpoint
    /// returns a message once, at its current state); otherwise the test fails naming the rev.
    /// </summary>
    private static async Task<HashSet<long>> CatchUpAsync(
        SeamCluster cluster,
        int node,
        string token,
        string conversationId,
        HashSet<long> missing,
        Dictionary<long, string> messageOfRev,
        CancellationToken ct)
    {
        long since = missing.Min() - 1;
        var current = new Dictionary<Guid, long>();
        using HttpClient http = cluster.Http(node, token);
        while (true)
        {
            var path = new Uri(
                string.Create(CultureInfo.InvariantCulture, $"/api/v1/conversations/{conversationId}/changes?sinceRev={since}"),
                UriKind.Relative);
            using HttpResponseMessage response = await http.GetAsync(path, ct);
            string text = await response.Content.ReadAsStringAsync(ct);
            Assert.True(response.IsSuccessStatusCode, $"node {node} /changes since {since}: {(int)response.StatusCode} {text}");
            using JsonDocument body = JsonDocument.Parse(text);
            foreach (JsonElement message in body.RootElement.GetProperty("changes").EnumerateArray())
            {
                long rev = message.TryGetProperty("rev", out JsonElement r) ? long.Parse(r.GetString()!, CultureInfo.InvariantCulture) : 0;
                current[message.GetProperty("id").GetGuid()] = rev;
            }

            since = long.Parse(body.RootElement.GetProperty("rangeToRev").GetString()!, CultureInfo.InvariantCulture);
            if (!body.RootElement.GetProperty("hasMore").GetBoolean())
            {
                break;
            }
        }

        var caughtUp = new HashSet<long>();
        foreach (long rev in missing.Order())
        {
            Guid message = Guid.Parse(messageOfRev[rev]);
            Assert.True(
                current.TryGetValue(message, out long now) && now >= rev,
                string.Create(CultureInfo.InvariantCulture, $"node {node}: rev {rev} (message {message:D}) came neither live nor through /changes"));
            caughtUp.Add(rev);
        }

        return caughtUp;
    }

    /// <summary>A Ping barrier on a pumped connection: every frame queued before its Pong.</summary>
    private static async Task<ServerFrame[]> DrainAsync(FramePump watcher, CancellationToken ct)
    {
        var ping = new ClientFrame { Ping = new Ping { Ts = Random.Shared.NextInt64(1, long.MaxValue) } };
        long ts = ping.Ping.Ts;
        await watcher.SendAsync(ping, ct);
        var before = new List<ServerFrame>();
        while (true)
        {
            ServerFrame frame = await watcher.NextAsync(ct);
            if (frame.BodyCase == ServerFrame.BodyOneofCase.Pong && frame.Pong.Ts == ts)
            {
                return [.. before];
            }

            before.Add(frame);
        }
    }

    private async Task<Dictionary<long, (long Rev, string? Body, bool Deleted)>> MessagesAsync(Guid conversation, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            "SELECT seq, ISNULL(rev, 0), body, CASE WHEN deleted_at IS NULL THEN 0 ELSE 1 END FROM messages WHERE conversation_id = @c;",
            connection);
        command.Parameters.AddWithValue("@c", conversation);
        var rows = new Dictionary<long, (long, string?, bool)>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(reader.GetInt64(0), (reader.GetInt64(1), await reader.IsDBNullAsync(2, ct) ? null : reader.GetString(2), reader.GetInt32(3) == 1));
        }

        return rows;
    }

    private async Task<ILookup<long, (string Emoji, Guid User)>> ReactionsAsync(Guid conversation, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            "SELECT m.seq, r.emoji, r.user_id FROM reactions AS r JOIN messages AS m ON m.id = r.message_id WHERE m.conversation_id = @c;",
            connection);
        command.Parameters.AddWithValue("@c", conversation);
        var rows = new List<(long Seq, string Emoji, Guid User)>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetGuid(2)));
        }

        return rows.ToLookup(r => r.Seq, r => (r.Emoji, r.User));
    }

    private async Task<(long Seq, long Rev)> CountersAsync(Guid conversation, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT last_seq, last_rev FROM conversations WHERE id = @c;", connection);
        command.Parameters.AddWithValue("@c", conversation);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>
    /// Sends probes from <paramref name="sender"/> until one reaches every receiver on the live path (the mesh links are
    /// up); drains each receiver up to that probe and returns its seq.
    /// </summary>
    private static async Task<long> WarmUpAsync(RealtimeTestClient sender, Guid conversation, IReadOnlyList<RealtimeTestClient> receivers, CancellationToken ct)
    {
        while (true)
        {
            Ack probe = await SeamCluster.SendAsync(sender, conversation, "probe", ct);
            bool live = true;
            foreach (RealtimeTestClient receiver in receivers)
            {
                MessageAppended appended;
                do
                {
                    appended = await SeamCluster.NextAppendedAsync(receiver, conversation, ct);
                }
                while (appended.Message.Seq < probe.Seq);

                live &= appended.Path == DeliveryPath.Unspecified;
            }

            if (live)
            {
                return probe.Seq;
            }

            await Task.Delay(200, ct);
        }
    }
}
