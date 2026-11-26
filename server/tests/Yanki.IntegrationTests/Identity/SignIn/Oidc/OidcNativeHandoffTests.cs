using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Yanki.Core.Domain;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.SignIn.Oidc;

/// <summary>
/// The native client's path (decision K3): the system browser finishes at the callback, the app gets a
/// one-time hand-over code on its own redirect URI and exchanges it, with its PKCE verifier, for a
/// session on any node.
/// </summary>
public sealed class OidcNativeHandoffTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static CancellationToken Timeout => new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token;

    [RequiresSqlServerFact]
    public async Task A_hand_over_code_works_once_on_any_node_and_only_for_the_client_that_started()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        OidcTestHost other = await scenario.AddNodeAsync();
        int untargetedBefore = (await scenario.UntargetedAuditOutcomesAsync("auth.oidc.redeem", ct)).Count;

        (string code, string verifier) = await NativeSignInAsync(scenario, clientState: "app-state-1", ct);

        // Redeemed on another node: the code lives in SQL, not in the node that issued it.
        using (HttpResponseMessage redeemed = await scenario.RedeemAsync(other, code, verifier, ct))
        {
            Assert.Equal(HttpStatusCode.OK, redeemed.StatusCode);
            var body = await redeemed.Content.ReadFromJsonAsync<TokenBody>(ct);
            var completed = Assert.Single(other.Completer.Completed);
            Assert.Equal(completed.Token, body?.Token);
            Assert.Equal((scenario.UserId, SessionAuthMethod.Oidc), (completed.UserId, completed.Method));
        }

        // Used twice.
        using (HttpResponseMessage again = await scenario.RedeemAsync(scenario.Node, code, verifier, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        }

        // Used by another client: refused, and burnt for the right client too.
        (string intercepted, string ownerVerifier) = await NativeSignInAsync(scenario, clientState: null, ct);
        using (HttpResponseMessage thief = await scenario.RedeemAsync(scenario.Node, intercepted, NewVerifier(), ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, thief.StatusCode);
        }

        using (HttpResponseMessage owner = await scenario.RedeemAsync(scenario.Node, intercepted, ownerVerifier, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, owner.StatusCode);
        }

        // Expired before it was redeemed.
        (string late, string lateVerifier) = await NativeSignInAsync(scenario, clientState: null, ct);
        scenario.Clock.Advance(TimeSpan.FromSeconds(61));
        using (HttpResponseMessage expired = await scenario.RedeemAsync(scenario.Node, late, lateVerifier, ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        }

        // A malformed verifier never reaches the store.
        using (HttpResponseMessage malformed = await scenario.RedeemAsync(scenario.Node, "abc", "short", ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        }

        Assert.Single(other.Completer.Completed);
        Assert.Empty(scenario.Node.Completer.Completed);

        // Every refused redemption is in the audit trail, the stolen code included.
        Assert.Equal(
            ["refused:InvalidCode", "refused:InvalidCode", "refused:InvalidCode", "refused:InvalidCode", "refused:MalformedRequest"],
            (await scenario.UntargetedAuditOutcomesAsync("auth.oidc.redeem", ct)).Skip(untargetedBefore));
        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task A_user_disabled_between_callback_and_redemption_gets_no_session()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);

        (string code, string verifier) = await NativeSignInAsync(scenario, clientState: null, ct);
        scenario.Node.Directory.SetState(fixture.IdentitySourceId, scenario.ExternalId, UserState.Disabled);

        using HttpResponseMessage response = await scenario.RedeemAsync(scenario.Node, code, verifier, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(scenario.Node.Completer.Completed);
    }

    [RequiresSqlServerFact]
    public async Task A_transient_failure_after_the_state_was_spent_returns_the_app_an_error_and_is_audited()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        scenario.Node.Directory.Failure = new InvalidOperationException("directory unavailable");

        string verifier = NewVerifier();
        var browser = new TestCookies();
        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, NativeQuery(verifier, "s2"), ct);
        Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);
        using HttpResponseMessage done = await scenario.CallbackAsync(scenario.Node, browser, callback, ct);

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        var query = QueryHelpers.ParseQuery(done.Headers.Location!.Query);
        Assert.Equal("access_denied", query["error"].ToString());
        Assert.Equal("s2", query["state"].ToString());
        Assert.False(query.ContainsKey("code"));

        // A browser gets 503, not a 500 page.
        (HttpResponseMessage browserDone, _) = await scenario.SignInAsync(new TestCookies(), null, ct);
        using (browserDone)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, browserDone.StatusCode);
        }

        Assert.Empty(scenario.Node.Completer.Completed);
        Assert.Equal(
            ["auth.oidc.sign_in|error:InvalidOperationException", "auth.oidc.sign_in|error:InvalidOperationException"],
            await scenario.AuditOutcomesAsync(ct));
        scenario.AssertNothingSecretLogged();
    }

    [RequiresSqlServerFact]
    public async Task A_refused_native_sign_in_returns_an_error_to_the_app_and_no_code()
    {
        CancellationToken ct = Timeout;
        await using OidcScenario scenario = await OidcScenario.CreateAsync(fixture);
        await scenario.SeedAsync(ct);
        scenario.Provider.Customize = static t => t with { Issuer = "https://other-provider.test" };

        string verifier = NewVerifier();
        var browser = new TestCookies();
        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, NativeQuery(verifier, "s1"), ct);
        Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);
        using HttpResponseMessage done = await scenario.CallbackAsync(scenario.Node, browser, callback, ct);

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Uri app = done.Headers.Location!;
        Assert.Equal(OidcTestHost.NativeRedirectUri, app.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(app.Query);
        Assert.Equal("access_denied", query["error"].ToString());
        Assert.Equal("s1", query["state"].ToString());
        Assert.False(query.ContainsKey("code"));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM sign_in_handoffs WHERE user_id = @user;", ct, new Microsoft.Data.SqlClient.SqlParameter("@user", scenario.UserId)));
    }

    private static async Task<(string Code, string Verifier)> NativeSignInAsync(OidcScenario scenario, string? clientState, CancellationToken ct)
    {
        string verifier = NewVerifier();
        var browser = new TestCookies();
        using HttpResponseMessage start = await scenario.StartAsync(scenario.Node, browser, NativeQuery(verifier, clientState), ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Uri callback = await scenario.AuthorizeAsync(start.Headers.Location!, ct);
        using HttpResponseMessage done = await scenario.CallbackAsync(scenario.Node, browser, callback, ct);

        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Uri app = done.Headers.Location!;
        Assert.Equal(OidcTestHost.NativeRedirectUri, app.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(app.Query);
        if (clientState is not null)
        {
            Assert.Equal(clientState, query["state"].ToString());
        }

        // The browser never got a session; only the app will.
        Assert.False(done.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? cookies) &&
                     cookies.Any(static c => c.StartsWith("__Host-yanki_session=", StringComparison.Ordinal)));
        return (query["code"].ToString(), verifier);
    }

    private static string NativeQuery(string verifier, string? clientState)
    {
        string challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string query = $"?redirect_uri={Uri.EscapeDataString(OidcTestHost.NativeRedirectUri)}&code_challenge={challenge}&code_challenge_method=S256";
        return clientState is null ? query : query + "&state=" + Uri.EscapeDataString(clientState);
    }

    private static string NewVerifier() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private sealed record TokenBody(string Token);
}
