using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.Core.Identity;
using Yanki.Data.Calls;
using Yanki.Data.Chat;
using Yanki.IntegrationTests.Data;
using Yanki.Server.CallJobs;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-calls-jobs) diagnostic numbers: the ring pass idle and with a few hundred ringing calls, the chains' idle cost
/// per minute, the card's write next to an ordinary send, and the edit batch next to the send. Runs only with
/// <c>YANKI_BENCH=1</c>; prints its numbers. Server cost is read from <c>sys.dm_exec_query_stats</c> for the plans of
/// this class's own database only (plan attribute <c>dbid</c>), as deltas around each phase; nothing else runs in it.
/// </summary>
public sealed class CallJobsBenchmark(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int RingingCalls = 300;
    private const int Writes = 1_000;
    private const int Warmup = 100;

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Call_jobs_card_and_edit_costs()
    {
        if (!Enabled)
        {
            return;
        }

        await using var kit = new CallJobsKit(fixture);
        IChatMessageWriter writer = fixture.Resolve<IChatMessageWriter>();
        output.WriteLine($"database {fixture.DatabaseName}, {Environment.ProcessorCount} logical processors");

        // (1) Idle: the ring pass and the reconciliation's pass with no call at all.
        await Measure("ring pass, idle", 500, () => kit.Ring.PassAsync(null, kit.Transitions, Ct));
        await Measure("reconcile pass, idle (stand-in media: no node call)", 200, () => kit.Reconcile.PassAsync(new HashSet<string>(), Ct));
        await PlanAsync("ringing scan, idle", "ORDER BY ring_deadline");

        // (2) The chains' own statements per minute of an idle cluster: one api node, then a second one beside it.
        await ChainMinuteAsync(kit, nodes: 1);
        await ChainMinuteAsync(kit, nodes: 2);

        // (2b) The same without a media node configured and no call (m5-integration-merge): the chains rest. The first
        // minute removes the rows the minutes above left; the second is the steady rest that is reported.
        await ChainMinuteAsync(kit, nodes: 1, resting: true);
        await ChainMinuteAsync(kit, nodes: 2, resting: true);

        // (3) A few hundred ringing calls: the pass while none is due (P70: it no longer announces), then the pass that rings
        // them all out (each ends missed and writes its card).
        Guid caller = (await fixture.CreateUsersAsync(1, "benchcaller-" + Guid.NewGuid().ToString("N")[..6], Ct))[0];
        Guid callerSession = await kit.SessionAsync(caller, Ct);
        Guid[] callees = await fixture.CreateUsersAsync(RingingCalls, "benchcallee-" + Guid.NewGuid().ToString("N")[..6] + "-", Ct);
        var conversations = new Guid[RingingCalls];
        for (int i = 0; i < RingingCalls; i++)
        {
            conversations[i] = await fixture.CreateConversationAsync(Ct);
            foreach (Guid member in new[] { caller, callees[i] })
            {
                await kit.ExecAsync(
                    "INSERT INTO dbo.conversation_members (conversation_id, user_id, role, last_read_seq, visible_from_seq, mention_count, muted, notify_level, joined_at) VALUES (@c, @u, 0, 0, 1, 0, 0, 0, SYSUTCDATETIME());",
                    Ct,
                    ("@c", conversations[i]),
                    ("@u", member));
            }

            await kit.RingAsync(conversations[i], CallKind.Direct, [caller, callees[i]], [callerSession, Guid.Empty], Ct);
        }

        await Measure($"ring pass, {RingingCalls} ringing calls (none due)", 20, () => kit.Ring.PassAsync(null, kit.Transitions, Ct));
        await PlanAsync($"ringing scan, {RingingCalls} ringing calls", "ORDER BY ring_deadline");
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await Measure($"ring pass, {RingingCalls} deadlines passed (ring out + {RingingCalls} cards)", 1, () => kit.Ring.PassAsync(null, kit.Transitions, Ct));

        // (4) The card's write next to an ordinary send, sequential, on the same population.
        var ended = new List<CallSnapshot>();
        foreach (Guid conversation in conversations)
        {
            for (int k = 0; k < Writes / RingingCalls + 1 && ended.Count < Writes + Warmup; k++)
            {
                CallSnapshot ring = await kit.RingAsync(conversation, CallKind.Direct, [caller, callees[0]], [callerSession, Guid.Empty], Ct);
                CallTransitionResult cancelled = await new CallTransitions(
                        kit.Store, kit.Get<ICallAccessStore>(), kit.Hints, kit.Get<Microsoft.Extensions.Options.IOptions<Core.Configuration.MediaOptions>>(),
                        new ServiceCollection().BuildServiceProvider(), fixture.Clock, NullLogger<CallTransitions>.Instance)
                    .RunAsync(ring.CallId, _ => new CallCancelEvent(caller), Ct);
                ended.Add(cancelled.Call!);
            }
        }

        SqlCallCardWriter cards = kit.Get<SqlCallCardWriter>();
        int next = 0;
        int sent = 0;
        Func<Task> card = async () =>
        {
            CallSnapshot call = ended[next++];
            var record = new CallCardRecord(call.CallId, call.Kind, call.Outcome, call.StartedAt, 0);
            CallCardWriteResult result = await cards.WriteAsync(call.ConversationId!.Value, call.StartedBy, call.CallId, record, Ct);
            Assert.Equal(CallCardWriteStatus.Written, result.Status);
        };
        Func<Task> send = async () =>
        {
            AppendResult result = await writer.AppendAsync(
                new ChatAppendRequest(conversations[sent++ % RingingCalls], caller, Guid.NewGuid(), "Toplantı saat üçte, salon B.", null), Ct);
            Assert.Equal(AppendStatus.Appended, result.Status);
        };
        await RunWarmAsync(card, Warmup);
        await RunWarmAsync(send, Warmup);
        for (int round = 1; round <= 2; round++)
        {
            await Measure($"send (round {round})", Writes / 2, send);
            await Measure($"card write (round {round})", Writes / 2, card);
        }

        // (5) The edit batch next to the send: edits of the caller's own messages, alternating bodies.
        var own = new List<(Guid Conversation, Guid Message)>();
        for (int i = 0; i < 200; i++)
        {
            Guid conversation = conversations[i % RingingCalls];
            AppendResult result = await writer.AppendAsync(new ChatAppendRequest(conversation, caller, Guid.NewGuid(), "ilk metin", null), Ct);
            own.Add((conversation, result.Message!.Id));
        }

        int edits = 0;
        var everyone = new EveryoneMentionRule(0, ConversationRoleRequirement.Nobody);
        Func<Task> edit = async () =>
        {
            int n = edits++;
            (Guid conversation, Guid message) = own[n % own.Count];
            MessageWriteResult result = await writer.EditAsync(
                new MessageEditRequest(conversation, message, caller, "düzeltilmiş metin " + n.ToString(CultureInfo.InvariantCulture), null, kit.Transitions.Now(), 0, everyone, 4_000), Ct);
            Assert.Equal(MessageWriteStatus.Written, result.Status);
        };
        await RunWarmAsync(edit, Warmup);
        for (int round = 1; round <= 3; round++)
        {
            await Measure($"send (edit block, round {round})", Writes / 2, send);
            await Measure($"edit (round {round})", Writes, edit);
        }
    }

    /// <summary>
    /// m5-calls-move-grace (P46): the reconciliation's pass over live calls whose rooms agree with SQL (every seat bound,
    /// nothing to do), on the fake LiveKit; and the guarded placement write, alternating between two placements of one
    /// live call (every write a change, so every write stamps). Every call is ended afterwards.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Settled_reconcile_pass_and_placement_write_costs()
    {
        if (!Enabled)
        {
            return;
        }

        const int LiveCalls = 20;
        await using var kit = new CallJobsKit(fixture, liveKit: true);
        await kit.ProbeAsync();
        var calls = new List<(CallSnapshot Call, Guid[] People)>();
        for (int i = 0; i < LiveCalls; i++)
        {
            (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
            CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
            await kit.ActAsync(call, people[1], new CallAcceptEvent(people[1], Guid.NewGuid(), sessions[1]), Ct);
            call = (await kit.Store.ReadAsync(call.CallId, Ct))!;
            Testing.Media.FakeLiveKitNode node = call.MediaNode == kit.A!.Name ? kit.A : kit.B!;
            var room = new Core.Media.MediaRoomRef(call.MediaNode!, call.MediaRoomId!, call.CallId);
            foreach (Guid person in people)
            {
                Core.Media.MediaSeat seat = await kit.Rooms.IssueSeatAsync(room, person, Core.Media.MediaGrants.For(CallParticipantRole.Participant), Ct);
                Assert.True((await node.JoinAsync(seat.Token)).Joined);
            }

            calls.Add((call, people));
        }

        // Past the seats' connect grace, one pass binds every session; from then on every pass finds nothing to do.
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Reconcile.PassAsync(new HashSet<string>(), Ct);
        Assert.Equal(0, (await kit.Reconcile.PassAsync(new HashSet<string>(), Ct)).Differences);
        await Measure($"reconcile pass, {LiveCalls} settled live calls on the fake LiveKit (2 nodes)", 20, () => kit.Reconcile.PassAsync(new HashSet<string>(), Ct));

        // The guarded placement write: a move back and forth between two room ids (each write changes the placement).
        CallSnapshot first = calls[0].Call;
        var placements = new[] { new CallPlacement(first.MediaNode!, "RM_benchmove_a"), new CallPlacement(first.MediaNode!, "RM_benchmove_b") };
        int writes = 0;
        Func<Task> move = async () => Assert.NotNull(await kit.Store.SetPlacementAsync(first.CallId, first.MediaNode, placements[writes++ % 2], Ct));
        await RunWarmAsync(move, Warmup);
        await Measure("placement write (a change each time)", Writes, move);

        foreach ((CallSnapshot call, Guid[] people) in calls)
        {
            await kit.ActAsync(call, people[0], new CallEndEvent(people[0]), Ct);
        }
    }

    /// <summary>
    /// The cached plan of this database's statement whose text contains <paramref name="marker"/>: its operators with the
    /// object each touches, and the logical reads of its last execution.
    /// </summary>
    private async Task PlanAsync(string name, string marker)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT TOP (1) qs.execution_count, qs.last_logical_reads, CONVERT(nvarchar(max), qp.query_plan)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st
            CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) AS qp
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = 'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND st.text LIKE '%' + @marker + '%' AND st.text NOT LIKE '%dm_exec_query_stats%'
            ORDER BY qs.last_execution_time DESC;
            """,
            connection);
        command.Parameters.AddWithValue("@marker", marker);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        if (!await reader.ReadAsync(Ct))
        {
            output.WriteLine($"plan, {name}: not in the cache");
            return;
        }

        long executions = reader.GetInt64(0);
        long lastReads = reader.GetInt64(1);
        var plan = System.Xml.Linq.XDocument.Parse(reader.GetString(2));
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        string[] operators = [.. plan.Descendants(ns + "RelOp").Select(op =>
        {
            string physical = (string?)op.Attribute("PhysicalOp") ?? "?";
            System.Xml.Linq.XElement? target = op.Elements().SelectMany(e => e.Elements(ns + "Object")).FirstOrDefault();
            string? index = (string?)target?.Attribute("Index");
            string? table = (string?)target?.Attribute("Table");
            return table is null ? physical : $"{physical} {table}.{index ?? "(heap)"}";
        })];
        output.WriteLine($"plan, {name}: {string.Join(" -> ", operators)} | {executions} executions, last execution {lastReads} logical reads");
    }

    private async Task ChainMinuteAsync(CallJobsKit kit, int nodes, bool resting = false)
    {
        IJobQueue jobs = kit.Get<IJobQueue>();
        CallJobsMetrics metrics = kit.Get<CallJobsMetrics>();
        var chains = new List<CallJobChain>();
        var gates = new List<CallJobsGate>();
        for (int i = 0; i < nodes; i++)
        {
            var node = new Node("bench-" + nodes.ToString(CultureInfo.InvariantCulture) + "-" + i.ToString(CultureInfo.InvariantCulture));

            // Resting: each node's own gate, with no media node configured (the kit's gate has one).
            CallJobsGate? gate = resting
                ? new CallJobsGate(Options.Create(new MediaOptions()), kit.Store, fixture.Clock, NullLogger<CallJobsGate>.Instance)
                : null;
            if (gate is not null)
            {
                gates.Add(gate);
            }

            chains.Add(new CallJobChain(kit.Ring, jobs, node, fixture.Clock, metrics, NullLogger.Instance, gate));
            chains.Add(new CallJobChain(kit.Reconcile, jobs, node, fixture.Clock, metrics, NullLogger.Instance, gate));
        }

        if (resting)
        {
            await TickMinuteAsync(chains);
        }

        (long reads, long cpu, long execs) before = await TotalsAsync();
        long started = Stopwatch.GetTimestamp();
        await TickMinuteAsync(chains);
        double wall = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        (long reads, long cpu, long execs) after = await TotalsAsync();
        int rows = await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.jobs WHERE type IN (N'call-ring', N'call-reconcile');", Ct);
        string what = resting ? "resting (no media node, no call)" : "idle";
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"chains, {what} cluster of {nodes} api node(s), one simulated minute: {after.execs - before.execs} statements, {after.reads - before.reads} logical reads, {(after.cpu - before.cpu) / 1000.0:F1} ms server CPU, {wall:F0} ms wall (sequential); chain rows in jobs after it: {rows}"));
        foreach (CallJobsGate gate in gates)
        {
            gate.Dispose();
        }
    }

    private async Task TickMinuteAsync(List<CallJobChain> chains)
    {
        for (int second = 0; second < 60; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            foreach (CallJobChain chain in chains)
            {
                // Each chain ticks at its own poll interval (ring 1 s, reconciliation 2 s).
                if (second % (int)chain.Pass.PollInterval.TotalSeconds == 0)
                {
                    await chain.TickAsync(Ct);
                }
            }
        }
    }

    private static async Task RunWarmAsync(Func<Task> action, int count)
    {
        for (int i = 0; i < count; i++)
        {
            await action();
        }
    }

    private async Task Measure(string name, int count, Func<Task> action)
    {
        var samples = new double[count];
        (long reads, long cpu, long execs) before = await TotalsAsync();
        for (int i = 0; i < count; i++)
        {
            long start = Stopwatch.GetTimestamp();
            await action();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        (long reads, long cpu, long execs) after = await TotalsAsync();
        Array.Sort(samples);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{name}: n={count} p50 {samples[count / 2]:F2} ms p99 {samples[Math.Min(count - 1, (int)(count * 0.99))]:F2} ms max {samples[^1]:F2} ms | per run: {(after.reads - before.reads) / (double)count:F1} logical reads, {(after.cpu - before.cpu) / (double)count:F0} us server CPU, {(after.execs - before.execs) / (double)count:F1} statements"));
    }

    /// <summary>The cumulative cost of every cached statement of this database (and only of it).</summary>
    private async Task<(long Reads, long Cpu, long Execs)> TotalsAsync()
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SELECT ISNULL(SUM(qs.total_logical_reads), 0), ISNULL(SUM(qs.total_worker_time), 0), ISNULL(SUM(qs.execution_count), 0)
            FROM sys.dm_exec_query_stats AS qs
            CROSS APPLY sys.dm_exec_plan_attributes(qs.plan_handle) AS pa
            WHERE pa.attribute = 'dbid' AND CONVERT(int, pa.value) = DB_ID()
              AND qs.sql_handle NOT IN (SELECT r.sql_handle FROM sys.dm_exec_requests AS r WHERE r.session_id = @@SPID);
            """,
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        return (Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
    }

    private sealed class Node(string id) : INodeInfo
    {
        public string NodeId => id;

        public NodeRole Roles => NodeRole.Api;

        public string Version => "bench";

        public string HostName => "bench-host";

        public DateTimeOffset StartedAt => DateTimeOffset.UnixEpoch;
    }
}
