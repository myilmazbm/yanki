using Yanki.Seed;

namespace Yanki.LoadTools.Tests;

/// <summary>The 10 s rule of §1.3 item 4 as the audit applies it: only in-scope arrivals count, per kill.</summary>
public sealed class AuditScopeTests
{
    [Fact]
    public void An_exempt_arrival_is_not_late_but_a_late_arrival_in_scope_fails_the_kill_that_set_its_clock()
    {
        Guid conversation = Guid.NewGuid();
        Guid user = Guid.NewGuid();
        Guid onTime = Guid.CreateVersion7();
        Guid late = Guid.CreateVersion7();
        DateTime kill = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        DateTime created = kill.AddSeconds(-0.5);
        long[] paths = [1, 0, 0, 0, 0, 0, 1, 0];
        var ledger = new Ledger(
            LedgerAudit.Format,
            "run",
            kill.AddMinutes(-1),
            kill.AddMinutes(1),
            [new LedgerClient(0, user, true, [new LedgerConversation(conversation, 0, 2, null)])],
            [
                // Its only late arrival is exempt (a reconnected client outside its resume set): within the rule.
                new LedgerMessage(conversation, 1, onTime, created, kill.AddSeconds(14), paths, kill.AddSeconds(2), kill.AddSeconds(14), 1),
                // Its in-scope last arrival is after t_kill + 10 s: late, and the kill's.
                new LedgerMessage(conversation, 2, late, created, kill.AddSeconds(11), paths, kill.AddSeconds(11), kill.AddSeconds(3), 1),
            ]);
        var sql = new List<LedgerAudit.SqlMessage> { new(conversation, 1, onTime, created), new(conversation, 2, late, created) };
        var members = new Dictionary<Guid, List<(Guid User, long VisibleFrom)>> { [conversation] = [(user, 1)] };

        AuditResult result = LedgerAudit.Compare(ledger, sql, members, new AuditOptions(TimeSpan.Zero, TimeSpan.FromSeconds(10), [kill], null, null), DateTime.MinValue);

        Assert.Equal(1, result.DeadlineViolations);
        Assert.Equal(1, result.Kills.Single().DeadlineViolations);
        Assert.Equal(2, result.ExemptArrivals);
        Assert.Equal(2, result.Kills.Single().LastSecondMessages);
    }
}
