using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Identity.SignIn.Oidc;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>
/// The server as relying party (decision K3) against the in-process fake provider: the browser path and
/// every negative case of <c>docs/m1-plan.md</c> section 4 "OIDC". Not verified against a real ADFS.
/// </summary>
public sealed class OidcSignInTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token;

    [RequiresSqlServerFact]
    public async Task A_browser_ends_with_the_session_cookie_and_the_exact_registered_redirect_uri()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        var browser = new TestCookies();

        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, "?return_path=/chats/1", ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        string setCookie = Assert.Single(start.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-yanki_oidc_", setCookie, StringComparison.Ordinal);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("no-store", start.Headers.CacheControl?.ToString());

        Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);

        // The browser reached the node under another host name: the redirect URI still comes from the
        // public url, exactly as registered, or the provider would have refused it.
        IReadOnlyDictionary<string, string> authorize = scenario.Provider.LastAuthorizeRequest;
        Assert.Equal("https://yanki.test/api/v1/auth/oidc/callback", authorize["redirect_uri"]);
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.Equal("code", authorize["response_type"]);
        Assert.Equal("openid profile", authorize["scope"]);
        Assert.False(string.IsNullOrEmpty(authorize["nonce"]));

        using HttpResponseMessage done = await scenario.CallbackAsync(scenario.Node, browser, callback, ct);

        Assert.Equal(HttpStatusCode.SeeOther, done.StatusCode);
        Assert.Equal("/chats/1", done.Headers.Location?.ToString());
        Assert.Contains(done.Headers.GetValues("Set-Cookie"), static c => c.StartsWith("__Host-yanki_session=", StringComparison.Ordinal));
        Assert.Empty(await done.Content.ReadAsByteArrayAsync(ct));
        Assert.DoesNotContain(browser.All.Keys, static name => name.StartsWith("__Host-yanki_oidc_", StringComparison.Ordinal));

        var completed = Assert.Single(scenario.Node.Completer.Completed);
        Assert.Equal((scenario.UserId, SessionAuthMethod.Oidc), (completed.UserId, completed.Method));

        // Mapped from the immutable claim of the configured directory source, not from the UPN in the token.
        Assert.Equal((fixture.IdentitySourceId, scenario.ExternalId), Assert.Single(scenario.Node.Directory.Lookups));
        Assert.Equal(["sign_in.oidc|success"], await scenario.AuditOutcomesAsync(ct));
        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task A_failed_audit_write_neither_undoes_a_browser_sign_in_nor_turns_a_refusal_into_a_500()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        var browser = new TestCookies();

        // A transient SQL failure on the audit insert, after the session was issued (review finding oidc-5).
        string trigger = "tr_refuse_oidc_audit_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(
            $"CREATE TRIGGER {trigger} ON audit_logs AFTER INSERT AS " +
            $"IF EXISTS (SELECT 1 FROM inserted WHERE target_id = '{scenario.SourceId:D}') THROW 50000, 'audit refused', 1;",
            ct);
        try
        {
            using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, null, ct);
            Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);
            using HttpResponseMessage done = await scenario.CallbackAsync(scenario.Node, browser, callback, ct);

            // The session the completer issued still reaches the browser.
            Assert.Equal(HttpStatusCode.SeeOther, done.StatusCode);
            Assert.Contains(done.Headers.GetValues("Set-Cookie"), static c => c.StartsWith("__Host-yanki_session=", StringComparison.Ordinal));

            // The same callback again is refused; its refused audit row fails too, and the answer stays the refusal.
            using HttpResponseMessage replayed = await scenario.CallbackAsync(scenario.Node, browser, callback, ct);
            Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
        }
        finally
        {
            await ExecuteAsync($"DROP TRIGGER {trigger};", CancellationToken.None);
        }

        Assert.Empty(await scenario.AuditOutcomesAsync(ct));
        Assert.Equal(2, scenario.Node.Logs.Lines.Count(static line => line.Contains("Writing the OIDC audit entry", StringComparison.Ordinal)));
    }

    [RequiresSqlServerFact]
    public async Task A_sign_in_started_on_one_node_finishes_on_another()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        OidcTestHost other = await scenario.AddNodeAsync();
        var browser = new TestCookies();

        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, null, ct);
        Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);
        using HttpResponseMessage done = await scenario.CallbackAsync(other, browser, callback, ct);

        Assert.Equal(HttpStatusCode.SeeOther, done.StatusCode);
        Assert.Equal("/", done.Headers.Location?.ToString());
        Assert.Single(other.Completer.Completed);
        scenario.AssertNothingSecretLogged();
    }

    public static TheoryData<string, Func<FakeTokenSpec, FakeTokenSpec>> RefusedTokens => new()
    {
        { "wrong issuer", static t => t with { Issuer = "https://other-provider.test" } },
        { "no issuer", static t => t with { Issuer = null } },
        { "wrong audience", static t => t with { Audiences = ["another-client"] } },
        { "no audience", static t => t with { Audiences = null } },
        { "several audiences without azp", static t => t with { Audiences = [FakeOpenIdProvider.ClientId, "another-client"] } },
        { "azp of another client", static t => t with { AuthorizedParty = "another-client" } },
        { "expired beyond the skew", static t => t with { Expires = t.Expires!.Value.AddMinutes(-7) } },
        { "no expiry", static t => t with { Expires = null } },
        { "not yet valid", static t => t with { NotBefore = t.Expires } },
        { "alg none", static t => t with { Signing = FakeSigning.None } },
        { "HS256 with the client secret", static t => t with { Signing = FakeSigning.SymmetricWithClientSecret } },
        { "signed with a key the provider never published", static t => t with { Signing = FakeSigning.UnpublishedKey } },
        { "published key under an algorithm the source does not allow (RS512)", static t => t with { Signing = FakeSigning.PublishedKeyWithAnotherAlgorithm } },
        { "replayed nonce of another sign-in", static t => t with { Nonce = "nonce-of-an-earlier-sign-in-0123456789" } },
        { "no nonce", static t => t with { Nonce = null } },
        { "no immutable user claim (only a upn)", static t => t with { Claims = new Dictionary<string, object?> { [FakeOpenIdProvider.UserIdClaim] = null } } },
    };

    [RequiresSqlServerTheory]
    [MemberData(nameof(RefusedTokens))]
    public async Task An_id_token_that_fails_validation_is_refused(string reason, Func<FakeTokenSpec, FakeTokenSpec> tamper)
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        scenario.Provider.Customize = tamper;

        (HttpResponseMessage response, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, reason);
            Assert.False(response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies) &&
                         cookies.Any(static c => c.StartsWith("__Host-yanki_session=", StringComparison.Ordinal)), reason);
        }

        Assert.Empty(scenario.Node.Completer.Completed);
        Assert.Equal(1, scenario.Provider.TokenRequests);
        string outcome = Assert.Single(await scenario.AuditOutcomesAsync(ct));
        Assert.StartsWith("sign_in.oidc|refused:", outcome, StringComparison.Ordinal);
        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task The_nonce_of_an_earlier_sign_in_is_refused()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);

        (HttpResponseMessage first, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        first.Dispose();
        string earlierNonce = scenario.Provider.LastAuthorizeRequest["nonce"];
        scenario.Provider.Customize = t => t with { Nonce = earlierNonce };

        (HttpResponseMessage second, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (second)
        {
            Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        }

        Assert.Single(scenario.Node.Completer.Completed);
        Assert.Equal(["sign_in.oidc|success", "sign_in.oidc|refused:NonceMismatch"], await scenario.AuditOutcomesAsync(ct));
    }

    [RequiresSqlServerFact]
    public async Task Rotated_signing_keys_are_fetched_again_and_the_old_key_stops_working()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);

        (HttpResponseMessage first, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (first)
        {
            Assert.Equal(HttpStatusCode.SeeOther, first.StatusCode);
        }

        int fetches = scenario.Provider.MetadataRequests;
        scenario.Clock.Advance(TimeSpan.FromMinutes(2));
        scenario.Provider.RotateSigningKey();

        (HttpResponseMessage second, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (second)
        {
            Assert.Equal(HttpStatusCode.SeeOther, second.StatusCode);
        }

        Assert.Equal(fetches + 1, scenario.Provider.MetadataRequests);
        Assert.Equal(2, scenario.Node.Completer.Completed.Count);

        // A token still signed with the retired key no longer validates: the published set is the only trust.
        scenario.Provider.Customize = static t => t with { Signing = FakeSigning.RetiredKey };
        (HttpResponseMessage third, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (third)
        {
            Assert.Equal(HttpStatusCode.BadRequest, third.StatusCode);
        }

        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task A_state_is_used_once_only_in_its_browser_and_only_in_time()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);

        // Replay: the same callback with the correlation cookie the browser had before it was spent.
        var browser = new TestCookies();
        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, null, ct);
        Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);
        var keptCookies = new TestCookies();
        foreach ((string name, string value) in browser.All)
        {
            keptCookies.Set(name, value);
        }

        using (HttpResponseMessage first = await scenario.CallbackAsync(scenario.Node, browser, callback, ct))
        {
            Assert.Equal(HttpStatusCode.SeeOther, first.StatusCode);
        }

        using (HttpResponseMessage replay = await scenario.CallbackAsync(scenario.Node, keptCookies, callback, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        }

        // Another browser (login CSRF): a genuine state without its correlation cookie.
        using HttpResponseMessage start2 = await scenario.StartAsync(scenario.Node, new TestCookies(), null, ct);
        Uri callback2 = await scenario.AuthorizeAsync(start2.Headers.Location!, ct);
        using (HttpResponseMessage foreign = await scenario.CallbackAsync(scenario.Node, new TestCookies(), callback2, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        }

        // Forged state.
        var forged = new Uri(QueryHelpers.AddQueryString(callback2.GetLeftPart(UriPartial.Path), new Dictionary<string, string?>
        {
            ["code"] = "x",
            ["state"] = "not-a-protected-state",
        }));
        using (HttpResponseMessage bad = await scenario.CallbackAsync(scenario.Node, new TestCookies(), forged, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        // Expired: the user took longer than the state lifetime at the provider.
        var slow = new TestCookies();
        using HttpResponseMessage start3 = await scenario.StartAsync(scenario.Node, slow, null, ct);
        Uri callback3 = await scenario.AuthorizeAsync(start3.Headers.Location!, ct);
        scenario.Clock.Advance(TimeSpan.FromMinutes(11));
        using (HttpResponseMessage late = await scenario.CallbackAsync(scenario.Node, slow, callback3, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, late.StatusCode);
        }

        Assert.Single(scenario.Node.Completer.Completed);
        Assert.Equal(1, scenario.Provider.TokenRequests);
        Assert.Equal(
            ["sign_in.oidc|success", "sign_in.oidc|refused:StateReplayed", "sign_in.oidc|refused:CorrelationMismatch", "sign_in.oidc|refused:StateExpired"],
            await scenario.AuditOutcomesAsync(ct));
        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task A_user_that_does_not_resolve_or_is_not_active_is_refused_and_not_created()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        int users = await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM users;", ct);

        scenario.Provider.Subject = Guid.NewGuid().ToString("D");
        (HttpResponseMessage unknown, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (unknown)
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        }

        scenario.Provider.Subject = scenario.ExternalId;
        scenario.Node.Directory.SetState(fixture.IdentitySourceId, scenario.ExternalId, UserState.Disabled);
        (HttpResponseMessage disabled, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (disabled)
        {
            Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
        }

        Assert.Empty(scenario.Node.Completer.Completed);
        Assert.Equal(users, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM users;", ct));
        Assert.Equal(
            ["sign_in.oidc|refused:UnknownUser", "sign_in.oidc|refused:InactiveUser"],
            await scenario.AuditOutcomesAsync(ct));
    }

    [RequiresSqlServerFact]
    public async Task A_return_path_or_native_redirect_uri_that_is_not_an_exact_match_is_refused_before_anything_starts()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        string[] refused =
        [
            "?return_path=//evil.example/",
            "?return_path=/\\evil.example",
            "?return_path=https://evil.example/",
            "?return_path=chats",
            $"?redirect_uri=yanki://auth/oidc/&code_challenge={Challenge}&code_challenge_method=S256",
            $"?redirect_uri=YANKI://auth/oidc&code_challenge={Challenge}&code_challenge_method=S256",
            $"?redirect_uri=yanki://auth/oidc?x=1&code_challenge={Challenge}&code_challenge_method=S256",
            $"?redirect_uri=yanki://auth/oidc.evil&code_challenge={Challenge}&code_challenge_method=S256",
            $"?redirect_uri={Uri.EscapeDataString("https://evil.example/cb")}&code_challenge={Challenge}&code_challenge_method=S256",
            $"?redirect_uri=yanki://auth/oidc&code_challenge={Challenge}&code_challenge_method=plain",
            $"?redirect_uri=yanki://auth/oidc&code_challenge=short&code_challenge_method=S256",
            $"?redirect_uri=yanki://auth/oidc",
            $"?code_challenge={Challenge}&code_challenge_method=S256",
            $"?redirect_uri=yanki://auth/oidc&redirect_uri=yanki://auth/oidc&code_challenge={Challenge}&code_challenge_method=S256",
        ];

        foreach (string query in refused)
        {
            var browser = new TestCookies();
            using HttpResponseMessage response = await scenario.StartAsync(scenario.Node, browser, query, ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, query);
            Assert.Empty(browser.All);
        }

        using HttpResponseMessage accepted = await scenario.StartAsync(
            scenario.Node, new TestCookies(), $"?redirect_uri=yanki://auth/oidc&code_challenge={Challenge}&code_challenge_method=S256", ct);
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
    }

    [RequiresSqlServerFact]
    public async Task A_completer_that_does_not_set_the_cookie_leaves_the_browser_without_a_token()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        scenario.Node.Completer.SetCookieForBrowser = false;

        (HttpResponseMessage response, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (response)
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            string body = await response.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("session-token-", body, StringComparison.Ordinal);
        }

        Assert.Equal(["sign_in.oidc|refused:CookieNotSet"], await scenario.AuditOutcomesAsync(ct));
        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task Where_the_web_application_is_served_a_failed_browser_return_lands_on_its_sign_in_page_with_a_fixed_code()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        scenario.Node.Services.GetRequiredService<OidcWebSignInPage>().Enable(new Uri(OidcTestHost.PublicUrl));

        // A forged return carrying markup and an outside address: nothing of the request travels.
        var forged = new Uri(
            "https://yanki.test/api/v1/auth/oidc/callback?code=x&state=%3Cscript%3E&error=https%3A%2F%2Fevil.example%2F");
        using (HttpResponseMessage response = await scenario.CallbackAsync(scenario.Node, new TestCookies(), forged, ct))
        {
            await AssertSignInPageAsync(response, "oidc_expired", ct);
        }

        scenario.Provider.Subject = Guid.NewGuid().ToString("D");
        (HttpResponseMessage unknown, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (unknown)
        {
            await AssertSignInPageAsync(unknown, "oidc_account", ct);
        }

        scenario.Provider.Subject = scenario.ExternalId;
        scenario.Node.Directory.Failure = new InvalidOperationException("directory unavailable");
        (HttpResponseMessage transient, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (transient)
        {
            await AssertSignInPageAsync(transient, "oidc_unavailable", ct);
        }

        scenario.Node.Directory.Failure = null;
        scenario.Node.Completer.SetCookieForBrowser = false;
        var browser = new TestCookies();
        (HttpResponseMessage noCookie, _) = await scenario.SignInAsync(browser, null, ct);
        using (noCookie)
        {
            await AssertSignInPageAsync(noCookie, "oidc_failed", ct);
            Assert.DoesNotContain(browser.All.Keys, static name => name.StartsWith("__Host-yanki_", StringComparison.Ordinal));
        }

        Assert.Equal(
            ["sign_in.oidc|refused:UnknownUser", "sign_in.oidc|error:InvalidOperationException", "sign_in.oidc|refused:CookieNotSet"],
            await scenario.AuditOutcomesAsync(ct));

        static async Task AssertSignInPageAsync(HttpResponseMessage response, string code, CancellationToken ct)
        {
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
            Assert.Equal(new Uri("https://yanki.test/signin?error=" + code), response.Headers.Location);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
        }
    }

    [RequiresSqlServerFact]
    public async Task A_client_address_over_the_rate_limit_gets_429_before_anything_runs()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        OidcTestHost limited = await scenario.AddNodeAsync(settings: new Dictionary<string, string?>
        {
            ["Yanki:Identity:Oidc:RateLimitPermits"] = "2",
            ["Yanki:Identity:Oidc:RateLimitWindow"] = "01:00:00",
        });

        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage allowed = await scenario.StartAsync(limited, new TestCookies(), null, ct);
            Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        }

        var browser = new TestCookies();
        using HttpResponseMessage refused = await scenario.StartAsync(limited, browser, null, ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Empty(browser.All);

        int tokenRequests = scenario.Provider.TokenRequests;
        using HttpClient client = limited.CreateBrowser();
        using HttpResponseMessage callback = await client.GetAsync("/api/v1/auth/oidc/callback?code=x&state=y", ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, callback.StatusCode);
        Assert.Equal(tokenRequests, scenario.Provider.TokenRequests);
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using Microsoft.Data.SqlClient.SqlConnection connection = await fixture.OpenAsync(ct);
        await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
