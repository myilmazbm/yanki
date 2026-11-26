using Yanki.Core.Domain;
using Yanki.Data;
using Yanki.Identity.Handoff;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Foundation;

/// <summary>The one-time hand-over code of decision K3: once, in time, for the client it is bound to.</summary>
public sealed class SignInHandoffStoreTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    [RequiresSqlServerFact]
    public async Task A_code_works_once_only_in_time_and_only_for_its_client()
    {
        CancellationToken ct = CancellationToken.None;
        var store = new SqlSignInHandoffStore(fixture.Resolve<SqlConnectionSource>(), fixture.Clock);
        Guid userId = (await fixture.CreateUsersAsync(1, "handoff", ct))[0];

        string code = await store.CreateAsync(userId, SessionAuthMethod.Oidc, "challenge-a", Lifetime, ct);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sign_in_handoffs WHERE code_hash <> @code;", ct, new Microsoft.Data.SqlClient.SqlParameter("@code", code)));

        Assert.Equal(new SignInHandoffRedemption(userId, SessionAuthMethod.Oidc), await store.RedeemAsync(code, "challenge-a", ct));
        Assert.Null(await store.RedeemAsync(code, "challenge-a", ct));

        // Wrong client: refused, and the code is burnt for the right one too.
        string intercepted = await store.CreateAsync(userId, SessionAuthMethod.Oidc, "challenge-b", Lifetime, ct);
        Assert.Null(await store.RedeemAsync(intercepted, "challenge-x", ct));
        Assert.Null(await store.RedeemAsync(intercepted, "challenge-b", ct));

        string late = await store.CreateAsync(userId, SessionAuthMethod.Oidc, "challenge-c", Lifetime, ct);
        fixture.Clock.Advance(Lifetime + TimeSpan.FromSeconds(1));
        Assert.Null(await store.RedeemAsync(late, "challenge-c", ct));
        Assert.True(await store.PurgeExpiredAsync(ct) >= 3);
        Assert.Null(await store.RedeemAsync("never-issued", "challenge-a", ct));
    }
}
