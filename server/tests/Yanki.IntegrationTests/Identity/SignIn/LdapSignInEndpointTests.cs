using System.Net;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Data;
using Yanki.Identity;
using Yanki.Identity.SignIn.Ldap;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.SignIn;

/// <summary>
/// <c>/api/v1/auth/ldap</c> against the real audit log on LocalDB, with a fake verifier: the empty
/// password, the uniform answer, the per-name and per-address limits, name gating, HTTPS and the rule
/// that no password reaches a log, an answer or an audit row.
/// </summary>
public sealed class LdapSignInEndpointTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string Path = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/ldap";

    private const string FailedBody = """{"title":"Sign-in failed.","status":401,"code":"sign_in_failed"}""";

    private readonly FakeDirectoryCredentialVerifier _verifier = new();
    private readonly FakeSignInCompleter _completer = new();

    [RequiresSqlServerFact]
    public async Task An_empty_password_is_refused_before_the_directory_and_leaves_a_row()
    {
        string name = UniqueName();
        await using SignInTestHost host = await StartAsync();

        using HttpResponseMessage response = await PostAsync(host, name, string.Empty);

        await AssertFailedAsync(response);

        // Before the name is even looked at: a malformed name with an empty password is "empty_password".
        await AssertFailedAsync(await PostAsync(host, "CORP\\user", string.Empty));

        Assert.Empty(_verifier.Calls);
        Assert.Equal([(SignInAuditActions.LdapRefused, "empty_password")], await RowsAsync(name));
        Assert.Equal([(SignInAuditActions.LdapRefused, "empty_password")], await RowsAsync("CORP\\user"));
    }

    [RequiresSqlServerFact]
    public async Task Unknown_user_wrong_password_disabled_locked_and_expired_all_get_the_same_answer()
    {
        await using SignInTestHost host = await StartAsync();
        DirectoryCredentialStatus[] statuses =
        [
            DirectoryCredentialStatus.InvalidCredentials,
            DirectoryCredentialStatus.AccountDisabled,
            DirectoryCredentialStatus.AccountLocked,
            DirectoryCredentialStatus.PasswordExpired,
            DirectoryCredentialStatus.UnknownSource,
        ];

        var answers = new List<string>();
        foreach (DirectoryCredentialStatus status in statuses)
        {
            string name = UniqueName();
            _verifier.Handler = (_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(status, null, TestUsers.SourceId));
            using HttpResponseMessage response = await PostAsync(host, name, "Wrong-Password-1");
            answers.Add($"{(int)response.StatusCode} {response.Content.Headers.ContentType} {string.Join(',', response.Headers.Select(h => h.Key))} {await response.Content.ReadAsStringAsync()}");
            Assert.Equal(SignInAuditActions.LdapFailed, Assert.Single(await RowsAsync(name)).Action);
        }

        // A verified user who is not active in Yanki is the same failure too.
        string inactive = UniqueName();
        _verifier.Handler = (_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.Verified, TestUsers.Disabled(), TestUsers.SourceId));
        using (HttpResponseMessage response = await PostAsync(host, inactive, "Right-Password-1"))
        {
            answers.Add($"{(int)response.StatusCode} {response.Content.Headers.ContentType} {string.Join(',', response.Headers.Select(h => h.Key))} {await response.Content.ReadAsStringAsync()}");
        }

        Assert.Single(answers.Distinct());
        Assert.StartsWith("401 application/problem+json", answers[0], StringComparison.Ordinal);
        Assert.EndsWith(FailedBody, answers[0], StringComparison.Ordinal);
        Assert.Empty(_completer.Calls);
    }

    [RequiresSqlServerFact]
    public async Task A_verified_active_user_is_handed_to_the_completer_with_LdapBind()
    {
        string name = UniqueName();
        DirectoryUser user = TestUsers.Active();
        _verifier.Handler = (_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.Verified, user, user.IdentitySourceId));
        await using SignInTestHost host = await StartAsync();

        using HttpResponseMessage response = await PostAsync(host, "  " + name.ToUpperInvariant() + " ", "Right-Password-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((user, SessionAuthMethod.LdapBind), Assert.Single(_completer.Calls));
        Assert.Equal(name.ToUpperInvariant(), Assert.Single(_verifier.Calls).UserPrincipalName);

        // The row is filed under the lower-cased name: the same key whatever the case typed.
        Assert.Equal([(SignInAuditActions.LdapSucceeded, "succeeded")], await RowsAsync(name));
        Assert.Equal(user.UserId, await fixture.ScalarAsync<Guid>(
            "SELECT actor_id FROM audit_logs WHERE target_id = @key;", CancellationToken.None, new SqlParameter("@key", LdapSignInName.KeyOf(name))));
    }

    [RequiresSqlServerFact]
    public async Task The_per_name_limit_stops_asking_the_directory_until_the_window_passes()
    {
        string name = UniqueName();
        await using SignInTestHost host = await StartAsync();

        for (int i = 0; i < 3; i++)
        {
            await AssertFailedAsync(await PostAsync(host, name, "Wrong-Password-1"));
        }

        // Fourth attempt: refused without a bind, whatever the case of the name.
        using (HttpResponseMessage limited = await PostAsync(host, name.ToUpperInvariant(), "Wrong-Password-1"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            Assert.Contains("too_many_attempts", await limited.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // A repeated refusal inside the window is not written again.
        using (HttpResponseMessage again = await PostAsync(host, name, "Wrong-Password-1"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
        }

        Assert.Equal(3, _verifier.Calls.Count);
        Assert.Equal(
            [
                (SignInAuditActions.LdapFailed, "invalid_credentials"),
                (SignInAuditActions.LdapFailed, "invalid_credentials"),
                (SignInAuditActions.LdapFailed, "invalid_credentials"),
                (SignInAuditActions.LdapRefused, "user_rate_limited"),
            ],
            await RowsAsync(name));

        // Another name is not affected; after the window the name may try again.
        await AssertFailedAsync(await PostAsync(host, UniqueName(), "Wrong-Password-1"));
        fixture.Clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        await AssertFailedAsync(await PostAsync(host, name, "Wrong-Password-1"));
        Assert.Equal(5, _verifier.Calls.Count);
    }

    [RequiresSqlServerFact]
    public async Task A_success_resets_the_failure_count_of_the_name()
    {
        string name = UniqueName();
        DirectoryUser user = TestUsers.Active();
        await using SignInTestHost host = await StartAsync();

        await AssertFailedAsync(await PostAsync(host, name, "Wrong-Password-1"));
        await AssertFailedAsync(await PostAsync(host, name, "Wrong-Password-1"));
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(5));

        _verifier.Handler = (_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.Verified, user, user.IdentitySourceId));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(host, name, "Right-Password-1")).StatusCode);
        fixture.Clock.Advance(TimeSpan.FromMilliseconds(5));

        _verifier.Handler = (_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.InvalidCredentials, null, null));
        for (int i = 0; i < 3; i++)
        {
            await AssertFailedAsync(await PostAsync(host, name, "Wrong-Password-1"));
        }

        Assert.Equal(6, _verifier.Calls.Count);
    }

    [RequiresSqlServerFact]
    public async Task The_per_address_limit_applies_to_every_name()
    {
        await using SignInTestHost host = await StartAsync(new() { ["Yanki:Identity:Ldap:MaxAttemptsPerClientAddress"] = "4" });

        for (int i = 0; i < 4; i++)
        {
            await AssertFailedAsync(await PostAsync(host, UniqueName(), "Wrong-Password-1"));
        }

        using HttpResponseMessage limited = await PostAsync(host, UniqueName(), "Wrong-Password-1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(4, _verifier.Calls.Count);
    }

    [RequiresSqlServerFact]
    public async Task Only_one_attempt_per_name_is_in_flight_on_a_node()
    {
        string name = UniqueName();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _verifier.Handler = async (_, _, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new DirectoryCredentialResult(DirectoryCredentialStatus.InvalidCredentials, null, null);
        };
        await using SignInTestHost host = await StartAsync();

        Task<HttpResponseMessage> first = PostAsync(host, name, "Wrong-Password-1");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        using HttpResponseMessage second = await PostAsync(host, name, "Wrong-Password-1");
        release.SetResult();

        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        await AssertFailedAsync(await first);
        Assert.Single(_verifier.Calls);
    }

    [RequiresSqlServerFact]
    public async Task A_name_cannot_point_anywhere_but_at_a_configured_suffix()
    {
        await using SignInTestHost host = await StartAsync();
        string[] names =
        [
            "user@ldap://192.0.2.10",
            "user@192.0.2.10",
            "user@corp.example:389",
            "CORP\\user",
            "user",
            "user@",
            "@corp.example",
            "a@b@corp.example",
            "user)(objectClass=*)@corp.example",
            "user*@corp.example",
            "us er@corp.example",
            "user@corp.example/evil",
            "user@-corp.example",
            "user@corp..example",
            "user@corp.example.",
        ];

        foreach (string bad in names)
        {
            await AssertFailedAsync(await PostAsync(host, bad, "Wrong-Password-1"));
        }

        Assert.Empty(_verifier.Calls);

        // Anything but the name and the password in the body is ignored: no server, no source.
        using var content = new StringContent(
            """{"userName":"user@corp.example","password":"Wrong-Password-1","server":"192.0.2.10","identitySource":"other"}""",
            Encoding.UTF8,
            "application/json");
        using HttpClient http = host.CreateClient();
        await AssertFailedAsync(await http.PostAsync(new Uri(Path, UriKind.Relative), content));
        Assert.Equal(("user@corp.example", "Wrong-Password-1"), Assert.Single(_verifier.Calls));
    }

    [RequiresSqlServerFact]
    public async Task Plain_http_is_refused_unless_the_node_is_an_insecure_lab_node()
    {
        await using SignInTestHost host = await StartAsync(new() { ["Yanki:Server:AllowInsecureHttp"] = "false" });

        using HttpResponseMessage response = await PostAsync(host, UniqueName(), "Wrong-Password-1");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("https_required", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(_verifier.Calls);
    }

    [RequiresSqlServerFact]
    public async Task Malformed_bodies_are_refused_and_never_reach_the_directory()
    {
        await using SignInTestHost host = await StartAsync();
        using HttpClient http = host.CreateClient();

        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["userName"] = "user@corp.example", ["password"] = "x" });
        using var broken = new StringContent("{\"userName\":", Encoding.UTF8, "application/json");
        using var huge = new StringContent($$"""{"userName":"user@corp.example","password":"{{new string('x', 9000)}}"}""", Encoding.UTF8, "application/json");

        // Not JSON: refused by routing (the endpoint accepts application/json only), so a cross-site
        // HTML form cannot post here without a CORS preflight.
        using (HttpResponseMessage response = await http.PostAsync(new Uri(Path, UriKind.Relative), form))
        {
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        }

        foreach (HttpContent body in new HttpContent[] { broken, huge })
        {
            using HttpResponseMessage response = await http.PostAsync(new Uri(Path, UriKind.Relative), body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Empty(_verifier.Calls);
    }

    [RequiresSqlServerFact]
    public async Task No_password_or_typed_name_reaches_a_log_an_answer_or_an_audit_row()
    {
        string password = "Secret-" + Guid.NewGuid().ToString("N");
        string name = UniqueName();
        DirectoryUser user = TestUsers.Active();
        await using SignInTestHost host = await StartAsync();
        var bodies = new StringBuilder();

        async Task SendAsync(Func<string, string, CancellationToken, ValueTask<DirectoryCredentialResult>> handler)
        {
            _verifier.Handler = handler;
            using HttpResponseMessage response = await PostAsync(host, name, password);
            bodies.Append(await response.Content.ReadAsStringAsync()).Append(string.Join(';', response.Headers.Select(h => string.Join(',', h.Value))));
        }

        await SendAsync((_, p, _) => throw new InvalidOperationException("bind failed for " + name + " with " + p));
        await SendAsync((_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.SourceUnavailable, null, TestUsers.SourceId)));
        await SendAsync((_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.AccountLocked, null, TestUsers.SourceId)));
        await SendAsync((_, _, _) => ValueTask.FromResult(new DirectoryCredentialResult(DirectoryCredentialStatus.Verified, user, user.IdentitySourceId)));

        Assert.Equal(4, _verifier.Calls.Count);
        Assert.All(_verifier.Calls, call => Assert.Equal(password, call.Password));
        Assert.DoesNotContain(password, host.Logs.All, StringComparison.Ordinal);
        Assert.DoesNotContain(name, host.Logs.All, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(password, bodies.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(name, bodies.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, (await RowsAsync(name)).Count);
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM audit_logs
            WHERE CONCAT(action, '|', target_id, '|', actor_name, '|', data) LIKE @password
               OR CONCAT(action, '|', target_id, '|', actor_name, '|', data) LIKE @name;
            """,
            CancellationToken.None,
            new SqlParameter("@password", "%" + password + "%"),
            new SqlParameter("@name", "%" + name + "%")));
    }

    private static string UniqueName() => $"u{Guid.NewGuid():N}@corp.example";

    private async Task<SignInTestHost> StartAsync(Dictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Yanki:Server:AllowInsecureHttp"] = "true",
        };
        foreach ((string key, string? value) in overrides ?? [])
        {
            settings[key] = value;
        }

        return await SignInTestHost.StartAsync(settings, services =>
        {
            services.AddSingleton(fixture.Resolve<SqlConnectionSource>());
            services.AddSingleton<TimeProvider>(fixture.Clock);
            services.AddSingleton<IDirectoryCredentialVerifier>(_verifier);
            services.AddSingleton<Yanki.Identity.ISignInCompleter>(_completer);
        });
    }

    private static async Task<HttpResponseMessage> PostAsync(SignInTestHost host, string userName, string password)
    {
        using HttpClient http = host.CreateClient();
        using var content = JsonContent(userName, password);
        return await http.PostAsync(new Uri(Path, UriKind.Relative), content);
    }

    private static StringContent JsonContent(string userName, string password) => new(
        System.Text.Json.JsonSerializer.Serialize(new { userName, password }),
        Encoding.UTF8,
        "application/json");

    private static async Task AssertFailedAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(FailedBody, await response.Content.ReadAsStringAsync());
        }
    }

    private async Task<List<(string Action, string Outcome)>> RowsAsync(string name)
    {
        await using SqlConnection connection = await fixture.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(
            """
            SELECT action, JSON_VALUE(data, '$.outcome') FROM audit_logs
            WHERE target_type = 'sign_in_name' AND target_id = @key ORDER BY at, id;
            """,
            connection);
        command.Parameters.AddWithValue("@key", LdapSignInName.KeyOf(name));
        await using SqlDataReader reader = await command.ExecuteReaderAsync();
        var rows = new List<(string, string)>();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        return rows;
    }
}
