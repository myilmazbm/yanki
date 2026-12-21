using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using Yanki.Core.Calls;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.IntegrationTests.Data;
using Yanki.Realtime.Hub.Delivery;
using Yanki.Server.CallJobs;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// m5-ring-own-node (P70) diagnostic numbers: the ring chain's idle minute and each node's ring announcer's idle minute on
/// one and two api nodes; the claimed pass (deadlines only) and the announcer's pass over a few hundred and about 1,900
/// ringing calls (duration, SQL cost, hints sent), with every callee connected to the node (one node) and with half of
/// them (each of two nodes); the announcer's pass that tells the stops after a mass ring-out. Runs only with
/// <c>YANKI_BENCH=1</c>; prints its numbers. Server cost from <c>sys.dm_exec_query_stats</c> for this class's own database
/// only, as deltas around each phase. The hints go to a counting stand-in of the node's delivery, not to sockets.
/// </summary>
public sealed class CallRingBenchmark(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const int History = 200_000;

    private static bool Enabled => string.Equals(Environment.GetEnvironmentVariable("YANKI_BENCH"), "1", StringComparison.Ordinal);

    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task Ring_chain_idle_minute_and_passes_over_ringing_calls()
    {
        if (!Enabled)
        {
            return;
        }

        await using var kit = new CallJobsKit(fixture);
        output.WriteLine($"database {fixture.DatabaseName}, {Environment.ProcessorCount} logical processors, after");

        await RingMinuteAsync(kit, nodes: 1);
        await RingMinuteAsync(kit, nodes: 2);
        await RingMinuteAsync(kit, nodes: 1);
        await RingMinuteAsync(kit, nodes: 2);

        // A call history: ended calls the reads must not scale with.
        await HistoryAsync(kit, History);

        foreach (int count in new[] { 300, 1_900 })
        {
            Guid[] callees = await SeedAsync(kit, count);
            await Measure($"claimed ring pass, {count} ringing calls (none due)", 20, async () => await kit.Ring.PassAsync(null, kit.Transitions, Ct));

            var all = new CountingLocal(static _ => true);
            CallRingAnnouncer one = Announcer(kit, all);
            await Measure($"announcer pass, {count} ringing calls, every callee on this node", 20, async () => await one.PassAsync(Ct));
            output.WriteLine($"  hints sent to local connections: {all.Sent / 20.0:F0} per pass; to the mesh: 0");
            await PlanAsync($"announcer page, {count} ringing calls", "ring_deadline >= @after_deadline");
            await PlanAsync($"claimed pass read, {count} ringing calls", "ring_deadline <= @due");

            var lower = new HashSet<Guid>(callees.Take(count / 2));
            var half = new CountingLocal(lower.Contains);
            CallRingAnnouncer node = Announcer(kit, half);
            await Measure($"announcer pass, {count} ringing calls, half the callees on this node (one of two nodes)", 20, async () => await node.PassAsync(Ct));
            output.WriteLine($"  hints sent to local connections: {half.Sent / 20.0:F0} per pass");

            fixture.Clock.Advance(TimeSpan.FromSeconds(31));
            await Measure($"claimed ring pass, {count} deadlines passed (ring out + cards)", 1, async () => await kit.Ring.PassAsync(null, kit.Transitions, Ct));
            all.Sent = 0;
            await Measure($"announcer pass after the ring-out, every callee on this node ({count} stops)", 1, async () => await one.PassAsync(Ct));
            output.WriteLine($"  stops sent: {all.Sent}; rows remembered after: {one.Remembered}");
        }
    }

    /// <summary>
    /// <paramref name="count"/> ended calls with two rows each, cloned set-based from one ended call (a bench's own seeding,
    /// not a path of the product).
    /// </summary>
    private async Task HistoryAsync(CallJobsKit kit, int count)
    {
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot template = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        await kit.Transitions.RunAsync(template.CallId, _ => new CallCancelEvent(people[0]), Ct);
        long started = Stopwatch.GetTimestamp();
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(
            """
            SET NOCOUNT ON;
            DECLARE @callCols nvarchar(max) = (SELECT STRING_AGG(QUOTENAME(name), ',') FROM sys.columns
                WHERE object_id = OBJECT_ID('dbo.calls') AND name NOT IN ('id', 'start_request_id', 'room_name', 'card_message_id') AND is_computed = 0);
            DECLARE @partCols nvarchar(max) = (SELECT STRING_AGG(QUOTENAME(name), ',') FROM sys.columns
                WHERE object_id = OBJECT_ID('dbo.call_participants') AND name NOT IN ('call_id', 'seat_request_id') AND is_computed = 0);
            CREATE TABLE #ids (id uniqueidentifier NOT NULL PRIMARY KEY);
            INSERT INTO #ids (id) SELECT TOP (@n) NEWID() FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            DECLARE @sql nvarchar(max) =
                N'INSERT INTO dbo.calls (id, room_name, ' + @callCols + N') SELECT i.id, CONCAT(N''bench-'', i.id), ' + @callCols + N' FROM #ids AS i CROSS JOIN (SELECT * FROM dbo.calls WHERE id = @t) AS c;' +
                N'INSERT INTO dbo.call_participants (call_id, ' + @partCols + N') SELECT i.id, ' + @partCols + N' FROM #ids AS i CROSS JOIN (SELECT * FROM dbo.call_participants WHERE call_id = @t) AS p;';
            EXEC sp_executesql @sql, N'@t uniqueidentifier', @t = @template;
            UPDATE STATISTICS dbo.calls;
            UPDATE STATISTICS dbo.call_participants;
            SELECT COUNT(*) FROM dbo.calls;
            """,
            connection);
        command.CommandTimeout = 600;
        command.Parameters.AddWithValue("@n", count);
        command.Parameters.AddWithValue("@template", template.CallId);
        object? total = await command.ExecuteScalarAsync(Ct);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"history: {count} ended calls cloned in {Stopwatch.GetElapsedTime(started).TotalSeconds:F0} s; calls table holds {total} rows"));
    }

    /// <summary>The cached plan of this database's statement whose text contains <paramref name="marker"/>: its operators and the last execution's reads.</summary>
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

    private CallRingAnnouncer Announcer(CallJobsKit kit, ICallLocalHints local) =>
        new(local, () => kit.Store, static () => false, fixture.Clock, null, NullLogger.Instance);

    private async Task<Guid[]> SeedAsync(CallJobsKit kit, int count)
    {
        Guid caller = (await fixture.CreateUsersAsync(1, "ringcaller-" + Guid.NewGuid().ToString("N")[..6], Ct))[0];
        Guid callerSession = await kit.SessionAsync(caller, Ct);
        Guid[] callees = await fixture.CreateUsersAsync(count, "ringcallee-" + Guid.NewGuid().ToString("N")[..6] + "-", Ct);
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            Guid conversation = await fixture.CreateConversationAsync(Ct);
            await kit.ExecAsync(
                "INSERT INTO dbo.conversation_members (conversation_id, user_id, role, last_read_seq, visible_from_seq, mention_count, muted, notify_level, joined_at) VALUES (@c, @a, 0, 0, 1, 0, 0, 0, SYSUTCDATETIME()), (@c, @b, 0, 0, 1, 0, 0, 0, SYSUTCDATETIME());",
                Ct,
                ("@c", conversation),
                ("@a", caller),
                ("@b", callees[i]));
            await kit.RingAsync(conversation, CallKind.Direct, [caller, callees[i]], [callerSession, Guid.Empty], Ct);
        }

        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"seeded {count} ringing direct calls in {Stopwatch.GetElapsedTime(started).TotalSeconds:F0} s"));
        return callees;
    }

    private async Task RingMinuteAsync(CallJobsKit kit, int nodes)
    {
        IJobQueue jobs = kit.Get<IJobQueue>();
        CallJobsMetrics metrics = kit.Get<CallJobsMetrics>();
        var chains = new List<CallJobChain>();
        var announcers = new List<CallRingAnnouncer>();
        for (int i = 0; i < nodes; i++)
        {
            var node = new Node("ringbench-" + nodes.ToString(CultureInfo.InvariantCulture) + "-" + i.ToString(CultureInfo.InvariantCulture));
            chains.Add(new CallJobChain(kit.Ring, jobs, node, fixture.Clock, metrics, NullLogger.Instance));
            announcers.Add(Announcer(kit, new CountingLocal(static _ => true)));
        }

        (long reads, long cpu, long execs) before = await TotalsAsync();
        for (int second = 0; second < 60; second++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            foreach (CallJobChain chain in chains)
            {
                await chain.TickAsync(Ct);
            }
        }

        (long reads, long cpu, long execs) chained = await TotalsAsync();

        // Each node's announcer: one pass every 3 s, with connections on the node.
        for (int pass = 0; pass < 20; pass++)
        {
            foreach (CallRingAnnouncer announcer in announcers)
            {
                await announcer.PassAsync(Ct);
            }
        }

        (long reads, long cpu, long execs) after = await TotalsAsync();
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"ring chain, idle cluster of {nodes} api node(s), one simulated minute: {chained.execs - before.execs} statements, {chained.reads - before.reads} logical reads, {(chained.cpu - before.cpu) / 1000.0:F1} ms server CPU"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"announcers, idle cluster of {nodes} api node(s) with connections, one minute (20 passes each): {after.execs - chained.execs} statements, {after.reads - chained.reads} logical reads, {(after.cpu - chained.cpu) / 1000.0:F1} ms server CPU"));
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
            $"{name}: n={count} p50 {samples[count / 2]:F2} ms max {samples[^1]:F2} ms | per run: {(after.reads - before.reads) / (double)count:F1} logical reads, {(after.cpu - before.cpu) / (double)count:F0} us server CPU, {(after.execs - before.execs) / (double)count:F1} statements"));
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

    /// <summary>The node's delivery as the announcer sees it: who is connected, and a count of the hints (no socket).</summary>
    private sealed class CountingLocal(Func<Guid, bool> connected) : ICallLocalHints
    {
        public int Sent { get; set; }

        public int ConnectedUsers => 1;

        public bool IsConnected(Guid userId) => connected(userId);

        public int TellLocal(CallSnapshot snapshot, CallSeat seat, DateTime now)
        {
            if (!CallHintPublisher.Announced(snapshot) || CallHintPublisher.RingOver(snapshot, seat, now))
            {
                return 0;
            }

            Sent++;
            return 1;
        }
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
