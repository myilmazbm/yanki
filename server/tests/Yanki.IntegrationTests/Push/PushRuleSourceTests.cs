using Yanki.Core.Calls;
using Yanki.Core.Domain;
using Yanki.Data;
using Yanki.IntegrationTests.Calls;
using Yanki.IntegrationTests.Data;
using Yanki.Push.Rule;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (P20, m5-calls-jobs-finish): the push rule never hears of a call that was never placed. Its two call sources, the
/// ringing rows it turns into "incoming call" and the rows it reads again to turn a MISSED one into "missed call", leave
/// out a call whose room has no placement (its start is placing it, or died before).
/// </summary>
public sealed class PushRuleSourceTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Ct => CancellationToken.None;

    [RequiresSqlServerFact]
    public async Task A_call_never_placed_is_neither_an_incoming_nor_a_missed_call()
    {
        await using var kit = new CallJobsKit(fixture);
        (Guid first, Guid[] people1, Guid[] sessions1) = await kit.ConversationAsync(2, Ct);
        (Guid second, Guid[] people2, Guid[] sessions2) = await kit.ConversationAsync(2, Ct);
        await SubscribeAsync(kit, people1[1], sessions1[1]);
        await SubscribeAsync(kit, people2[1], sessions2[1]);
        CallSnapshot placed = await kit.RingAsync(first, CallKind.Direct, people1, sessions1, Ct);
        CallSnapshot unplaced = await kit.RingAsync(second, CallKind.Direct, people2, sessions2, Ct, place: false);
        var source = new SqlPushRuleSource(fixture.Resolve<SqlConnectionSource>());

        // Incoming: only the placed call's ringing row.
        IReadOnlyList<RingingRow> ringing = await source.ReadRingingAsync(Ct);
        Assert.Contains(ringing, r => r.CallId == placed.CallId && r.UserId == people1[1]);
        Assert.DoesNotContain(ringing, r => r.CallId == unplaced.CallId);

        // Missed: both rows missed by the deadline; only the placed call's row is read back.
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        await kit.Ring.PassAsync(null, kit.Transitions, Ct);
        Assert.Equal(CallParticipantState.Missed, (await kit.Store.ReadAsync(unplaced.CallId, Ct))!.SeatOf(people2[1])!.State);
        IReadOnlyList<ParticipantNow> rows = await source.ReadParticipantsAsync([(placed.CallId, people1[1]), (unplaced.CallId, people2[1])], Ct);
        ParticipantNow row = Assert.Single(rows);
        Assert.Equal((placed.CallId, CallParticipantState.Missed), (row.CallId, row.State));
    }

    private static Task SubscribeAsync(CallJobsKit kit, Guid user, Guid session) =>
        kit.ExecAsync(
            "INSERT INTO dbo.web_push_subscriptions (id, user_id, session_id, endpoint, p256dh, auth, registered_at) VALUES (NEWID(), @u, @s, @e, @k, @a, SYSUTCDATETIME());",
            Ct,
            ("@u", user),
            ("@s", session),
            ("@e", "https://push.corp.example/" + Guid.NewGuid().ToString("N")),
            ("@k", new byte[65]),
            ("@a", new byte[16]));
}
