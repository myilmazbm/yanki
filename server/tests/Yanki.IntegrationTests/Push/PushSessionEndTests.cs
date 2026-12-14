using System.Security.Cryptography;
using Yanki.Core.Push;
using Yanki.Core.Sessions;
using Yanki.Data.Push;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.Sessions;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (T15 b): a subscription ends with its session, whichever way the session ends: a sign-out and an administrator's
/// revocation of one session (<see cref="ISessionRevoker.RevokeSessionAsync"/>), an administrator's "every session" and a
/// directory that disables the account (<see cref="ISessionRevoker.RevokeUserSessionsAsync"/>). An expired session's
/// subscription is never read (M5SchemaTests). LocalDB.
/// </summary>
public sealed class PushSessionEndTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly string Run = Guid.NewGuid().ToString("N");

    [RequiresSqlServerFact]
    public async Task Every_way_a_session_ends_removes_its_subscriptions_and_only_those()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        var store = new SqlPushSubscriptionStore(parts.Connections);
        Guid[] users = await fixture.CreateUsersAsync(2, "push-end-", ct);
        Guid shared = (await parts.IssueAsync(users[0], ct)).SessionId;
        Guid phone = (await parts.IssueAsync(users[0], ct)).SessionId;
        Guid laptop = (await parts.IssueAsync(users[0], ct)).SessionId;
        Guid other = (await parts.IssueAsync(users[1], ct)).SessionId;
        DateTime now = parts.Clock.GetUtcNow().UtcDateTime;
        foreach ((Guid user, Guid session, string name) in new[] { (users[0], shared, "shared"), (users[0], phone, "phone"), (users[0], laptop, "laptop"), (users[1], other, "other") })
        {
            Assert.Equal(PushSubscriptionPut.Created, await store.PutAsync(Subscription(user, session, name, now), ct));
        }

        // A sign-out on the shared computer (or an administrator's revocation of that one session).
        Assert.True(await parts.Revoker.RevokeSessionAsync(shared, SessionRevocationReason.SignOut, ct));
        Assert.Equal(["laptop", "phone"], await EndpointsAsync(users[0], ct));

        // The same browser, signed in again by someone else: the address is new to the server.
        Guid next = (await parts.IssueAsync(users[1], ct)).SessionId;
        Assert.Equal(PushSubscriptionPut.Created, await store.PutAsync(Subscription(users[1], next, "shared", now), ct));

        // Every session of the person (an administrator's revocation, or the directory disabling the account).
        Assert.Equal(2, await parts.Revoker.RevokeUserSessionsAsync(users[0], SessionRevocationReason.UserDisabled, ct));
        Assert.Empty(await EndpointsAsync(users[0], ct));
        Assert.Equal(["other", "shared"], await EndpointsAsync(users[1], ct));
    }

    [RequiresSqlServerFact]
    public async Task Replacing_the_key_needs_confirmation_and_removes_every_subscription()
    {
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        var store = new SqlPushSubscriptionStore(parts.Connections);
        Guid user = (await fixture.CreateUsersAsync(1, "push-key-", ct))[0];
        Guid session = (await parts.IssueAsync(user, ct)).SessionId;
        var keys = new Yanki.Push.Sender.FakeWebPushKeyStore(empty: true);
        var administration = new Yanki.Push.Keys.WebPushKeyAdministration(keys, parts.Connections, Microsoft.Extensions.Logging.Abstractions.NullLogger<Yanki.Push.Keys.WebPushKeyAdministration>.Instance);

        (Yanki.Push.Keys.WebPushKeyResult first, byte[]? firstKey, _) = await administration.GenerateAsync(replace: false, ct);
        Assert.Equal(Yanki.Push.Keys.WebPushKeyResult.Created, first);
        await store.PutAsync(Subscription(user, session, "key", parts.Clock.GetUtcNow().UtcDateTime), ct);

        // Without the confirming switch nothing changes.
        Assert.Equal(Yanki.Push.Keys.WebPushKeyResult.ConfirmationRequired, (await administration.GenerateAsync(replace: false, ct)).Result);
        Assert.Equal(firstKey, await keys.GetPublicKeyAsync(ct));
        Assert.Equal(["key"], await EndpointsAsync(user, ct));

        (Yanki.Push.Keys.WebPushKeyResult replaced, byte[]? secondKey, int removed) = await administration.GenerateAsync(replace: true, ct);
        Assert.Equal(Yanki.Push.Keys.WebPushKeyResult.Replaced, replaced);
        Assert.NotEqual(firstKey, secondKey);
        Assert.True(removed >= 1);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM web_push_subscriptions;", ct));
    }

    private async Task<string[]> EndpointsAsync(Guid user, CancellationToken ct)
    {
        await using var connection = await fixture.OpenAsync(ct);
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(
            "SELECT endpoint FROM web_push_subscriptions WHERE user_id = @u ORDER BY endpoint;", connection);
        command.Parameters.AddWithValue("@u", user);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0)[(reader.GetString(0).LastIndexOf('/') + 1)..]);
        }

        return [.. names];
    }

    private static PushSubscriptionRegistration Subscription(Guid user, Guid session, string name, DateTime now)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ECParameters q = key.ExportParameters(false);
        return new PushSubscriptionRegistration(user, session, "https://fcm.googleapis.com/fcm/send/" + Run + "/" + name, [4, .. q.Q.X!, .. q.Q.Y!], RandomNumberGenerator.GetBytes(16), now);
    }
}
