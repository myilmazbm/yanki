using Microsoft.Extensions.Time.Testing;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.UnitTests.Identity.SignIn.Oidc;

/// <summary>A state is consumed once; expired entries are swept, but a full map is not walked on every call.</summary>
public sealed class OidcStateReplayGuardTests
{
    [Fact]
    public void A_state_is_consumed_once_and_expired_entries_are_swept_at_most_once_per_interval()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var guard = new OidcStateReplayGuard(clock);

        Assert.True(guard.TryConsume("first", clock.GetUtcNow().AddMinutes(10)));
        Assert.False(guard.TryConsume("first", clock.GetUtcNow().AddMinutes(10)));

        // Reaching the threshold while filling sweeps once (nothing has expired yet) and starts the interval.
        Fill(guard, "a", 1100, clock.GetUtcNow().AddSeconds(1));
        clock.Advance(OidcStateReplayGuard.SweepInterval + TimeSpan.FromSeconds(2));

        // Over the threshold with expired entries and the interval over: this call sweeps them.
        Assert.True(guard.TryConsume("after-sweep", clock.GetUtcNow().AddMinutes(10)));
        Assert.Equal(2, guard.Count);

        // Inside the interval a full map of expired entries is left alone.
        Fill(guard, "b", 1100, clock.GetUtcNow().AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(guard.TryConsume("inside-interval", clock.GetUtcNow().AddMinutes(10)));
        Assert.Equal(1103, guard.Count);

        // Once the interval has passed the next call sweeps again; live entries stay.
        clock.Advance(OidcStateReplayGuard.SweepInterval);
        Assert.True(guard.TryConsume("next-interval", clock.GetUtcNow().AddMinutes(10)));
        Assert.Equal(4, guard.Count);
        Assert.False(guard.TryConsume("after-sweep", clock.GetUtcNow().AddMinutes(10)));
    }

    private static void Fill(OidcStateReplayGuard guard, string prefix, int count, DateTimeOffset expiresAt)
    {
        for (int i = 0; i < count; i++)
        {
            Assert.True(guard.TryConsume(prefix + i, expiresAt));
        }
    }
}
