using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Media;
using Yanki.Core.Push;
using Yanki.Data;
using Yanki.Data.Configurations;
using Yanki.Data.Secrets;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// M5 (m5-schema): what the schema itself must refuse or keep, on LocalDB: one live call per conversation (T3) in any
/// order of statements, and none for link meetings; the device that changes hands (T15 b); a session's subscriptions
/// gone after its removal call and never read after its end; the secrets' slots. Own database.
/// </summary>
public sealed class M5SchemaTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly DateTime Now = new(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);

    [RequiresSqlServerFact]
    public async Task A_conversation_holds_one_live_call_whatever_the_order_of_statements()
    {
        CancellationToken ct = CancellationToken.None;
        Guid conversation = await fixture.CreateConversationAsync(ct);
        Guid caller = (await fixture.CreateUsersAsync(1, "live-", ct))[0];

        Guid first = await InsertCallAsync(conversation, caller, state: 0, ct);

        // A second start loses on the index, and the loss is told from any other failure.
        SqlException second = await Assert.ThrowsAsync<SqlException>(() => InsertCallAsync(conversation, caller, state: 1, ct));
        Assert.True(CallSchema.IsLiveConversationConflict(second));
        Assert.False(CallSchema.IsRepeatedStart(second));

        // The first ends; a new call may start; an ended call cannot come back to life beside it.
        await ExecuteAsync("UPDATE calls SET state = 2 WHERE id = @id;", ct, new SqlParameter("@id", first));
        Guid next = await InsertCallAsync(conversation, caller, state: 0, ct);
        SqlException revived = await Assert.ThrowsAsync<SqlException>(
            () => ExecuteAsync("UPDATE calls SET state = 1 WHERE id = @id;", ct, new SqlParameter("@id", first)));
        Assert.True(CallSchema.IsLiveConversationConflict(revived));
        Assert.NotEqual(first, next);

        // Link meetings have no conversation and never meet the index.
        await InsertCallAsync(conversation: null, caller, state: 1, ct);
        await InsertCallAsync(conversation: null, caller, state: 1, ct);

        // The same start request twice is a repeat, told apart from a live-call loss.
        Guid request = Guid.NewGuid();
        Guid other = await fixture.CreateConversationAsync(ct);
        await InsertCallAsync(other, caller, state: 0, ct, request);
        await ExecuteAsync("UPDATE calls SET state = 2 WHERE conversation_id = @c;", ct, new SqlParameter("@c", other));
        SqlException repeat = await Assert.ThrowsAsync<SqlException>(() => InsertCallAsync(other, caller, state: 0, ct, request));
        Assert.True(CallSchema.IsRepeatedStart(repeat));
        Assert.False(CallSchema.IsLiveConversationConflict(repeat));
    }

    [RequiresSqlServerFact]
    public async Task A_device_that_changes_hands_keeps_nothing_of_the_earlier_person()
    {
        CancellationToken ct = CancellationToken.None;
        Guid[] users = await fixture.CreateUsersAsync(2, "device-", ct);
        Guid sessionA = await InsertSessionAsync(users[0], ct);
        Guid sessionB = await InsertSessionAsync(users[1], ct);
        IDeviceRegistry devices = fixture.Resolve<IDeviceRegistry>();
        IPushSubscriptionStore subscriptions = fixture.Resolve<IPushSubscriptionStore>();
        Guid device = Guid.NewGuid();

        Assert.Equal(DeviceRegistrationResult.Created, await devices.RegisterAsync(Registration(device, users[0], sessionA), ct));
        Assert.Equal(DeviceRegistrationResult.Updated, await devices.RegisterAsync(Registration(device, users[0], sessionA), ct));
        Assert.Equal(PushSubscriptionPut.Created, await subscriptions.PutAsync(Subscription(users[0], sessionA, "https://fcm.googleapis.com/fcm/send/a"), ct));
        Assert.Equal(device, await fixture.ScalarAsync<Guid>("SELECT device_id FROM sessions WHERE id = @s;", ct, new SqlParameter("@s", sessionA)));

        Assert.Equal(DeviceRegistrationResult.MovedFromAnotherPerson, await devices.RegisterAsync(Registration(device, users[1], sessionB), ct));
        Assert.Equal(users[1], await fixture.ScalarAsync<Guid>("SELECT user_id FROM devices WHERE id = @d;", ct, new SqlParameter("@d", device)));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM sessions WHERE device_id = @d AND user_id = @u;", ct, new SqlParameter("@d", device), new SqlParameter("@u", users[0])));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM sessions WHERE device_id = @d AND id = @s;", ct, new SqlParameter("@d", device), new SqlParameter("@s", sessionB)));
        Assert.Empty(await subscriptions.ReadForUsersAsync([users[0]], Now, ct));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM sessions WHERE id = @s AND revoked_at IS NULL;", ct, new SqlParameter("@s", sessionA)));

        // A session that is not the caller's writes nothing.
        Assert.Equal(DeviceRegistrationResult.SessionGone, await devices.RegisterAsync(Registration(Guid.NewGuid(), users[1], sessionA), ct));
    }

    [RequiresSqlServerFact]
    public async Task A_sessions_subscriptions_are_gone_after_its_removal_and_never_read_after_it_ended()
    {
        CancellationToken ct = CancellationToken.None;
        Guid[] users = await fixture.CreateUsersAsync(2, "push-", ct);
        Guid first = await InsertSessionAsync(users[0], ct);
        Guid second = await InsertSessionAsync(users[0], ct);
        Guid other = await InsertSessionAsync(users[1], ct);
        IPushSubscriptionStore store = fixture.Resolve<IPushSubscriptionStore>();

        await store.PutAsync(Subscription(users[0], first, "https://db5p.notify.windows.com/w/?token=1"), ct);
        await store.PutAsync(Subscription(users[0], first, "https://db5p.notify.windows.com/w/?token=2"), ct);
        await store.PutAsync(Subscription(users[0], second, "https://fcm.googleapis.com/fcm/send/3"), ct);

        // Sign-out of the first session: its two subscriptions go, the second session's stays.
        Assert.Equal(2, await store.RemoveForSessionsAsync([first], ct));
        PushTarget left = Assert.Single(await store.ReadForUsersAsync([users[0]], Now, ct));
        Assert.Equal(second, left.SessionId);

        // A revoked session's subscription is never read, even before anyone removes it.
        await ExecuteAsync("UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE id = @s;", ct, new SqlParameter("@s", second));
        Assert.Empty(await store.ReadForUsersAsync([users[0]], Now, ct));
        Assert.Equal(PushSubscriptionPut.SessionGone, await store.PutAsync(Subscription(users[0], second, "https://fcm.googleapis.com/fcm/send/4"), ct));

        // One row per endpoint: the same browser under another person's session moves to that person; nobody removes
        // another person's subscription; the push service's "gone" removes it whoever holds it.
        Assert.Equal(PushSubscriptionPut.Replaced, await store.PutAsync(Subscription(users[1], other, "https://fcm.googleapis.com/fcm/send/3"), ct));
        Assert.Equal(other, Assert.Single(await store.ReadForUsersAsync([users[1]], Now, ct)).SessionId);
        Assert.False(await store.RemoveAsync(users[0], "https://fcm.googleapis.com/fcm/send/3", ct));
        Assert.True(await store.RemoveGoneAsync("https://fcm.googleapis.com/fcm/send/3", ct));
        Assert.Empty(await store.ReadForUsersAsync([users[1]], Now, ct));

        // The session sweeper's delete takes the rows with it.
        await store.PutAsync(Subscription(users[1], other, "https://fcm.googleapis.com/fcm/send/5"), ct);
        await ExecuteAsync("DELETE FROM sessions WHERE id = @s;", ct, new SqlParameter("@s", other));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM web_push_subscriptions WHERE session_id = @s;", ct, new SqlParameter("@s", other)));
    }

    [RequiresSqlServerFact]
    public async Task A_secret_reads_back_on_any_node_and_only_from_its_own_slot()
    {
        CancellationToken ct = CancellationToken.None;
        var protector = new ReversibleProtector();
        SqlConnectionSource connections = fixture.Resolve<SqlConnectionSource>();
        var writer = new SqlClusterSecretStore(connections, protector, fixture.Clock);
        var reader = new SqlClusterSecretStore(connections, protector, fixture.Clock);

        await writer.SetAsync("media-01", new MediaNodeKey("APIkey01", "the-secret"), ct);
        Assert.Equal(new MediaNodeKey("APIkey01", "the-secret"), await ((IMediaNodeKeyStore)reader).GetAsync("media-01", ct));
        Assert.Null(await ((IMediaNodeKeyStore)reader).GetAsync("media-02", ct));
        Assert.DoesNotContain("the-secret", await fixture.ScalarAsync<string>("SELECT protected_value FROM cluster_secrets WHERE name = 'media-node:media-01';", ct), StringComparison.Ordinal);
        Assert.Equal("MediaNodeKey", new MediaNodeKey("k", "the-secret").ToString());

        byte[] publicKey = [0x04, .. new byte[64]];
        await writer.SetAsync(new WebPushKeyPair(publicKey, new byte[32]), ct);
        Assert.Equal(publicKey, await reader.GetPublicKeyAsync(ct));

        // A blob copied into another slot does not read there.
        await ExecuteAsync(
            "UPDATE cluster_secrets SET protected_value = (SELECT protected_value FROM cluster_secrets WHERE name = 'web-push') WHERE name = 'media-node:media-01';",
            ct);
        var fresh = new SqlClusterSecretStore(connections, protector, fixture.Clock);
        await Assert.ThrowsAsync<CryptographicException>(async () => await ((IMediaNodeKeyStore)fresh).GetAsync("media-01", ct));
    }

    private static DeviceRegistration Registration(Guid device, Guid user, Guid session) =>
        new(device, user, session, DevicePlatform.Web, "Edge", "5.0.0", Now);

    private static PushSubscriptionRegistration Subscription(Guid user, Guid session, string endpoint) =>
        new(user, session, endpoint, [0x04, .. RandomNumberGenerator.GetBytes(64)], RandomNumberGenerator.GetBytes(16), Now);

    private async Task<Guid> InsertCallAsync(Guid? conversation, Guid caller, byte state, CancellationToken ct, Guid? request = null)
    {
        Guid id = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO calls (id, conversation_id, kind, state, started_by, room_name, started_at, participant_count, version, outcome, start_request_id, webinar)
            VALUES (@id, @c, 1, @state, @u, LOWER(CONVERT(nvarchar(36), @id)), SYSUTCDATETIME(), 0, 1, 0, @r, 0);
            """,
            ct,
            new SqlParameter("@id", id),
            new SqlParameter("@c", (object?)conversation ?? DBNull.Value),
            new SqlParameter("@state", state),
            new SqlParameter("@u", caller),
            new SqlParameter("@r", (object?)request ?? DBNull.Value));
        return id;
    }

    private async Task<Guid> InsertSessionAsync(Guid user, CancellationToken ct)
    {
        Guid id = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT INTO sessions (id, user_id, token_hash, issued_at, expires_at, last_seen_at, auth_method)
            VALUES (@id, @u, CONVERT(nvarchar(88), NEWID()), @now, DATEADD(day, 1, @now), @now, 0);
            """,
            ct,
            new SqlParameter("@id", id),
            new SqlParameter("@u", user),
            new SqlParameter("@now", Now));
        return id;
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A stand-in for the key ring: reversible, and not the plain text.</summary>
    private sealed class ReversibleProtector : ISecretProtector
    {
        public ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken) =>
            ValueTask.FromResult("t:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)));

        public ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken) =>
            ValueTask.FromResult(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedSecret[2..])));
    }
}
