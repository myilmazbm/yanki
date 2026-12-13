using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yanki.Core.Configuration;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;
using Yanki.Identity.Sessions;
using Yanki.Identity.SignIn.Ldap;
using Yanki.IntegrationTests.Identity.SignIn;

namespace Yanki.IntegrationTests.Identity;

/// <summary>
/// m4-closing-debts, the lead's decision D1: the three places that answer 503 after catching broadly (the LDAP sign-in, the
/// Negotiate sign-in, the session lookup) keep their 503; their own line is Warning for an exception they expect from
/// their dependency and Error, with the exception, for any other (a sign-in writes its type and stack trace, never its
/// message). The request line of a 503 is Warning, so without this a defect there would leave no Error line at all.
/// </summary>
public sealed class DependencyFailureLevelTests
{
    private const string LdapPath = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/ldap";
    private const string NegotiatePath = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/negotiate";
    private const string SessionPath = "/api/v1/needs-session";

    [Fact]
    public async Task The_ldap_sign_in_writes_2404_at_warning_for_the_directory_and_at_error_with_its_type_and_stack_for_a_defect()
    {
        (HttpStatusCode status, string line) = await LdapAsync(new LdapOperationException(LdapFailure.Unavailable, 81, null));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertWarningByTypeOnly(line, nameof(LdapOperationException));

        (status, line) = await LdapAsync(new NotSupportedException("defect in the sign-in"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertErrorWithTypeAndStackOnly(line, "System.NotSupportedException");
    }

    [Fact]
    public async Task The_negotiate_sign_in_writes_2415_at_warning_for_the_directory_and_at_error_with_its_type_and_stack_for_a_defect()
    {
        (HttpStatusCode status, string line) = await NegotiateAsync(new DirectoryUnavailableException("directory down"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertWarningByTypeOnly(line, nameof(DirectoryUnavailableException));
        Assert.DoesNotContain("directory down", line, StringComparison.Ordinal);

        (status, line) = await NegotiateAsync(new NotSupportedException("defect in the sign-in"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        AssertErrorWithTypeAndStackOnly(line, "System.NotSupportedException");
    }

    [Fact]
    public async Task The_session_lookup_writes_2109_at_warning_for_sql_and_its_own_not_yet_and_at_error_for_another_invalid_operation()
    {
        // A time-out, the lookup's own "not checked yet", and an InvalidOperationException SqlClient itself threw (a command
        // on a connection that was never opened stands in for an exhausted pool): all expected.
        Exception[] expectedFailures = [new TimeoutException("slow"), new SessionLookupUnavailableException(), SqlClientInvalidOperation()];
        foreach (Exception expected in expectedFailures)
        {
            (HttpStatusCode status, string line) = await SessionAsync(expected);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.StartsWith("Warning ", line, StringComparison.Ordinal);
        }

        // The same type thrown by our own code is a defect: still 503 (fail closed), now an Error line with the exception.
        (HttpStatusCode defectStatus, string defectLine) = await SessionAsync(new InvalidOperationException("defect in the lookup"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, defectStatus);
        AssertErrorWithException(defectLine, "System.InvalidOperationException: defect in the lookup");
    }

    private static void AssertWarningByTypeOnly(string line, string exceptionType)
    {
        Assert.StartsWith("Warning ", line, StringComparison.Ordinal);
        Assert.Contains("(" + exceptionType + ")", line, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", line, StringComparison.Ordinal);
    }

    private static void AssertErrorWithException(string line, string exceptionText)
    {
        Assert.StartsWith("Error ", line, StringComparison.Ordinal);
        Assert.Contains("\n" + exceptionText, line, StringComparison.Ordinal);
    }

    /// <summary>
    /// A sign-in's defect: Error with the exception's type and stack trace, never its message (the call it came from carried
    /// the name and the password).
    /// </summary>
    private static void AssertErrorWithTypeAndStackOnly(string line, string exceptionType)
    {
        Assert.StartsWith("Error ", line, StringComparison.Ordinal);
        Assert.Contains("\n" + exceptionType + ": (message withheld", line, StringComparison.Ordinal);
        Assert.Contains("   at ", line, StringComparison.Ordinal);
        Assert.DoesNotContain("defect in the sign-in", line, StringComparison.Ordinal);
    }

    private static InvalidOperationException SqlClientInvalidOperation()
    {
        using var connection = new SqlConnection();
        using var command = new SqlCommand("SELECT 1;", connection);
        return Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
    }

    private static async Task<(HttpStatusCode Status, string Line)> LdapAsync(Exception failure)
    {
        var verifier = new FakeDirectoryCredentialVerifier { Handler = (_, _, _) => throw failure };
        await using SignInTestHost host = await StartSignInAsync(services => services.AddSingleton<IDirectoryCredentialVerifier>(verifier));
        using HttpClient http = host.CreateClient();
        using var body = new StringContent("""{"userName":"user@corp.example","password":"Not-The-Password-1"}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PostAsync(new Uri(LdapPath, UriKind.Relative), body);
        return (response.StatusCode, Assert.Single(host.Logs.Lines, l => l.Contains("[2404]", StringComparison.Ordinal)));
    }

    private static async Task<(HttpStatusCode Status, string Line)> NegotiateAsync(Exception failure)
    {
        var resolver = new FakeDirectoryUserResolver { Throw = true, Failure = failure };
        await using SignInTestHost host = await StartSignInAsync(services => services.AddSingleton<IDirectoryUserResolver>(resolver));
        using HttpClient http = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(NegotiatePath, UriKind.Relative));
        request.Headers.Add(FakeNegotiateHandler.Header, "Kerberos;" + TestUsers.Sid(1004));
        using HttpResponseMessage response = await http.SendAsync(request);
        return (response.StatusCode, Assert.Single(host.Logs.Lines, l => l.Contains("[2415]", StringComparison.Ordinal)));
    }

    private static Task<SignInTestHost> StartSignInAsync(Action<IServiceCollection> directory) =>
        SignInTestHost.StartAsync(
            new Dictionary<string, string?> { ["Yanki:Server:AllowInsecureHttp"] = "true" },
            services =>
            {
                services.AddSingleton<ISignInAuditLog>(new InMemorySignInAuditLog());
                services.AddSingleton<ISignInCompleter>(new FakeSignInCompleter());
                services.AddSingleton<IDirectoryUserResolver>(new FakeDirectoryUserResolver());
                services.AddSingleton<IDirectoryCredentialVerifier>(new FakeDirectoryCredentialVerifier());
                directory(services);
            });

    /// <summary>The session scheme alone on a test server, with an authenticator that throws <paramref name="failure"/>.</summary>
    private static async Task<(HttpStatusCode Status, string Line)> SessionAsync(Exception failure)
    {
        const string scheme = "test-session";
        var logs = new CapturingLoggerProvider();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.Configure<ServerOptions>(options => options.PublicUrl = "https://yanki.test");
        builder.Services.AddSingleton<SessionCookieOrigins>();
        builder.Services.AddSingleton<ISessionAuthenticator>(new ThrowingAuthenticator(failure));
        builder.Services
            .AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(scheme, displayName: null, configureOptions: null);
        builder.Services.AddAuthorization();

        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet(SessionPath, () => "ok").RequireAuthorization(policy => policy.AddAuthenticationSchemes(scheme).RequireAuthenticatedUser());
        await app.StartAsync();

        using HttpClient http = app.GetTestServer().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(SessionPath, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "token");
        using HttpResponseMessage response = await http.SendAsync(request);
        await app.StopAsync();
        return (response.StatusCode, Assert.Single(logs.Lines, l => l.Contains("[2109]", StringComparison.Ordinal)));
    }

    private sealed class ThrowingAuthenticator(Exception failure) : ISessionAuthenticator
    {
        public ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken) =>
            ValueTask.FromException<SessionPrincipal?>(failure);
    }
}
