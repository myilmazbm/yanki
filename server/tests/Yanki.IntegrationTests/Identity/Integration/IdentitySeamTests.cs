using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Sessions;
using Yanki.Identity.Admin;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;
using Yanki.Identity.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.Directory;
using Yanki.IntegrationTests.Identity.Sessions;
using Yanki.Protocol.V1;
using Yanki.Realtime.Protocol;
using Yanki.Testing.Realtime;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Identity.Integration;

/// <summary>
/// The seams the five wave-1 packages of M1 could only test against fakes of each other. Each test boots
/// the real node composition (<c>YankiHostFactory</c> + <c>Modules</c>, as <c>serve</c>) on LocalDB with
/// every real implementation; the only stand-in is the LDAP wire (<see cref="FakeDirectory"/> behind
/// <c>ILdapConnector</c>), because no domain controller exists here.
/// </summary>
/// <remarks>
/// Each test has two hang guards of <see cref="TestTimeouts.Default"/>: one for its setup (rows, sessions, a first
/// sync, a handshake) and one, started after it, for its subject. A node's start is bounded by
/// <see cref="SessionNodeHost"/> itself, which also pays the node's first request. On a busy CI runner one guard
/// over the node's start, the setup and the subject together ran out (which of the three took the time there is not
/// known: the runner's results give only each test's total); the steps' times are written to the test's output so a
/// slow run says where its time went.
/// </remarks>
public sealed class IdentitySeamTests(YankiDatabaseFixture fixture, ITestOutputHelper output) : IClassFixture<YankiDatabaseFixture>
{
    private const string Password = "Correct-Horse-1";
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    [RequiresSqlServerFact]
    public async Task An_ldap_sign_in_ends_in_a_session_the_real_authenticator_accepts_over_http_and_websocket()
    {
        var steps = new Steps(output);
        var directory = new FakeDirectory();
        await using SessionNodeHost node = await StartNodeAsync(directory);
        steps.Mark("node started");
        string suffix = DirectoryHarness.NewSuffix();
        using (CancellationTokenSource setup = TestTimeouts.Cts())
        {
            await CreateSourceAsync(DirectoryHarness.Config(suffix), setup.Token);
        }

        directory.Add($"alice@{suffix}");
        using HttpClient http = node.Server.CreateClient();
        steps.Mark("setup");
        using CancellationTokenSource cts = TestTimeouts.Cts();

        // A Bearer client: real verifier (LDAP bind on the fake wire), real completer, real issuer.
        using HttpResponseMessage signedIn = await SignInLdapAsync(http, $"alice@{suffix}", bearer: true, cts.Token);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await signedIn.Content.ReadAsStringAsync(cts.Token));
        string token = body.RootElement.GetProperty("token").GetString()!;
        Guid sessionId = body.RootElement.GetProperty("sessionId").GetGuid();
        Guid userId = body.RootElement.GetProperty("userId").GetGuid();
        Assert.False(signedIn.Headers.Contains("Set-Cookie"));

        // HTTP with RequireSession through the real YankiSession scheme.
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/session"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage current = await http.SendAsync(request, cts.Token);
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
            using JsonDocument session = JsonDocument.Parse(await current.Content.ReadAsStringAsync(cts.Token));
            Assert.Equal(sessionId, session.RootElement.GetProperty("sessionId").GetGuid());
            Assert.Equal(userId, session.RootElement.GetProperty("userId").GetGuid());
        }

        // The WebSocket Hello through the real ISessionAuthenticator.
        await using (RealtimeTestClient client = await node.ConnectAsync(cts.Token))
        {
            // Welcome.sessionId is the connection's id (docs/protocol.md); the user is the signed-in one.
            Welcome welcome = await client.HandshakeAsync(token, cts.Token);
            Assert.Equal(userId.ToString("D"), welcome.UserId, ignoreCase: true);
        }

        // A browser (no delivery header): the token only in the cookie, which the same scheme accepts.
        using HttpResponseMessage browser = await SignInLdapAsync(http, $"alice@{suffix}", bearer: false, cts.Token);
        Assert.Equal(HttpStatusCode.OK, browser.StatusCode);
        Assert.False(JsonDocument.Parse(await browser.Content.ReadAsStringAsync(cts.Token)).RootElement.TryGetProperty("token", out _));
        string cookie = Assert.Single(browser.Headers.GetValues("Set-Cookie"), c => c.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/session"))
        {
            request.Headers.Add("Cookie", cookie.Split(';')[0]);
            using HttpResponseMessage current = await http.SendAsync(request, cts.Token);
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        }

        Assert.Equal(2, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = 'sign_in.ldap.succeeded' AND actor_id = @user;", cts.Token, new SqlParameter("@user", userId)));
        steps.Mark("subject");
    }

    [RequiresSqlServerFact]
    public async Task An_admin_revocation_closes_the_sessions_websocket_on_another_node_within_one_second()
    {
        var steps = new Steps(output);
        await using SessionNodeHost nodeA = await StartNodeAsync(new FakeDirectory());
        await using SessionNodeHost nodeB = await StartNodeAsync(new FakeDirectory());
        steps.Mark("nodes started");
        using CancellationTokenSource setup = TestTimeouts.Cts();
        (Guid adminId, string adminToken) = await AdminSessionAsync(nodeA, setup.Token);
        Guid userId = (await fixture.CreateUsersAsync(1, "seam-revoked-", setup.Token))[0];
        IssuedSession target = await IssueAsync(nodeA, userId, setup.Token);

        await using RealtimeTestClient client = await ConnectAsync(nodeB, setup.Token);
        await client.HandshakeAsync(target.Token, setup.Token);
        steps.Mark("setup");
        using CancellationTokenSource cts = TestTimeouts.Cts();
        Task<ServerMessage> closed = client.ReceiveAsync(cts.Token);

        using HttpClient http = nodeA.Server.CreateClient();
        using var revoke = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/admin/sessions/{target.SessionId:D}");
        revoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var stopwatch = Stopwatch.StartNew();
        using HttpResponseMessage response = await http.SendAsync(revoke, cts.Token);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        ServerMessage message = await closed;
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < OneSecond, $"The WebSocket on the other node closed after {stopwatch.ElapsedMilliseconds} ms.");
        Assert.NotNull(message.Frame);
        Assert.Equal(ErrorCode.Unauthenticated, message.Frame.Error.Code);
        Assert.Equal(string.Empty, message.Frame.Error.Rid);
        Assert.Equal("The session has been revoked.", message.Frame.Error.Message);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, (await client.ExpectCloseAsync(cts.Token)).CloseStatus);

        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = 'session.revoke' AND target_id = @id AND actor_id = @admin;",
            cts.Token, new SqlParameter("@id", target.SessionId.ToString("D")), new SqlParameter("@admin", adminId)));
        steps.Mark("subject");
    }

    [RequiresSqlServerFact]
    public async Task A_user_the_sync_disables_loses_its_sessions_through_the_real_revoker()
    {
        var steps = new Steps(output);
        var directory = new FakeDirectory();
        await using SessionNodeHost node = await StartNodeAsync(directory);
        steps.Mark("node started");
        using CancellationTokenSource setup = TestTimeouts.Cts();
        string suffix = DirectoryHarness.NewSuffix();
        Guid source = await CreateSourceAsync(DirectoryHarness.Config(suffix), setup.Token);
        FakeUser leaver = directory.Add($"leaver@{suffix}");
        directory.Add($"stayer@{suffix}");

        var syncer = node.Resolve<DirectorySyncer>();
        await syncer.RunAsync(source, setup.Token);
        steps.Mark("source created and first sync");
        Guid userId = await UserIdAsync(source, leaver.ObjectGuid, setup.Token);
        IssuedSession session = await IssueAsync(node, userId, setup.Token);
        steps.Mark("session issued");
        await using RealtimeTestClient client = await ConnectAsync(node, setup.Token);
        await client.HandshakeAsync(session.Token, setup.Token);
        steps.Mark("websocket handshake (setup)");
        using CancellationTokenSource cts = TestTimeouts.Cts();

        // Disabled in the directory: the next sync's planner marks the user Disabled.
        leaver.Disabled = true;
        await syncer.RunAsync(source, cts.Token);
        steps.Mark("second sync");

        Assert.Equal((byte)UserState.Disabled, await fixture.ScalarAsync<byte>(
            "SELECT state FROM users WHERE id = @id;", cts.Token, new SqlParameter("@id", userId)));
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sessions WHERE id = @id AND revoked_at IS NOT NULL;", cts.Token, new SqlParameter("@id", session.SessionId)));
        ServerFrame error = await client.ExpectFrameAsync(cts.Token);
        Assert.Equal(ErrorCode.Unauthenticated, error.Error.Code);
        Assert.Equal(RealtimeCloseCodes.PolicyViolation, (await client.ExpectCloseAsync(cts.Token)).CloseStatus);
        Assert.Null(await node.Resolve<ISessionAuthenticator>().AuthenticateAsync(session.Token, cts.Token));
        steps.Mark("subject");
    }

    [RequiresSqlServerFact]
    public async Task Each_real_source_kind_stores_its_secret_protected_never_returns_it_and_keeps_it_only_for_the_same_target()
    {
        var steps = new Steps(output);
        await using SessionNodeHost node = await StartNodeAsync(new FakeDirectory());
        steps.Mark("node started");
        string adminToken;
        using (CancellationTokenSource setup = TestTimeouts.Cts())
        {
            (_, adminToken) = await AdminSessionAsync(node, setup.Token);
        }

        steps.Mark("setup");
        using CancellationTokenSource cts = TestTimeouts.Cts();
        using HttpClient http = node.Server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        const string BindSecret = "bind-Secret-0123";
        const string ClientSecret = "client-Secret-4567";
        string suffix = DirectoryHarness.NewSuffix();

        // Active Directory (m1-directory's handler): an untrusted forest's bind account.
        string adConfig = $$"""{"domain":"corp.example","servers":["dc1.corp.example"],"baseDn":"DC=corp,DC=example","upnSuffixes":["{{suffix}}"],"bindUser":"svc-yanki@corp.example"}""";
        Guid ad = await CreateThroughAdminAsync(http, "active-directory", adConfig.Replace("}", $",\"bindPassword\":\"{BindSecret}\"}}", StringComparison.Ordinal), BindSecret, cts.Token);
        await AssertStoredProtectedAsync(ad, BindSecret, cts.Token);
        Assert.True((await GetConfigAsync(http, ad, BindSecret, cts.Token)).GetProperty("bindPasswordSet").GetBoolean());

        string moved = adConfig.Replace("dc1.corp.example", "dc9.attacker.example", StringComparison.Ordinal);
        await AssertUpdateRefusedAsync(http, ad, moved, "bindPassword", cts.Token);
        string blob = (await StoredConfigAsync(ad, cts.Token))!;
        await AssertUpdatedAsync(http, ad, adConfig, BindSecret, cts.Token);
        Assert.Equal(ProtectedValue(blob, "bindPasswordProtected"), ProtectedValue((await StoredConfigAsync(ad, cts.Token))!, "bindPasswordProtected"));

        // OIDC (m1-oidc's handler): the confidential client's secret.
        string oidcConfig = $$"""{"issuer":"https://adfs.corp.example/adfs","clientId":"yanki","userIdClaim":"objectguid","directorySourceId":"{{ad:D}}"}""";
        Guid oidc = await CreateThroughAdminAsync(http, "oidc", oidcConfig.Replace("}", $",\"clientSecret\":\"{ClientSecret}\"}}", StringComparison.Ordinal), ClientSecret, cts.Token);
        await AssertStoredProtectedAsync(oidc, ClientSecret, cts.Token);
        Assert.True((await GetConfigAsync(http, oidc, ClientSecret, cts.Token)).GetProperty("clientSecretSet").GetBoolean());

        string otherIssuer = oidcConfig.Replace("adfs.corp.example", "idp.attacker.example", StringComparison.Ordinal);
        await AssertUpdateRefusedAsync(http, oidc, otherIssuer, "clientSecret", cts.Token);
        blob = (await StoredConfigAsync(oidc, cts.Token))!;
        await AssertUpdatedAsync(http, oidc, oidcConfig, ClientSecret, cts.Token);
        Assert.Equal(ProtectedValue(blob, "clientSecretProtected"), ProtectedValue((await StoredConfigAsync(oidc, cts.Token))!, "clientSecretProtected"));

        // Neither secret reached a list, an audit row or the database in clear.
        string list = await http.GetStringAsync(new Uri("/api/v1/admin/identity-sources", UriKind.Relative), cts.Token);
        AssertNoSecret(list, BindSecret, ClientSecret);
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE data LIKE @a OR data LIKE @b OR data LIKE '%Protected%';",
            cts.Token, new SqlParameter("@a", $"%{BindSecret}%"), new SqlParameter("@b", $"%{ClientSecret}%")));
        steps.Mark("subject");
    }

    [RequiresSqlServerFact]
    public async Task The_manual_sync_trigger_enqueues_one_deduplicated_job_through_the_real_trigger()
    {
        var steps = new Steps(output);
        await using SessionNodeHost node = await StartNodeAsync(new FakeDirectory());
        steps.Mark("node started");
        Guid adminId;
        string adminToken;
        Guid source;
        using (CancellationTokenSource setup = TestTimeouts.Cts())
        {
            (adminId, adminToken) = await AdminSessionAsync(node, setup.Token);
            source = await CreateSourceAsync(DirectoryHarness.Config(DirectoryHarness.NewSuffix()), setup.Token);
        }

        steps.Mark("admin session and source (setup)");
        using CancellationTokenSource cts = TestTimeouts.Cts();
        using HttpClient http = node.Server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        Guid first = await RequestSyncAsync(http, source, cts.Token);
        steps.Mark("first sync request");
        Guid second = await RequestSyncAsync(http, source, cts.Token);
        steps.Mark("second sync request");

        Assert.Equal(first, second);
        await using (SqlConnection connection = await fixture.OpenAsync(cts.Token))
        await using (var command = new SqlCommand("SELECT type, dedupe_key, payload FROM jobs WHERE id = @id;", connection))
        {
            command.Parameters.AddWithValue("@id", first);
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cts.Token);
            Assert.True(await reader.ReadAsync(cts.Token));
            Assert.Equal(DirectorySyncTrigger.JobType, reader.GetString(0));
            Assert.Equal(DirectorySyncTrigger.DedupeKey(source), reader.GetString(1));
            Assert.Equal(source, DirectorySyncTrigger.ParsePayload(reader.GetString(2)));
        }

        Assert.Equal(2, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM audit_logs WHERE action = 'identity_source.sync' AND target_id = @id AND actor_id = @admin;",
            cts.Token, new SqlParameter("@id", source.ToString("D")), new SqlParameter("@admin", adminId)));

        // A source the trigger does not sync (not Active Directory) is a 404, as the admin API maps it.
        Guid oidc = await CreateSourceAsync("{}", cts.Token, IdentitySourceKind.Oidc);
        using var refused = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/identity-sources/{oidc:D}/sync");
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(refused, cts.Token)).StatusCode);
        steps.Mark("subject");
    }

    [RequiresSqlServerFact]
    public async Task The_cli_grant_and_the_directory_sync_do_not_overwrite_each_other()
    {
        var steps = new Steps(output);
        const string AdminGroup = "CN=Yanki Admins,OU=Groups,DC=corp,DC=example";
        var directory = new FakeDirectory();
        await using SessionNodeHost node = await StartNodeAsync(directory);
        steps.Mark("node started");
        string suffix = DirectoryHarness.NewSuffix();
        FakeUser person = directory.Add($"person@{suffix}");
        var syncer = node.Resolve<DirectorySyncer>();
        var grants = node.Resolve<OrgAdminGrants>();
        Guid source;
        Guid userId;
        using (CancellationTokenSource setup = TestTimeouts.Cts())
        {
            source = await CreateSourceAsync(DirectoryHarness.Config(suffix, AdminGroup), setup.Token);
            await syncer.RunAsync(source, setup.Token);
            userId = await UserIdAsync(source, person.ObjectGuid, setup.Token);
        }

        steps.Mark("source and first sync (setup)");
        using CancellationTokenSource cts = TestTimeouts.Cts();
        Assert.Equal((false, false), await AdminFlagsAsync(userId, cts.Token));

        // The CLI grant survives a sync that finds the user outside the admin group.
        Assert.Equal(OrgAdminGrantOutcome.Changed, (await grants.GrantAsync($"PERSON@{suffix}", "S-1-5-32-544", cts.Token)).Outcome);
        await syncer.RunAsync(source, cts.Token);
        Assert.Equal((false, true), await AdminFlagsAsync(userId, cts.Token));

        // Group membership arrives: the sync sets its own flag and leaves the grant.
        person.MemberOf.Add(AdminGroup);
        await syncer.RunAsync(source, cts.Token);
        Assert.Equal((true, true), await AdminFlagsAsync(userId, cts.Token));

        // Removing the grant leaves the group flag; leaving the group then drops the last one.
        Assert.Equal(OrgAdminGrantOutcome.Changed, (await grants.RemoveGrantAsync($"person@{suffix}", "S-1-5-32-544", cts.Token)).Outcome);
        Assert.Equal((true, false), await AdminFlagsAsync(userId, cts.Token));
        person.MemberOf.Clear();
        await syncer.RunAsync(source, cts.Token);
        Assert.Equal((false, false), await AdminFlagsAsync(userId, cts.Token));
        steps.Mark("subject");
    }

    private Task<SessionNodeHost> StartNodeAsync(FakeDirectory directory) =>
        SessionNodeHost.StartAsync(
            fixture.ConnectionString,
            [
                // ISecretProtector refuses to work in Production without a protection descriptor (K6).
                "Yanki:Identity:KeyRing:ProtectionDescriptor=LOCAL=user",

                // The tests run the syncer themselves; the scheduler would race them.
                "Yanki:Identity:Directory:SyncEnabled=false",
            ],
            services => services.AddSingleton<ILdapConnector>(directory));

    /// <summary>
    /// Opens a WebSocket in a test's setup. The test server aborts the request when the token given to the
    /// connect fires, and a WebSocket's request lasts as long as the connection; so the setup's guard bounds only
    /// the connect here, the subject's receives carry the subject's guard, and the node's disposal ends the
    /// connection.
    /// </summary>
    private static Task<RealtimeTestClient> ConnectAsync(SessionNodeHost node, CancellationToken setup) =>
        node.ConnectAsync(CancellationToken.None).WaitAsync(setup);

    private async Task<Guid> CreateSourceAsync(string config, CancellationToken ct, IdentitySourceKind kind = IdentitySourceKind.ActiveDirectory)
    {
        Guid id = Guid.NewGuid();
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand(
            """
            INSERT INTO identity_sources (id, kind, name, home_domain, config, enabled, created_at, updated_at)
            VALUES (@id, @kind, @name, @hd, @config, 1, SYSUTCDATETIME(), SYSUTCDATETIME());
            """,
            connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@kind", (byte)kind);
        command.Parameters.AddWithValue("@name", "seam-" + id.ToString("N"));
        command.Parameters.AddWithValue("@hd", DirectoryHarness.HomeDomain);
        command.Parameters.AddWithValue("@config", config);
        await command.ExecuteNonQueryAsync(ct);
        return id;
    }

    private static async Task<HttpResponseMessage> SignInLdapAsync(HttpClient http, string userName, bool bearer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/ldap")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { userName, password = Password }), Encoding.UTF8, "application/json"),
        };
        if (bearer)
        {
            request.Headers.Add(SessionDelivery.HeaderName, SessionDelivery.Bearer);
        }

        return await http.SendAsync(request, ct);
    }

    private static async Task<IssuedSession> IssueAsync(SessionNodeHost node, Guid userId, CancellationToken ct) =>
        await node.Resolve<ISessionIssuer>().IssueAsync(new SessionIssueRequest(userId, SessionAuthMethod.LdapBind, null, null, null), ct);

    /// <summary>An org_admin (directory flag) with a real session issued on <paramref name="node"/>.</summary>
    private async Task<(Guid UserId, string Token)> AdminSessionAsync(SessionNodeHost node, CancellationToken ct)
    {
        Guid id = (await fixture.CreateUsersAsync(1, "seam-admin-" + Guid.NewGuid().ToString("N")[..8] + "-", ct))[0];
        await using (SqlConnection connection = await fixture.OpenAsync(ct))
        await using (var command = new SqlCommand("UPDATE users SET is_org_admin = 1 WHERE id = @id;", connection))
        {
            command.Parameters.AddWithValue("@id", id);
            await command.ExecuteNonQueryAsync(ct);
        }

        return (id, (await IssueAsync(node, id, ct)).Token);
    }

    private async Task<Guid> UserIdAsync(Guid source, Guid objectGuid, CancellationToken ct) =>
        await fixture.ScalarAsync<Guid>(
            "SELECT id FROM users WHERE identity_source_id = @src AND external_id = @ext;",
            ct, new SqlParameter("@src", source), new SqlParameter("@ext", DirectoryAccount.FormatExternalId(objectGuid)));

    private async Task<(bool Directory, bool Granted)> AdminFlagsAsync(Guid userId, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT is_org_admin, is_org_admin_granted FROM users WHERE id = @id;", connection);
        command.Parameters.AddWithValue("@id", userId);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (reader.GetBoolean(0), reader.GetBoolean(1));
    }

    private static async Task<Guid> CreateThroughAdminAsync(HttpClient http, string kind, string config, string secret, CancellationToken ct)
    {
        string body = $$"""{"kind":"{{kind}}","name":"seam-{{kind}}-{{Guid.NewGuid():N}}","homeDomain":"{{DirectoryHarness.HomeDomain}}","enabled":true,"config":{{config}}}""";
        using HttpResponseMessage created = await http.PostAsync(
            new Uri("/api/v1/admin/identity-sources", UriKind.Relative), new StringContent(body, Encoding.UTF8, "application/json"), ct);
        string text = await created.Content.ReadAsStringAsync(ct);
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"{created.StatusCode}: {text}");
        AssertNoSecret(text, secret);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> GetConfigAsync(HttpClient http, Guid id, string secret, CancellationToken ct)
    {
        string text = await http.GetStringAsync(new Uri($"/api/v1/admin/identity-sources/{id:D}", UriKind.Relative), ct);
        AssertNoSecret(text, secret);
        return JsonDocument.Parse(text).RootElement.GetProperty("config").Clone();
    }

    private static async Task AssertUpdateRefusedAsync(HttpClient http, Guid id, string config, string secretField, CancellationToken ct)
    {
        using HttpResponseMessage response = await PutAsync(http, id, config, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{response.StatusCode}: {text}");
        Assert.Contains(secretField, text, StringComparison.Ordinal);
    }

    private static async Task AssertUpdatedAsync(HttpClient http, Guid id, string config, string secret, CancellationToken ct)
    {
        using HttpResponseMessage response = await PutAsync(http, id, config, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text}");
        AssertNoSecret(text, secret);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient http, Guid id, string config, CancellationToken ct) =>
        http.PutAsync(
            new Uri($"/api/v1/admin/identity-sources/{id:D}", UriKind.Relative),
            new StringContent($$"""{"name":"seam-updated-{{id:N}}","enabled":true,"config":{{config}}}""", Encoding.UTF8, "application/json"),
            ct);

    private async Task AssertStoredProtectedAsync(Guid id, string secret, CancellationToken ct)
    {
        string stored = (await StoredConfigAsync(id, ct))!;
        Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
        Assert.Contains("\"dp1:", stored, StringComparison.Ordinal);
    }

    private Task<string?> StoredConfigAsync(Guid id, CancellationToken ct) =>
        fixture.ScalarAsync<string>("SELECT config FROM identity_sources WHERE id = @id;", ct, new SqlParameter("@id", id));

    private static string? ProtectedValue(string storedConfig, string field) =>
        JsonDocument.Parse(storedConfig).RootElement.GetProperty(field).GetString();

    private static void AssertNoSecret(string text, params string[] secrets)
    {
        foreach (string secret in secrets)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("dp1:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Protected", text, StringComparison.Ordinal);
    }

    /// <summary>Writes each step's time to the test's output, so a slow run says where its time went.</summary>
    private sealed class Steps(ITestOutputHelper output)
    {
        private readonly Stopwatch _total = Stopwatch.StartNew();
        private TimeSpan _last;

        public void Mark(string step)
        {
            TimeSpan now = _total.Elapsed;
            output.WriteLine(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{now.TotalMilliseconds,8:0} ms (+{(now - _last).TotalMilliseconds:0}) {step}"));
            _last = now;
        }
    }

    private static async Task<Guid> RequestSyncAsync(HttpClient http, Guid source, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/identity-sources/{source:D}/sync");
        using HttpResponseMessage response = await http.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement.GetProperty("jobId").GetGuid();
    }
}
