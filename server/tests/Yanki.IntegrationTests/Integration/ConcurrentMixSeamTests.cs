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

    /// <summary>
    /// How long a watcher that has every append waits for its next live frame before it asks <c>/changes</c> for the
    /// changes it lacks (a client's hole timer; the protocol's is 1 s). It decides only where a change is read from, never
    /// whether the test passes.
    /// </summary>
    private static readonly TimeSpan LiveQuiet = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many times an actor sends a request again after <c>UNAVAILABLE</c> or a lost answer (FramePump.RequestAsync)
    /// before the answer fails the test. A statement
    /// that cannot finish within its time is answered UNAVAILABLE (a slow SQL Server: on a CI runner the conversation's row
    /// lock was waited on for seconds), and a client sends the same request again, a send with the same
    /// <c>clientMsgId</c> (docs/protocol.md "Outbox kuralları", "İşlem kuyruğu (T14)" rule 5). Bounded: five retries take
    /// about 31 s of pauses (37 s at most with the jitter), inside the test's deadline.
    /// </summary>
    private const int MaxRetries = 5;

    /// <summary>
    /// The pause before retry <c>n</c> (0-based): the client core's outbox backoff (<c>RETRY_BACKOFF</c> in
    /// clients/packages/core/src/outbox/outbox.ts, docs/client-core.md "M2'den kalan kurallar": 1 s, ×2, at most 30 s,
    /// ±20 % jitter).
    /// </summary>
    private static TimeSpan RetryPause(int n)
    {
        double ms = Math.Min(1000 * Math.Pow(2, n), 30_000);
        return TimeSpan.FromMilliseconds(ms * (1 + (0.2 * ((2 * Random.Shared.NextDouble()) - 1))));
    }

    /// <summary>A change of the mix as its actor got it acked: the ack's rev is the change's own only when not retried.</summary>
    private sealed record Change(string Target, Kind Kind, long Rev, bool Retried, string Label);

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

        // The resync reasons the nodes count (one closed reason per send path), this test's three nodes apart from any other
        // node in the process: a failure names why a watcher was told to resync. Under a busy machine a watcher's outbound
        // queue can overflow (queue_overflow, the documented behaviour); the watcher then catches up as a client does
        // (Watch), with the same exactly-once assertions.
        using var resyncs = new ResyncReasonRecorder();
        var retries = new ClientRetries();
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
                        (ServerFrame answer, string label, _) = await retries.RequestAsync(actor, Send(conversationId, body), $"set-up actor {i} send {body}", null, ct);
                        Ack ack = AckOf(answer, label);
                        seqOf[ack.Id] = ack.Seq;
                        return ack.Id;
                    }

                    editable[i] = await SendSetUpAsync($"s-{i}");
                    deletable[i] = await SendSetUpAsync($"t-{i}");
                    deleted[i] = await SendSetUpAsync($"d-{i}");
                    (ServerFrame deleteAnswer, string deleteLabel, _) = await retries.RequestAsync(actor, Delete(conversationId, deleted[i]), $"set-up actor {i} delete", null, ct);
                    deletedRevs[i] = AckOf(deleteAnswer, deleteLabel).Rev;
                },
                ct)));
            await Task.WhenAll(actors.Select((actor, i) => Task.Run(
                async () =>
                {
                    (ServerFrame answer, string label, _) = await retries.RequestAsync(actor, React(conversationId, editable[(i + 2) % Actors], "🎉", add: true), $"set-up actor {i} reaction", null, ct);
                    return AckOf(answer, label);
                },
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
            var changes = new ConcurrentBag<Change>();
            var lastEditBody = new string[Actors];
            var refusals = new ConcurrentBag<string>();
            var inFlight = new int[4];
            int mostKindsAtOnce = 0;
            Step[] schedule = Enum.GetValues<Step>();
            void InFlight(Kind kind, int delta)
            {
                Interlocked.Add(ref inFlight[(int)kind], delta);
                if (delta > 0)
                {
                    int kinds = 0;
                    for (int j = 0; j < inFlight.Length; j++)
                    {
                        kinds += Volatile.Read(ref inFlight[j]) > 0 ? 1 : 0;
                    }

                    InterlockedMax(ref mostKindsAtOnce, kinds);
                }
            }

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

                        // Each attempt is in flight while it waits for its answer; a pause before a retry is not.
                        Action<int>? attempt = counted ? delta => InFlight(kind, delta) : null;
                        (ServerFrame answer, string label, int retried) = await retries.RequestAsync(actor, frame, string.Create(CultureInfo.InvariantCulture, $"actor {i} {step}"), attempt, ct);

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
                                changes.Add(new Change(target!, kind, rev, retried > 0, label));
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

            // 3 sends and 6 changes per actor; the 3 refusals per actor take nothing. A send retried with its clientMsgId is
            // answered with its stored seq (docs/protocol.md "Gönderim" step 4), so every send's ack names its own seq; one
            // applied twice by a retry (under a new clientMsgId) takes a seq no ack names, and the set and the counter differ.
            long[] expectedSeqs = [.. Enumerable.Range(1, 3 * Actors).Select(n => baseSeq + n)];
            long[] expectedRevs = [.. Enumerable.Range(1, 6 * Actors).Select(n => baseRev + n)];
            Assert.Equal(expectedSeqs, ackedSeqs.Order());
            Assert.Equal(3 * Actors, refusals.Count);
            Assert.Equal((expectedSeqs[^1], expectedRevs[^1]), await CountersAsync(conversation, ct));

            // The four kinds were in flight together, not one kind after another.
            Assert.Equal(4, mostKindsAtOnce);

            // Revs. A change acked at its first attempt was applied by that attempt and its ack names its own rev. A change
            // acked after a retry may have been stored by an attempt whose answer was lost: the retry is then answered with
            // the message's current rev (docs/protocol.md "Düzenleme" step 7, "Reaksiyon" step 5, "Silme (M3)"), which can
            // be another actor's later change on the same message. So only first-attempt acks are taken as a change's rev:
            // they are distinct, and the counter is exactly 6 per actor above the baseline (a change applied twice takes a
            // seventh). Every other rev of the range is owned by a retried change of its kind on its message, as SQL holds
            // it: an edit's or a delete's rev has its message_changes row, a message's current rev its messages row. What is
            // left is a reaction's rev that a later change on its message overwrote; it goes to the retried reactions not
            // yet matched, and a retried change's own ack must name a rev of its message.
            Change[] all = [.. changes];
            Assert.Equal(6 * Actors, all.Length);
            Change[] firstTry = [.. all.Where(c => !c.Retried)];
            Change[] retriedChanges = [.. all.Where(c => c.Retried)];
            long[] twice = [.. firstTry.GroupBy(c => c.Rev).Where(g => g.Count() > 1).Select(g => g.Key).Order()];
            Assert.True(twice.Length == 0, $"revs acked at the first attempt to more than one change: {string.Join(", ", twice)}");
            string[] outside = [.. firstTry.Where(c => c.Rev <= baseRev || c.Rev > expectedRevs[^1]).Select(c => $"{c.Label}: rev {c.Rev}")];
            Assert.True(outside.Length == 0, $"first-attempt acks outside the mix's revs: {string.Join("; ", outside)}");

            Dictionary<long, (long Rev, string? Body, bool Deleted)> stored = await MessagesAsync(conversation, ct);
            Dictionary<long, (long Seq, Kind Kind)> changeRows = await ChangeRowsAsync(conversation, baseRev, ct);
            Dictionary<long, string> messageOfSeq = seqOf.ToDictionary(p => p.Value, p => p.Key);
            var currentRevOf = new Dictionary<long, string>();
            foreach ((long seq, (long rev, _, _)) in stored.Where(p => p.Value.Rev > baseRev))
            {
                Assert.True(messageOfSeq.TryGetValue(seq, out string? message), $"seq {seq}, a message the mix does not change, holds rev {rev}");
                currentRevOf.Add(rev, message);
            }

            (string? Message, Kind Kind) Evidence(long rev)
            {
                if (changeRows.TryGetValue(rev, out (long Seq, Kind Kind) row))
                {
                    Assert.True(messageOfSeq.TryGetValue(row.Seq, out string? message), $"rev {rev}: a {row.Kind} of seq {row.Seq}, a message the mix does not change");
                    return (message, row.Kind);
                }

                return (currentRevOf.GetValueOrDefault(rev), Kind.Reaction);
            }

            var messagesOfRev = new Dictionary<long, string[]>();
            foreach (Change c in firstTry)
            {
                (string? message, Kind kind) = Evidence(c.Rev);
                Assert.True(kind == c.Kind && (message is null || message == c.Target), $"{c.Label}: acked rev {c.Rev}, which SQL holds as a {kind} of message {message}");
                messagesOfRev.Add(c.Rev, [c.Target]);
            }

            long[] missing = [.. expectedRevs.Where(r => !messagesOfRev.ContainsKey(r))];
            Assert.Equal(retriedChanges.Length, missing.Length);
            Dictionary<(string Target, Kind Kind), int> unmatched = retriedChanges.GroupBy(c => (c.Target, c.Kind)).ToDictionary(g => g.Key, g => g.Count());
            var overwritten = new List<long>();
            foreach (long rev in missing)
            {
                (string? message, Kind kind) = Evidence(rev);
                if (message is null)
                {
                    overwritten.Add(rev);
                    continue;
                }

                Assert.True(
                    unmatched.TryGetValue((message, kind), out int left) && left > 0,
                    $"rev {rev}, a {kind} of message {message} in SQL, was acked to no change at its first attempt and no retried {kind} of that message is left to own it");
                unmatched[(message, kind)] = left - 1;
                messagesOfRev.Add(rev, [message]);
            }

            string[] notStored = [.. unmatched.Where(p => p.Value > 0 && p.Key.Kind != Kind.Reaction).Select(p => $"{p.Key.Kind} of {p.Key.Target}")];
            Assert.True(notStored.Length == 0, $"retried changes whose rev SQL does not hold: {string.Join(", ", notStored)}");
            Assert.Equal(unmatched.Values.Sum(), overwritten.Count);
            string[] reactionCandidates = [.. unmatched.Where(p => p.Value > 0).Select(p => p.Key.Target).Distinct(StringComparer.Ordinal)];
            foreach (long rev in overwritten)
            {
                messagesOfRev.Add(rev, reactionCandidates);
            }

            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"changes acked after a retry: {retriedChanges.Length} of {all.Length}; their revs owned through SQL: {missing.Length - overwritten.Count}, overwritten reaction revs matched by kind only: {overwritten.Count}; retried acks that named a first-attempt change's rev: {retriedChanges.Count(c => firstTry.Any(f => f.Rev == c.Rev))}"));

            foreach (Change c in retriedChanges)
            {
                Assert.True(
                    messagesOfRev.TryGetValue(c.Rev, out string[]? owners) && owners.Contains(c.Target, StringComparer.Ordinal),
                    $"{c.Label}: acked rev {c.Rev}, which is no change of its message");
            }

            // Every message: the stored rev is the highest of its changes' revs (a change that collided with another on the
            // same message was neither overwritten nor left the row behind a later ack, so /changes and resync see it), the
            // body is its owner's later edit, and the reactions are exactly the ones added and not removed.
            ILookup<long, (string Emoji, Guid User)> reactions = await ReactionsAsync(conversation, ct);
            ILookup<string, Change> changesOf = all.ToLookup(c => c.Target, StringComparer.Ordinal);
            ILookup<string, long> revsOf = messagesOfRev.Where(p => p.Value.Length == 1).ToLookup(p => p.Value[0], p => p.Key, StringComparer.Ordinal);
            for (int i = 0; i < Actors; i++)
            {
                string label = string.Create(CultureInfo.InvariantCulture, $"actor {i}");
                (long rev, string? body, bool isDeleted) = stored[seqOf[editable[i]]];
                Assert.Equal(5, changesOf[editable[i]].Count());
                Assert.Equal(revsOf[editable[i]].Max(), rev);
                Assert.True(changesOf[editable[i]].All(c => c.Rev <= rev), label);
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

                // Nothing changes a deleted message, so a retried delete's ack names the delete's rev too.
                (rev, _, isDeleted) = stored[seqOf[deletable[i]]];
                Assert.True(isDeleted, label);
                Assert.Equal(changesOf[deletable[i]].Single().Rev, rev);
                Assert.Empty(reactions[seqOf[deletable[i]]]);

                // Refused: the already deleted message keeps its rev and takes no reaction.
                (rev, _, isDeleted) = stored[seqOf[deleted[i]]];
                Assert.True(isDeleted, label);
                Assert.Equal(deletedRevs[i], rev);
                Assert.Empty(reactions[seqOf[deleted[i]]]);
            }

            // Every node's watcher, read as a client reads (Watch): every appended seq and every change of the mix
            // exactly once, from the live stream or from the catch-up a client makes when the server tells it to resync
            // (a connection that cannot keep up gets ResyncRequired, docs/protocol.md "Sınırlar ve hız"). Live appends
            // come in seq order (the sequencer, T2), never twice; changes in any order (MessageChanged does not pass the
            // sequencer, docs/protocol.md "Abonelik ve teslim"), never twice live. Nothing else: a refused request made no
            // event, neither with a new rev (the sets above) nor with its current one: the watcher has read every frame
            // since before the set-up, so a change at or below the baseline seen twice live is a stray re-broadcast. Blind
            // spot: a stray whose original set-up event this node never got (a mesh drop or a queue overflow loses live
            // frames by design) is indistinguishable from that original.
            // Whose queues overflowed: the frames each connection received. The nodes' counter says neither where nor how many
            // frames (for queue_overflow it counts overflows that dropped frames, also those that placed no new frame).
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"actor connections that got ResyncRequired: {actors.Count(a => a.ResyncsReceived > 0)} of {Actors} ({actors.Sum(a => a.ResyncsReceived)} frames); ResyncRequired the nodes counted: {resyncs.Describe()}"));
            IReadOnlySet<long> retriedSendSeqs = retries.RetriedSendSeqs;
            for (int node = 0; node < watchers.Count; node++)
            {
                var watch = new Watch(cluster, node, watcherTokens[node], conversationId, probes, baseSeq, baseRev, messagesOfRev, retriedSendSeqs, resyncs.Describe);
                WatchResult seen = await watch.RunAsync(watchers[node], expectedSeqs, expectedRevs, ct);
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"watcher on node {node}: {seen.Resyncs} ResyncRequired; seqs {WatchResult.Count(seen.SeqSources, Source.Live)} live, {WatchResult.Count(seen.SeqSources, Source.CatchUp)} through the history; revs {WatchResult.Count(seen.RevSources, Source.Live)} live, {WatchResult.Count(seen.RevSources, Source.CatchUp)} through /changes; {seen.LiveAfterCatchUp} live frames repeated what a catch-up had read (a client drops them); {seen.Rebroadcasts} re-broadcasts of retried sends, {seen.OriginalsAfterRebroadcast} originals that came after their re-broadcast"));
                Assert.Equal(expectedSeqs, seen.SeqSources.Keys.Order());
                Assert.Equal(expectedRevs, seen.RevSources.Keys.Order());
            }
        }
        finally
        {
            // Many retries say the machine's SQL was slow, not that the product is wrong: the assertions hold either way,
            // and a retry that applied an action twice fails them.
            output.WriteLine(retries.Describe());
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

    /// <summary>
    /// The actors' requests as a client makes them: an <c>UNAVAILABLE</c> answer is followed, after the client's pause, by
    /// the same frame again (a send keeps its <c>clientMsgId</c>; edits, deletes and reactions are idempotent by their
    /// content; only the rid is new, as a client's is), at most <see cref="MaxRetries"/> times. The answer says how many
    /// retries it took: a change acked after a retry may be acked with its message's current rev, not its own. Any other answer, and the
    /// last one, goes to the test's assertions. Counts the retries and keeps a line per retried request.
    /// </summary>
    private sealed class ClientRetries
    {
        private readonly ConcurrentQueue<string> _retried = new();
        private readonly ConcurrentDictionary<long, byte> _retriedSendSeqs = new();
        private int _count;

        /// <summary>The seqs of the sends that were acked after a retry: the only ones a node may re-broadcast.</summary>
        public IReadOnlySet<long> RetriedSendSeqs => _retriedSendSeqs.Keys.ToHashSet();

        // attempt: called with +1 when an attempt is sent and -1 when its answer came (or it ended otherwise); the pauses
        // between attempts are not in flight. A request cancelled after an UNAVAILABLE answer leaves a line naming it.
        public async Task<(ServerFrame Answer, string Label, int Retries)> RequestAsync(FramePump actor, ClientFrame frame, string label, Action<int>? attempt, CancellationToken ct)
        {
            for (int retry = 0; ; retry++)
            {
                ServerFrame answer;
                attempt?.Invoke(1);
                try
                {
                    answer = await actor.RequestAsync(frame, ct);
                }
                catch (OperationCanceledException) when (retry > 0)
                {
                    _retried.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{label} cancelled waiting for the answer to retry {retry}"));
                    throw;
                }
                finally
                {
                    attempt?.Invoke(-1);
                }

                // UNAVAILABLE, or the answer lost to a full drain of the connection's outbound queue (FramePump.RequestAsync):
                // the same request again, as a client does.
                bool unavailable = answer.BodyCase == ServerFrame.BodyOneofCase.Error && answer.Error.Code == ErrorCode.Unavailable;
                bool lost = answer.BodyCase == ServerFrame.BodyOneofCase.ResyncRequired;
                if (!(unavailable || lost) || retry == MaxRetries)
                {
                    if (retry == 0)
                    {
                        return (answer, label, 0);
                    }

                    if (frame.BodyCase == ClientFrame.BodyOneofCase.SendMessage && answer.BodyCase == ServerFrame.BodyOneofCase.Ack)
                    {
                        _retriedSendSeqs[answer.Ack.Seq] = 0;
                    }

                    string retried = string.Create(CultureInfo.InvariantCulture, $"{label} after {retry} retries");
                    _retried.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{retried}: {Outcome(answer)}"));
                    return (answer, retried, retry);
                }

                Interlocked.Increment(ref _count);
                try
                {
                    await Task.Delay(RetryPause(retry), ct);
                }
                catch (OperationCanceledException)
                {
                    _retried.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{label} cancelled in the pause before retry {retry + 1}"));
                    throw;
                }
            }
        }

        public string Describe()
        {
            string[] retried = [.. _retried];
            string text = string.Create(
                CultureInfo.InvariantCulture,
                $"retries after UNAVAILABLE or a lost answer: {Volatile.Read(ref _count)} for {retried.Length} requests (at most {MaxRetries} each)");
            return retried.Length == 0 ? text : text + Environment.NewLine + string.Join(Environment.NewLine, retried.Order(StringComparer.Ordinal));
        }

        private static string Outcome(ServerFrame answer) => answer.BodyCase switch
        {
            ServerFrame.BodyOneofCase.Ack => string.Create(CultureInfo.InvariantCulture, $"ack seq {answer.Ack.Seq} rev {answer.Ack.Rev}"),
            ServerFrame.BodyOneofCase.Error => answer.Error.Code.ToString(),
            _ => answer.BodyCase.ToString(),
        };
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

    /// <summary>Where a watcher first got a seq or a rev of the mix.</summary>
    private enum Source
    {
        Live = 0,
        CatchUp = 1,
    }

    /// <summary>What one watcher saw: the first source of every seq and rev above the baseline, each counted once.</summary>
    private sealed record WatchResult(IReadOnlyDictionary<long, Source> SeqSources, IReadOnlyDictionary<long, Source> RevSources, int Resyncs, int LiveAfterCatchUp, int Rebroadcasts, int OriginalsAfterRebroadcast)
    {
        public static int Count(IReadOnlyDictionary<long, Source> sources, Source source) => sources.Values.Count(s => s == source);
    }

    /// <summary>
    /// Reads one watcher with the watermarks of a client of docs/protocol.md ("İstemcinin imleçleri: bitişik su işareti",
    /// "Uzlaşma ve jitter"). It keeps the two contiguous watermarks, W for seq (from the warm-up probe: the pump has every
    /// frame since) and Wr for rev (from 0: the set-up made the conversation's first change). On a <c>ResyncRequired</c>
    /// naming the conversation (or full) it reads the history after W and the changes after Wr, every page, as a client
    /// does after <c>GET /api/v1/sync</c>; it does not call <c>/sync</c> (the conversation is known), so the sync side of a
    /// resync (lastSeq and lastRev against the watermarks) is not checked here. It applies each page's authoritative range
    /// to its watermark and goes on with the live stream. Every seq and rev above the baseline is counted once, from where
    /// it came first. A live frame that repeats what a catch-up already read is what a client drops (counted apart), and so
    /// is the re-broadcast of a send that an actor retried (counted apart; one of any other seq fails); a live
    /// append out of seq order or twice, a change twice live, or a seq hole held when the first resync comes or at the end, fails
    /// (a re-broadcast does not fill a hole).
    /// The watchers are read only after the mix and the SQL checks, so every catch-up reads the final state and every
    /// live frame after it is a repeat: this covers what is read and counted (nothing skipped, nothing twice), not the
    /// timing of a catch-up while writes still land and live frames newer than it follow.
    /// </summary>
    private sealed class Watch(
        SeamCluster cluster,
        int node,
        string token,
        string conversationId,
        long probes,
        long baseSeq,
        long baseRev,
        IReadOnlyDictionary<long, string[]> messagesOfRev,
        IReadOnlySet<long> retriedSendSeqs,
        Func<string> resyncReasons)
    {
        private readonly Dictionary<long, Source> _seqs = [];
        private readonly Dictionary<long, Source> _revs = [];
        private readonly HashSet<long> _liveRevs = [];
        private readonly SortedSet<long> _seqsAboveW = [];
        private readonly SortedSet<long> _revsAboveWr = [];
        private readonly HashSet<long> _rebroadcastFirst = [];
        private HashSet<long> _seqsToCome = [];
        private HashSet<long> _revsToCome = [];
        private long _w = probes;
        private long _wr;
        private long _lastLiveSeq;
        private int _resyncs;
        private int _liveAfterCatchUp;
        private int _rebroadcasts;
        private int _originalsAfterRebroadcast;

        /// <summary>
        /// Reads until every expected seq and rev is in. Appends come live, gap-filled or after a resync, so the watcher waits
        /// for them (up to the test's deadline). A change lost live without a resync (a mesh drop loses live changes by
        /// design, docs/m3-plan.md §1.2) leaves no signal on the stream: once the appends are complete and nothing of the mix
        /// has come for <see cref="LiveQuiet"/>, the watcher fills the rev hole over HTTP as a client does (rule 4); a change
        /// still on its way then arrives as a repeat. Finally a Ping barrier takes whatever else the node had queued (a stray
        /// event would be there).
        /// </summary>
        public async Task<WatchResult> RunAsync(FramePump watcher, long[] expectedSeqs, long[] expectedRevs, CancellationToken ct)
        {
            _lastLiveSeq = baseSeq;
            _seqsToCome = [.. expectedSeqs];
            _revsToCome = [.. expectedRevs];
            while (_seqsToCome.Count > 0 || _revsToCome.Count > 0)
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
                    if (_seqsToCome.Count == 0)
                    {
                        break;
                    }

                    continue;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Assert.Fail(string.Create(
                        CultureInfo.InvariantCulture,
                        $"node {node}: by the deadline seqs {string.Join(", ", _seqsToCome.Order())} had come neither live nor through a catch-up (ResyncRequired the nodes counted: {resyncReasons()})"));
                    throw;
                }

                await TakeAsync(frame, ct);
            }

            foreach (ServerFrame frame in await DrainAsync(watcher, ct))
            {
                await TakeAsync(frame, ct);
            }

            if (_revsToCome.Count > 0)
            {
                await CatchUpAsync(ct);
            }

            // Every append was delivered live in order or read by a catch-up the server asked for: W is at the last seq. A hole
            // left here was lost live without a resync, whether or not a re-broadcast of the same seq came.
            Assert.True(
                _w == expectedSeqs[^1] && _seqsAboveW.Count == 0,
                string.Create(CultureInfo.InvariantCulture, $"node {node}: W = {_w} after the read, last seq {expectedSeqs[^1]}, {_seqsAboveW.Count} seqs held above W: an append was lost live without a resync"));
            return new WatchResult(_seqs, _revs, _resyncs, _liveAfterCatchUp, _rebroadcasts, _originalsAfterRebroadcast);
        }

        private async Task TakeAsync(ServerFrame frame, CancellationToken ct)
        {
            switch (frame.BodyCase)
            {
                case ServerFrame.BodyOneofCase.ResyncRequired:
                    Assert.True(
                        frame.ResyncRequired.Full || frame.ResyncRequired.ConversationIds.Contains(conversationId),
                        $"node {node}: a ResyncRequired that does not name the conversation: {frame}");
                    if (_resyncs == 0)
                    {
                        // The first resync takes the place of the first frame the server dropped (docs/protocol.md "Sınırlar
                        // ve hız"; a gap fill that gives up sends its resync before the appends it held, ConversationPipeline
                        // in Yanki.Realtime), so every live
                        // append before it was delivered, in seq order: a seq hole held here was lost without a resync.
                        // Later resyncs may follow drops made while one was still waiting in the queue, so only the first.
                        Assert.True(
                            _seqsAboveW.Count == 0,
                            string.Create(CultureInfo.InvariantCulture, $"node {node}: {_seqsAboveW.Count} seqs ({_seqsAboveW.Min} to {_seqsAboveW.Max}) held above W = {_w} when the first ResyncRequired came: an append before them was lost live without a resync"));
                    }

                    _resyncs++;
                    await CatchUpAsync(ct);
                    break;

                case ServerFrame.BodyOneofCase.MessageAppended when frame.MessageAppended.Message.ConversationId == conversationId:
                    long seq = frame.MessageAppended.Message.Seq;
                    if (frame.MessageAppended.Path == DeliveryPath.Rebroadcast)
                    {
                        // A send retried with its clientMsgId after its first attempt was stored (an UNAVAILABLE that came
                        // after the commit) re-broadcasts the stored message (docs/protocol.md "Gönderim" step 4), outside
                        // the seq order and whatever this node delivered before (T3 ii). A client takes it by seq; it
                        // makes no seq of its own (the acked sets and the counters above say so). Only a retried send is
                        // re-broadcast: any other one is a stray.
                        Assert.True(
                            retriedSendSeqs.Contains(seq),
                            string.Create(CultureInfo.InvariantCulture, $"node {node}: a re-broadcast of seq {seq}, which no retried send was acked with: {frame}"));
                        // It does not move W: only the ordinary live appends and a catch-up's authoritative range do, so an
                        // original append this node lost without a resync stays a hole even when its re-broadcast came.
                        _rebroadcasts++;
                        if (seq > baseSeq && _seqs.TryAdd(seq, Source.Live))
                        {
                            _seqsToCome.Remove(seq);
                            _rebroadcastFirst.Add(seq);
                        }

                        break;
                    }

                    if (seq > baseSeq)
                    {
                        Assert.True(
                            seq > _lastLiveSeq,
                            string.Create(CultureInfo.InvariantCulture, $"node {node}: live seq {seq} after live seq {_lastLiveSeq} (out of order or twice): {frame}"));
                        _lastLiveSeq = seq;
                        if (_rebroadcastFirst.Remove(seq))
                        {
                            _originalsAfterRebroadcast++;
                        }
                        else
                        {
                            Count(_seqs, _seqsToCome, seq, Source.Live);
                        }
                    }

                    Hold(ref _w, _seqsAboveW, seq);
                    break;

                case ServerFrame.BodyOneofCase.MessageChanged when frame.MessageChanged.Message.ConversationId == conversationId:
                    long rev = frame.MessageChanged.Message.Rev;
                    Assert.True(
                        _liveRevs.Add(rev),
                        rev <= baseRev ? $"node {node}: a set-up change seen twice: {frame}" : $"node {node}: a change of the mix seen twice live: {frame}");
                    if (rev > baseRev)
                    {
                        Count(_revs, _revsToCome, rev, Source.Live);
                    }

                    Hold(ref _wr, _revsAboveWr, rev);
                    break;
            }
        }

        /// <summary>First source wins; a live frame after a catch-up read the same value is the repeat a client drops.</summary>
        private void Count(Dictionary<long, Source> sources, HashSet<long> toCome, long value, Source source)
        {
            if (sources.TryAdd(value, source))
            {
                toCome.Remove(value);
            }
            else if (source == Source.Live)
            {
                _liveAfterCatchUp++;
            }
        }

        /// <summary>
        /// The catch-up of a client told to resync: <c>GET /messages?afterSeq=W</c> and <c>GET /changes?sinceRev=Wr</c>, every
        /// page. A history page's range is authoritative: every seq in it is returned (all are visible to this member), and
        /// W moves to its upper end. A changes page returns each message once, at its current rev; a change of the mix in
        /// the range that did not come live counts as caught up only when its message came back at that rev or a later one
        /// (a later change overwrote it, rule 2), otherwise the test fails naming the rev.
        /// </summary>
        private async Task CatchUpAsync(CancellationToken ct)
        {
            using HttpClient http = cluster.Http(node, token);
            while (true)
            {
                using JsonDocument page = await GetAsync(http, string.Create(CultureInfo.InvariantCulture, $"/api/v1/conversations/{conversationId}/messages?afterSeq={_w}&limit=100"), ct);
                long rangeFrom = Int64Of(page.RootElement.GetProperty("rangeFrom"));
                long rangeTo = Int64Of(page.RootElement.GetProperty("rangeTo"));
                long[] seqs = [.. page.RootElement.GetProperty("messages").EnumerateArray().Select(m => Int64Of(m.GetProperty("seq")))];
                Assert.Equal(_w + 1, rangeFrom);
                Assert.Equal(LongRange(rangeFrom, rangeTo), seqs);
                foreach (long seq in seqs.Where(s => s > baseSeq))
                {
                    Count(_seqs, _seqsToCome, seq, Source.CatchUp);
                }

                Authoritative(ref _w, _seqsAboveW, rangeTo);
                if (!page.RootElement.GetProperty("hasMore").GetBoolean())
                {
                    break;
                }
            }

            long from = _wr;
            long through = from;
            var current = new Dictionary<string, long>(StringComparer.Ordinal);
            while (true)
            {
                using JsonDocument page = await GetAsync(http, string.Create(CultureInfo.InvariantCulture, $"/api/v1/conversations/{conversationId}/changes?sinceRev={through}"), ct);
                Assert.Equal(through + 1, Int64Of(page.RootElement.GetProperty("rangeFromRev")));
                foreach (JsonElement message in page.RootElement.GetProperty("changes").EnumerateArray())
                {
                    current[message.GetProperty("id").GetString()!] = message.TryGetProperty("rev", out JsonElement r) ? Int64Of(r) : 0;
                }

                through = Int64Of(page.RootElement.GetProperty("rangeToRev"));
                if (!page.RootElement.GetProperty("hasMore").GetBoolean())
                {
                    break;
                }
            }

            foreach ((long rev, string[] messages) in messagesOfRev.Where(p => p.Key > from && p.Key <= through && !_revs.ContainsKey(p.Key)).OrderBy(p => p.Key))
            {
                // A rev whose message SQL no longer names (a reaction a later change overwrote, its change retried) has as
                // candidates every message with such a retried reaction; any of them coming back at that rev or later is enough.
                Assert.True(
                    messages.Any(m => current.TryGetValue(m, out long now) && now >= rev),
                    string.Create(CultureInfo.InvariantCulture, $"node {node}: rev {rev} (message {string.Join(" or ", messages)}) came neither live nor through /changes after {from}"));
                Count(_revs, _revsToCome, rev, Source.CatchUp);
            }

            Authoritative(ref _wr, _revsAboveWr, through);
        }

        private async Task<JsonDocument> GetAsync(HttpClient http, string path, CancellationToken ct)
        {
            using HttpResponseMessage response = await http.GetAsync(new Uri(path, UriKind.Relative), ct);
            string text = await response.Content.ReadAsStringAsync(ct);
            Assert.True(response.IsSuccessStatusCode, $"node {node} {path}: {(int)response.StatusCode} {text}");
            return JsonDocument.Parse(text);
        }

        /// <summary>Rule 1: a value above the watermark is held; the watermark moves over the contiguous run.</summary>
        private static void Hold(ref long watermark, SortedSet<long> above, long value)
        {
            if (value > watermark)
            {
                above.Add(value);
            }

            while (above.Remove(watermark + 1))
            {
                watermark++;
            }
        }

        /// <summary>Rule 2: an authoritative range starting at or below the watermark + 1 moves it to the range's upper end.</summary>
        private static void Authoritative(ref long watermark, SortedSet<long> above, long rangeTo)
        {
            if (rangeTo > watermark)
            {
                watermark = rangeTo;
                above.RemoveWhere(v => v <= rangeTo);
            }

            Hold(ref watermark, above, watermark);
        }

        private static long[] LongRange(long from, long to) => from > to ? [] : [.. Enumerable.Range(0, checked((int)(to - from + 1))).Select(i => from + i)];

        private static long Int64Of(JsonElement value) =>
            value.ValueKind == JsonValueKind.String ? long.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetInt64();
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

    /// <summary>The conversation's edits and deletes above <paramref name="afterRev"/> as message_changes holds them (T9).</summary>
    private async Task<Dictionary<long, (long Seq, Kind Kind)>> ChangeRowsAsync(Guid conversation, long afterRev, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            "SELECT rev, seq, kind FROM message_changes WHERE conversation_id = @c AND rev > @r;",
            connection);
        command.Parameters.AddWithValue("@c", conversation);
        command.Parameters.AddWithValue("@r", afterRev);
        var rows = new Dictionary<long, (long, Kind)>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            byte kind = reader.GetByte(2);
            rows.Add(reader.GetInt64(0), (reader.GetInt64(1), kind switch
            {
                0 => Kind.Edit,
                1 => Kind.Delete,
                _ => throw new InvalidOperationException($"message_changes kind {kind}"),
            }));
        }

        return rows;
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
