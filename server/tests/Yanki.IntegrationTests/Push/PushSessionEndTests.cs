using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Push;
using Yanki.Core.Sessions;
using Yanki.Data.Push;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.Sessions;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// M5 (T15 b, P25): a subscription ends with its session, in the revocation's own transaction, whichever way the session
/// ends: a sign-out and an administrator's revocation of one session (<see cref="ISessionRevoker.RevokeSessionAsync"/>),
/// an administrator's "every session" and a directory that disables the account
/// (<see cref="ISessionRevoker.RevokeUserSessionsAsync"/>); the administrator's two and the directory's also through their
/// own call sites in the binary's composition (the sign-out is the flow's). An expired session's subscription is never
/// read (M5SchemaTests). LocalDB.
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
    public async Task The_administrators_two_revocations_and_the_directorys_take_the_subscriptions_with_them()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        CancellationToken ct = cts.Token;
        await using PushTestNode node = await PushTestNode.StartAsync(fixture, "api", pushOn: true, new Yanki.Push.Sender.FakePushService(), new Yanki.Push.Sender.FakeWebPushKeyStore());
        Guid[] users = await fixture.CreateUsersAsync(3, "push-admin-end-", ct);
        (Guid admin, Guid person, Guid disabled) = (users[0], users[1], users[2]);
        await PushTestNode.ExecuteAsync(fixture, "UPDATE users SET is_org_admin = 1 WHERE id = @id;", ct, new SqlParameter("@id", admin));
        using HttpClient administrator = node.Http((await node.IssueAsync(admin, ct)).Token);

        Guid laptop = await SubscribeAsync(node, person, "admin-laptop", ct);
        Guid phone = await SubscribeAsync(node, person, "admin-phone", ct);
        Guid tablet = await SubscribeAsync(node, person, "admin-tablet", ct);
        await SubscribeAsync(node, disabled, "directory", ct);

        // An administrator ends one session: its subscription goes, the others stay.
        using (HttpResponseMessage one = await administrator.DeleteAsync(new Uri($"/api/v1/admin/sessions/{laptop:D}", UriKind.Relative), ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, one.StatusCode);
        }

        Assert.Equal(["admin-phone", "admin-tablet"], await EndpointsAsync(person, ct));

        // An administrator ends every session of the person.
        using (HttpResponseMessage all = await administrator.DeleteAsync(new Uri($"/api/v1/admin/users/{person:D}/sessions", UriKind.Relative), ct))
        {
            Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        }

        Assert.Empty(await EndpointsAsync(person, ct));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM web_push_subscriptions WHERE session_id IN (@a, @b);", ct, new SqlParameter("@a", phone), new SqlParameter("@b", tablet)));

        // The directory disables an account.
        Assert.Equal(1, await node.App.Services.GetRequiredService<Yanki.Identity.Directory.DirectorySessionRevocation>().RevokeAsync([disabled], ct));
        Assert.Empty(await EndpointsAsync(disabled, ct));
    }

    [RequiresSqlServerFact]
    public async Task A_put_that_meets_a_revocation_never_leaves_a_row_behind()
    {
        // The put reads its session with a lock held to its end (P25): a revocation that comes while a put's transaction is
        // open waits for it and then deletes its row; a put after the revocation answers that the session is gone.
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        var store = new SqlPushSubscriptionStore(parts.Connections);
        Guid user = (await fixture.CreateUsersAsync(1, "push-race-", ct))[0];
        Guid session = (await parts.IssueAsync(user, ct)).SessionId;
        DateTime now = parts.Clock.GetUtcNow().UtcDateTime;

        await using SqlConnection put = await fixture.OpenAsync(ct);
        await using SqlTransaction open = (SqlTransaction)await put.BeginTransactionAsync(ct);
        // The store's own put, run inside a transaction the test keeps open (its inner COMMIT only ends the nesting).
        await using (var hold = new SqlCommand(SqlPushSubscriptionStore.PutSql, put, open))
        {
            PushSubscriptionRegistration r = Subscription(user, session, "race", now);
            hold.Parameters.AddWithValue("@id", Guid.NewGuid());
            hold.Parameters.AddWithValue("@session", session);
            hold.Parameters.AddWithValue("@user", user);
            PushSql.AddEndpoint(hold, r.Endpoint);
            hold.Parameters.Add("@p256dh", System.Data.SqlDbType.Binary, 65).Value = r.P256dh;
            hold.Parameters.Add("@auth", System.Data.SqlDbType.Binary, 16).Value = r.Auth;
            hold.Parameters.Add("@now", System.Data.SqlDbType.DateTime2).Value = now;
            Assert.Equal((byte)PushSubscriptionPut.Created, (byte)(await hold.ExecuteScalarAsync(ct))!);
        }

        Task<bool> revocation = parts.Revoker.RevokeSessionAsync(session, SessionRevocationReason.Administrator, ct).AsTask();
        await Task.Delay(500, ct);
        Assert.False(revocation.IsCompleted);
        await open.CommitAsync(ct);
        Assert.True(await revocation);
        Assert.Empty(await EndpointsAsync(user, ct));
        Assert.Equal(PushSubscriptionPut.SessionGone, await store.PutAsync(Subscription(user, session, "race", now), ct));
    }

    [RequiresSqlServerFact]
    public async Task A_put_that_meets_a_device_hand_over_never_leaves_the_earlier_persons_row_behind()
    {
        // The hand-over locks the earlier person's sessions as a revocation does (P25). A put that has read its session
        // and not yet written its row is held at its write (a third transaction holds the endpoint's key range); the
        // hand-over then waits for that put instead of deleting first and detaching after the put's commit.
        CancellationToken ct = CancellationToken.None;
        var parts = new SessionParts(fixture.ConnectionString);
        var store = new SqlPushSubscriptionStore(parts.Connections);
        var devices = new SqlDeviceRegistry(parts.Connections);
        Guid[] users = await fixture.CreateUsersAsync(2, "push-hand-over-", ct);
        Guid earlier = (await parts.IssueAsync(users[0], ct)).SessionId;
        Guid later = (await parts.IssueAsync(users[1], ct)).SessionId;
        DateTime now = parts.Clock.GetUtcNow().UtcDateTime;
        Guid device = Guid.NewGuid();
        Assert.Equal(DeviceRegistrationResult.Created, await devices.RegisterAsync(Registration(device, users[0], earlier, now), ct));
        PushSubscriptionRegistration subscription = Subscription(users[0], earlier, "hand-over", now);

        await using SqlConnection blocker = await fixture.OpenAsync(ct);
        await using SqlTransaction range = (SqlTransaction)await blocker.BeginTransactionAsync(ct);
        await using (var hold = new SqlCommand(
            $"SELECT COUNT(*) FROM web_push_subscriptions WITH (UPDLOCK, SERIALIZABLE) WHERE endpoint_hash = {PushSql.EndpointHash};", blocker, range))
        {
            PushSql.AddEndpoint(hold, subscription.Endpoint);
            Assert.Equal(0, (int)(await hold.ExecuteScalarAsync(ct))!);
        }

        Task<PushSubscriptionPut> put = store.PutAsync(subscription, ct);
        await Task.Delay(300, ct);
        Task<DeviceRegistrationResult> handOver = devices.RegisterAsync(Registration(device, users[1], later, now), ct);
        await Task.Delay(500, ct);
        Assert.False(put.IsCompleted);
        Assert.False(handOver.IsCompleted);
        await range.CommitAsync(ct);

        Assert.Equal(PushSubscriptionPut.Created, await put);
        Assert.Equal(DeviceRegistrationResult.MovedFromAnotherPerson, await handOver);
        Assert.Empty(await EndpointsAsync(users[0], ct));
        Assert.Equal(users[1], await fixture.ScalarAsync<Guid>("SELECT user_id FROM devices WHERE id = @d;", ct, new SqlParameter("@d", device)));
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

    private static async Task<Guid> SubscribeAsync(PushTestNode node, Guid user, string name, CancellationToken ct)
    {
        IssuedSession session = await node.IssueAsync(user, ct);
        using HttpClient http = node.Http(session.Token);
        using HttpResponseMessage device = await http.PutAsJsonAsync($"/api/v1/devices/{Guid.NewGuid():D}", new { platform = "web", name = "Edge", appVersion = "5.0.0" }, ct);
        Assert.Equal(HttpStatusCode.Created, device.StatusCode);
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ECParameters q = key.ExportParameters(false);
        var body = new
        {
            endpoint = $"https://fcm.{PushTestNode.AllowedHost}/s/{Run}/{name}",
            p256dh = System.Buffers.Text.Base64Url.EncodeToString([4, .. q.Q.X!, .. q.Q.Y!]),
            auth = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)),
        };
        using HttpResponseMessage put = await http.PutAsJsonAsync("/api/v1/push/web", body, ct);
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        return session.SessionId;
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

    private static DeviceRegistration Registration(Guid device, Guid user, Guid session, DateTime now) =>
        new(device, user, session, DevicePlatform.Web, "Edge", "5.0.0", now);

    private static PushSubscriptionRegistration Subscription(Guid user, Guid session, string name, DateTime now)
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        ECParameters q = key.ExportParameters(false);
        return new PushSubscriptionRegistration(user, session, "https://fcm.googleapis.com/fcm/send/" + Run + "/" + name, [4, .. q.Q.X!, .. q.Q.Y!], RandomNumberGenerator.GetBytes(16), now);
    }
}
