using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Hosting;
using Yanki.IntegrationTests.Data;
using Yanki.Server.CallJobs;

namespace Yanki.IntegrationTests.Calls;

/// <summary>
/// M5 (m5-integration-merge): what the call chains leave in <c>jobs</c>. A chain is one row however many passes it runs,
/// and a node with no media node configured holds no row and runs no pass while no call is ringing or live, yet still
/// brings a call left ringing to its end first. Its own database: the rest depends on no other test's call being live.
/// </summary>
public sealed class CallJobsRowTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task A_thousand_passes_of_each_chain_leave_one_row_per_chain()
    {
        await using var kit = new CallJobsKit(fixture);
        CallJobChain[] chains = Chains(kit, "rows-a");

        // Each step is a reconciliation interval, so both chains are due and run one pass each.
        for (int step = 1; step <= 1_000; step++)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(CallReconcilePass.IntervalSeconds));
            foreach (CallJobChain chain in chains)
            {
                Assert.True(await chain.TickAsync(Ct), $"step {step}: {chain.Pass.Name} ran its pass");
            }

            if (step % 100 == 0)
            {
                Assert.Equal((1, 1), (await RowsAsync(CallRingPass.Type), await RowsAsync(CallReconcilePass.Type)));
            }
        }

        // The one row of each chain took every claim: a thousand passes, nothing completed, nothing dead.
        Assert.Equal(1_000, await ScalarAsync("SELECT MIN(attempts) FROM dbo.jobs WHERE type IN (@ring, @reconcile) AND state = 0;"));
    }

    [RequiresSqlServerFact]
    public async Task Without_a_media_node_the_chains_rest_but_first_ring_out_a_call_left_ringing()
    {
        await using var kit = new CallJobsKit(fixture, mediaNodes: false);
        Assert.False(kit.Get<CallJobsGate>().MediaConfigured);
        CallJobChain[] chains = [.. Chains(kit, "rest-a"), .. Chains(kit, "rest-b")];

        // No call: three minutes of ticks on two nodes run no pass and leave no row.
        await TickAsync(chains, TimeSpan.FromMinutes(3), ranAny: false);
        Assert.Equal((0, 0), (await RowsAsync(CallRingPass.Type), await RowsAsync(CallReconcilePass.Type)));

        // A call left ringing from before the media node was taken out of the configuration: the chains wake at the
        // gate's next check, announce it and ring it out at its deadline.
        (Guid conversation, Guid[] people, Guid[] sessions) = await kit.ConversationAsync(2, Ct);
        CallSnapshot call = await kit.RingAsync(conversation, CallKind.Direct, people, sessions, Ct);
        TimeSpan waited = TimeSpan.Zero;
        while ((await kit.Store.ReadAsync(call.CallId, Ct))!.IsLive && waited < TimeSpan.FromMinutes(3))
        {
            waited += await TickAsync(chains, TimeSpan.FromSeconds(1), ranAny: null);
        }

        CallSnapshot ended = (await kit.Store.ReadAsync(call.CallId, Ct))!;
        Assert.Equal((CallState.Ended, CallOutcome.Missed), (ended.State, ended.Outcome));
        Assert.Contains(kit.Hints.Announced, a => a.CallId == call.CallId);
        Assert.True(waited <= CallJobsGate.CheckInterval + TimeSpan.FromSeconds(30 + CallRingPass.IntervalSeconds + 2), $"rung out after {waited}");

        // Then they rest again: the gate's next check, then the first check at which each row has been due for
        // AbandonedAfter (the reconciliation's row is due up to 30 s after the last pass), and the rows stay gone.
        TimeSpan restBound = CallJobsGate.CheckInterval * 2 + CallJobChain.AbandonedAfter + TimeSpan.FromSeconds(CallReconcilePass.IntervalSeconds + 1);
        await TickAsync(chains, restBound, ranAny: null);
        Assert.Equal((0, 0), (await RowsAsync(CallRingPass.Type), await RowsAsync(CallReconcilePass.Type)));
        await TickAsync(chains, TimeSpan.FromMinutes(2), ranAny: false);
        Assert.Equal((0, 0), (await RowsAsync(CallRingPass.Type), await RowsAsync(CallReconcilePass.Type)));
    }

    [RequiresSqlServerFact]
    public async Task A_resting_node_leaves_alone_the_rows_a_node_with_a_media_node_keeps()
    {
        // A rolling restart that adds a media node: one node already has it, the other does not yet and rests.
        await using var kit = new CallJobsKit(fixture);
        Assert.True(kit.Get<CallJobsGate>().MediaConfigured);
        using var restingGate = new CallJobsGate(
            Options.Create(new MediaOptions { Nodes = [] }), kit.Store, fixture.Clock, NullLogger<CallJobsGate>.Instance);
        CallJobChain[] keeping = Chains(kit, "mixed-media");
        CallJobChain[] resting = Chains(kit, "mixed-none", restingGate);

        await TickAsync(keeping, TimeSpan.FromSeconds(CallReconcilePass.IntervalSeconds), ranAny: null);
        string?[] rows = [await RowIdAsync(CallRingPass.Type), await RowIdAsync(CallReconcilePass.Type)];

        // Three of the resting node's checks: it runs no pass, and each chain stays the one row the other node keeps (the
        // reconciliation's row carries its ghost list from pass to pass).
        await TickAsync([.. keeping, .. resting], TimeSpan.FromMinutes(3), ranAny: null);
        string?[] after = [await RowIdAsync(CallRingPass.Type), await RowIdAsync(CallReconcilePass.Type)];
        Assert.Equal(rows, after);
        Assert.Equal((1, 1), (await RowsAsync(CallRingPass.Type), await RowsAsync(CallReconcilePass.Type)));
        foreach (CallJobChain chain in resting)
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(await chain.TickAsync(Ct), $"{chain.Pass.Name} ran a pass at rest");
        }
    }

    private static CallJobChain[] Chains(CallJobsKit kit, string nodeId, CallJobsGate? gate = null)
    {
        IJobQueue jobs = kit.Get<IJobQueue>();
        CallJobsMetrics metrics = kit.Get<CallJobsMetrics>();
        gate ??= kit.Get<CallJobsGate>();
        var node = new Node(nodeId);
        return
        [
            new CallJobChain(kit.Ring, jobs, node, kit.Fixture.Clock, metrics, NullLogger.Instance, gate),
            new CallJobChain(kit.Reconcile, jobs, node, kit.Fixture.Clock, metrics, NullLogger.Instance, gate),
        ];
    }

    /// <summary>Ticks every chain once a second for <paramref name="span"/>; <paramref name="ranAny"/> false: no pass may run.</summary>
    private async Task<TimeSpan> TickAsync(CallJobChain[] chains, TimeSpan span, bool? ranAny)
    {
        for (TimeSpan t = TimeSpan.Zero; t < span; t += TimeSpan.FromSeconds(1))
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            foreach (CallJobChain chain in chains)
            {
                bool ran = await chain.TickAsync(Ct);
                if (ranAny == false)
                {
                    Assert.False(ran, $"{chain.Pass.Name} ran a pass at rest");
                }
            }
        }

        return span;
    }

    private Task<int> RowsAsync(string type) =>
        fixture.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.jobs WHERE type = @t;", Ct, new SqlParameter("@t", type));

    private Task<string?> RowIdAsync(string type) =>
        fixture.ScalarAsync<string>("SELECT CONVERT(nvarchar(36), id) FROM dbo.jobs WHERE type = @t;", Ct, new SqlParameter("@t", type));

    private Task<int> ScalarAsync(string sql) =>
        fixture.ScalarAsync<int>(sql, Ct, new SqlParameter("@ring", CallRingPass.Type), new SqlParameter("@reconcile", CallReconcilePass.Type));

    private sealed class Node(string id) : INodeInfo
    {
        public string NodeId => id;

        public NodeRole Roles => NodeRole.Api;

        public string Version => "test";

        public string HostName => "test-host";

        public DateTimeOffset StartedAt => DateTimeOffset.UnixEpoch;
    }
}
