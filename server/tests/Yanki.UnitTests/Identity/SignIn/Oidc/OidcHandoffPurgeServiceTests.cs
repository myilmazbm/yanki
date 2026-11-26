using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Domain;
using Yanki.Identity.Handoff;
using Yanki.Identity.SignIn.Oidc;

namespace Yanki.UnitTests.Identity.SignIn.Oidc;

/// <summary>Expired hand-over codes are purged on the configured interval, and a failed purge does not stop the schedule.</summary>
public sealed class OidcHandoffPurgeServiceTests
{
    [Fact]
    public async Task Expired_codes_are_purged_every_interval_even_after_a_failure()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new CountingStore { FailFirst = true };
        var options = Options.Create(new OidcOptions { HandoffPurgeInterval = TimeSpan.FromMinutes(5) });
        using var service = new OidcHandoffPurgeService(store, options, clock, NullLogger<OidcHandoffPurgeService>.Instance);

        await service.StartAsync(CancellationToken.None);
        Assert.Equal(0, store.Purges);

        // ExecuteAsync runs on the thread pool, so the timer may start a little after StartAsync returns:
        // advance in whole intervals until three purges ran (the first of which failed).
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (store.Purges < 3)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20, timeout.Token);
        }

        await service.StopAsync(CancellationToken.None);
        Assert.True(store.Purges >= 3);
    }

    private sealed class CountingStore : ISignInHandoffStore
    {
        private int _purges;

        public bool FailFirst { get; set; }

        public int Purges => Volatile.Read(ref _purges);

        public ValueTask<string> CreateAsync(Guid userId, SessionAuthMethod authMethod, string clientBinding, TimeSpan lifetime, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<SignInHandoffRedemption?> RedeemAsync(string code, string clientBinding, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<int> PurgeExpiredAsync(CancellationToken cancellationToken)
        {
            int count = Interlocked.Increment(ref _purges);
            if (count == 1 && FailFirst)
            {
                throw new InvalidOperationException("SQL briefly unavailable.");
            }

            return ValueTask.FromResult(0);
        }
    }
}
