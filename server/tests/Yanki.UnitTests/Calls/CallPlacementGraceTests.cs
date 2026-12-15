using Yanki.Server.CallJobs;

namespace Yanki.UnitTests.Calls;

/// <summary>
/// M5 (m5-calls-move-grace, P46): the window after a placement change is bounded on both sides, so a stamp written by an
/// api node whose clock runs ahead protects absent seats no longer than the window allows.
/// </summary>
public sealed class CallPlacementGraceTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, true)]
    [InlineData(-44, true)]
    [InlineData(-45, false)]
    [InlineData(44, true)]
    [InlineData(45, false)]
    [InlineData(600, false)]
    public void A_call_settles_only_within_the_grace_of_its_last_move_on_either_side(int? movedSecondsFromNow, bool settling)
    {
        DateTime? moved = movedSecondsFromNow is { } s ? Now.AddSeconds(s) : null;
        Assert.Equal(settling, CallReconcilePass.Settling(moved, Now));
    }
}
