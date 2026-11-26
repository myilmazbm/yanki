using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity;
using Yanki.Identity.SignIn.Ldap;

namespace Yanki.IntegrationTests.Identity.SignIn;

/// <summary>
/// The decisions of <c>/api/v1/auth/negotiate</c> after a handshake, on the in-memory server with a fake
/// handshake (<see cref="FakeNegotiateHandler"/>): K5 (Kerberos only unless NTLM is allowed), the user by
/// SID, one refusal answer, an audit row for every attempt, and the challenge on this endpoint only.
/// The real SSPI handshake is in <see cref="NegotiateSocketTests"/>.
/// </summary>
public sealed class NegotiateSignInEndpointTests
{
    private const string Path = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/negotiate";

    private readonly FakeDirectoryUserResolver _resolver = new();
    private readonly FakeSignInCompleter _completer = new();
    private readonly InMemorySignInAuditLog _audit = new();

    [Fact]
    public async Task Without_credentials_the_endpoint_challenges_with_Negotiate_and_writes_no_row()
    {
        await using SignInTestHost host = await StartAsync(allowNtlm: false);
        using HttpClient http = host.CreateClient();

        using HttpResponseMessage response = await http.PostAsync(new Uri(Path, UriKind.Relative), null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Negotiate", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        Assert.Empty(_audit.Entries);
        Assert.Empty(_completer.Calls);
    }

    [Fact]
    public async Task No_other_endpoint_challenges_with_Negotiate()
    {
        await using SignInTestHost host = await StartAsync(allowNtlm: false);
        using HttpClient http = host.CreateClient();

        using HttpResponseMessage other = await http.PostAsync(new Uri("/api/v1/other", UriKind.Relative), null);
        using HttpResponseMessage ldap = await http.PostAsync(
            new Uri(IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/ldap", UriKind.Relative),
            new StringContent("""{"userName":"user@corp.example","password":""}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, ldap.StatusCode);
        Assert.False(other.Headers.Contains(HeaderNames.WWWAuthenticate));
        Assert.False(ldap.Headers.Contains(HeaderNames.WWWAuthenticate));
    }

    [Fact]
    public async Task Kerberos_signs_in_the_user_found_by_SID_through_the_completer()
    {
        DirectoryUser user = TestUsers.Active();
        _resolver.BySid[TestUsers.Sid(1001)] = user;
        await using SignInTestHost host = await StartAsync(allowNtlm: false);

        using HttpResponseMessage response = await PostAsync(host, "Kerberos", TestUsers.Sid(1001));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        (DirectoryUser signedIn, SessionAuthMethod method) = Assert.Single(_completer.Calls);
        Assert.Equal(user.UserId, signedIn.UserId);
        Assert.Equal(SessionAuthMethod.Kerberos, method);
        Assert.Equal(TestUsers.Sid(1001), Assert.Single(_resolver.Lookups));

        SignInAuditEntry row = Assert.Single(_audit.Entries);
        Assert.Equal(SignInAuditActions.NegotiateSucceeded, row.Action);
        Assert.Equal(SessionAuthMethod.Kerberos, row.Method);
        Assert.Equal(user.UserId, row.UserId);
        Assert.Null(row.Sid);
        Assert.Contains(host.Logs.Lines, l => l.Contains("[2411]", StringComparison.Ordinal) && l.Contains("Kerberos", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ntlm_is_refused_by_default_and_the_log_says_NTLM()
    {
        _resolver.BySid[TestUsers.Sid(1002)] = TestUsers.Active();
        await using SignInTestHost host = await StartAsync(allowNtlm: false);

        using HttpResponseMessage response = await PostAsync(host, "NTLM", TestUsers.Sid(1002));

        await AssertRefusedAsync(response);
        Assert.Empty(_resolver.Lookups);
        SignInAuditEntry row = Assert.Single(_audit.Entries);
        Assert.Equal(SignInAuditActions.NegotiateRefused, row.Action);
        Assert.Equal("ntlm_not_allowed", row.Outcome);
        Assert.Equal(SessionAuthMethod.Ntlm, row.Method);
        Assert.Contains(host.Logs.Lines, l => l.Contains("[2412]", StringComparison.Ordinal) && l.Contains("NTLM", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ntlm_signs_in_when_configuration_allows_it()
    {
        _resolver.BySid[TestUsers.Sid(1003)] = TestUsers.Active();
        await using SignInTestHost host = await StartAsync(allowNtlm: true);

        using HttpResponseMessage response = await PostAsync(host, "NTLM", TestUsers.Sid(1003));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SessionAuthMethod.Ntlm, Assert.Single(_completer.Calls).Method);
        Assert.Equal(SessionAuthMethod.Ntlm, Assert.Single(_audit.Entries).Method);
    }

    [Theory]
    [InlineData("Negotiate", "unknown_package")]
    [InlineData("Basic", "unknown_package")]
    [InlineData("Kerberos", "unknown_user")]
    [InlineData("Kerberos", "user_not_active")]
    [InlineData("Kerberos", "no_sid")]
    public async Task Every_refusal_has_the_same_answer_and_an_audit_row(string package, string outcome)
    {
        string sid = TestUsers.Sid(2000);
        if (outcome == "user_not_active")
        {
            _resolver.BySid[sid] = TestUsers.Disabled();
        }

        await using SignInTestHost host = await StartAsync(allowNtlm: true);

        using HttpResponseMessage response = await PostAsync(host, package, outcome == "no_sid" ? string.Empty : sid);

        await AssertRefusedAsync(response);
        Assert.Empty(_completer.Calls);
        SignInAuditEntry row = Assert.Single(_audit.Entries);
        Assert.Equal(SignInAuditActions.NegotiateRefused, row.Action);
        Assert.Equal(outcome, row.Outcome);

        // The SID is kept only where no Yanki user exists, so the administrator can tell who tried.
        Assert.Equal(outcome == "unknown_user" ? sid : null, row.Sid);
    }

    [Fact]
    public async Task A_failing_directory_is_503_and_an_error_row_not_a_refusal()
    {
        _resolver.Throw = true;
        await using SignInTestHost host = await StartAsync(allowNtlm: false);

        using HttpResponseMessage response = await PostAsync(host, "Kerberos", TestUsers.Sid(1004));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(SignInAuditActions.NegotiateError, Assert.Single(_audit.Entries).Action);
        Assert.DoesNotContain("directory down", host.Logs.All, StringComparison.Ordinal);
    }

    private async Task<SignInTestHost> StartAsync(bool allowNtlm) =>
        await SignInTestHost.StartAsync(
            new Dictionary<string, string?>
            {
                ["Yanki:Identity:Negotiate:AllowNtlm"] = allowNtlm ? "true" : "false",
                ["Yanki:Server:AllowInsecureHttp"] = "true",
            },
            services =>
            {
                services.AddSingleton<IDirectoryUserResolver>(_resolver);
                services.AddSingleton<Yanki.Identity.ISignInCompleter>(_completer);
                services.AddSingleton<ISignInAuditLog>(_audit);
                services.AddSingleton<IDirectoryCredentialVerifier>(new FakeDirectoryCredentialVerifier());
            });

    private static async Task<HttpResponseMessage> PostAsync(SignInTestHost host, string package, string sid)
    {
        using HttpClient http = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Path, UriKind.Relative));
        request.Headers.Add(FakeNegotiateHandler.Header, $"{package};{sid}");
        return await http.SendAsync(request);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains(HeaderNames.WWWAuthenticate));
        Assert.Equal("""{"title":"Sign-in refused.","status":403,"code":"sign_in_refused"}""", await response.Content.ReadAsStringAsync());
    }
}
