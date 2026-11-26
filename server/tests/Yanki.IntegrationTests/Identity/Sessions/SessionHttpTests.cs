using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Core.Sessions;
using Yanki.Identity;
using Yanki.Identity.Sessions;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// The <c>YankiSession</c> HTTP scheme, the sign-in completer and the session endpoints on a real
/// node (docs/m1-plan.md section 4, "Çerez/Origin (K7)" and "Loglama").
/// </summary>
/// <remarks>
/// Not run in parallel with other classes: one test reads the node's own log file, and while other
/// in-process hosts start and stop at the same time, the host's Serilog setup lets log events of one
/// host land in another host's sink (seen as a missing event or a file still held open).
/// </remarks>
[Collection(SessionLogFileGroup.Name)]
public sealed class SessionHttpTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    /// <summary>
    /// Reads a log file the Serilog file sink may still hold open: with several hosts in one test
    /// process, a stopped host's logger is not always closed at once, and a plain read then fails
    /// with a sharing violation depending on test order.
    /// </summary>
    private static async Task<string> ReadSharedAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private const string ProbeRoute = "/test/session-probe";
    private const string SignInRoute = "/test/sign-in";
    private const string Foreign = "https://evil.example";

    [RequiresSqlServerFact]
    public async Task A_cookie_on_a_state_changing_request_is_looked_up_only_from_the_public_origin()
    {
        var counting = new CountingAuthenticator();
        await using SessionNodeHost node = await StartAsync(counting);
        using HttpClient http = node.Server.CreateClient();
        const string Cookie = "cookie-token";

        // Refused before any lookup: foreign, missing, duplicated, opaque or decorated Origin.
        string?[][] refusedOrigins = [[Foreign], [], [SessionNodeHost.PublicUrl, SessionNodeHost.PublicUrl], ["null"], [SessionNodeHost.PublicUrl + "/"]];
        foreach (string?[] origins in refusedOrigins)
        {
            foreach (HttpMethod method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch, HttpMethod.Options })
            {
                using HttpResponseMessage refused = await SendAsync(http, method, cookie: Cookie, bearer: null, origins);
                Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            }
        }

        Assert.Equal(0, counting.Calls);

        // From the public origin the cookie is looked up, as a cookie.
        using (HttpResponseMessage allowed = await SendAsync(http, HttpMethod.Post, Cookie, bearer: null, [SessionNodeHost.PublicUrl]))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        Assert.Equal((1, SessionCredentialKind.Cookie), (counting.Calls, counting.LastKind));

        // GET and HEAD never change state and carry no Origin when same-origin: no Origin needed.
        using (HttpResponseMessage get = await SendAsync(http, HttpMethod.Get, Cookie, bearer: null, []))
        {
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }

        using (HttpResponseMessage head = await SendAsync(http, HttpMethod.Head, Cookie, bearer: null, []))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        }

        Assert.Equal(3, counting.Calls);

        // Bearer is explicit, so the Origin does not matter, and it wins over a cookie.
        using (HttpResponseMessage bearer = await SendAsync(http, HttpMethod.Post, Cookie, bearer: "bearer-token", [Foreign]))
        {
            Assert.Equal(HttpStatusCode.OK, bearer.StatusCode);
        }

        Assert.Equal((4, SessionCredentialKind.Bearer, "bearer-token"), (counting.Calls, counting.LastKind, counting.LastToken));
    }

    [RequiresSqlServerFact]
    public async Task Only_endpoints_that_require_a_session_run_the_session_handler()
    {
        var counting = new CountingAuthenticator();
        await using SessionNodeHost node = await StartAsync(counting);
        using HttpClient http = node.Server.CreateClient();

        foreach (string path in new[] { "/api/v1/ping", "/healthz" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "anything");
            request.Headers.Add("Cookie", $"{SessionCookie.Name}=anything");
            using HttpResponseMessage response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(0, counting.Calls);
    }

    [RequiresSqlServerFact]
    public async Task A_rejected_session_is_401_for_bearer_and_a_lookup_failure_is_503()
    {
        var counting = new CountingAuthenticator { Reject = true };
        await using SessionNodeHost node = await StartAsync(counting);
        using HttpClient http = node.Server.CreateClient();

        using (HttpResponseMessage rejected = await SendAsync(http, HttpMethod.Get, cookie: null, bearer: "x", []))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            Assert.Equal("Bearer", Assert.Single(rejected.Headers.WwwAuthenticate).Scheme);
        }

        using (HttpResponseMessage none = await SendAsync(http, HttpMethod.Get, cookie: null, bearer: null, []))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
            Assert.DoesNotContain(none.Headers.WwwAuthenticate, h => h.Scheme is "Negotiate" or "NTLM");
        }

        counting.Reject = false;
        counting.Fail = true;
        using HttpResponseMessage unavailable = await SendAsync(http, HttpMethod.Get, cookie: null, bearer: "x", []);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    }

    [RequiresSqlServerFact]
    public async Task Sign_in_sets_a_host_only_http_only_secure_cookie_or_returns_the_token_on_request()
    {
        await using SessionNodeHost node = await StartAsync(authenticator: null);
        using HttpClient http = node.Server.CreateClient();
        Guid userId = (await fixture.CreateUsersAsync(1, "completer-", CancellationToken.None))[0];

        // Browser: the token only in the cookie.
        using HttpResponseMessage browser = await http.PostAsync(new Uri($"{SignInRoute}?user={userId}", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, browser.StatusCode);
        Assert.Equal("no-store", browser.Headers.CacheControl?.ToString());
        string setCookie = Assert.Single(browser.Headers.GetValues("Set-Cookie"));
        string cookieValue = setCookie[(SessionCookie.Name.Length + 1)..setCookie.IndexOf(';', StringComparison.Ordinal)];
        string[] attributes = setCookie.ToLowerInvariant().Split("; ");
        Assert.StartsWith(SessionCookie.Name + "=", setCookie, StringComparison.Ordinal);
        Assert.Contains("path=/", attributes);
        Assert.Contains("secure", attributes);
        Assert.Contains("httponly", attributes);
        Assert.Contains("samesite=lax", attributes);
        Assert.Contains(attributes, a => a.StartsWith("expires=", StringComparison.Ordinal));
        Assert.DoesNotContain(attributes, a => a.StartsWith("domain=", StringComparison.Ordinal));
        SignInResponse? browserBody = await browser.Content.ReadFromJsonAsync<SignInResponse>();
        Assert.Null(browserBody!.Token);
        Assert.DoesNotContain(cookieValue, await browser.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Bearer client: the token in the body, no cookie.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{SignInRoute}?user={userId}");
        request.Headers.Add(SessionDelivery.HeaderName, SessionDelivery.Bearer);
        using HttpResponseMessage native = await http.SendAsync(request);
        Assert.False(native.Headers.Contains("Set-Cookie"));
        SignInResponse? nativeBody = await native.Content.ReadFromJsonAsync<SignInResponse>();
        Assert.NotNull(nativeBody!.Token);
        Assert.NotEqual(cookieValue, nativeBody.Token);
        Assert.NotEqual(browserBody.SessionId, nativeBody.SessionId);
    }

    [RequiresSqlServerFact]
    public async Task Sign_out_revokes_the_session_and_clears_the_cookie_and_nothing_secret_is_logged()
    {
        string logDirectory = Path.Combine(Path.GetTempPath(), "yanki-tests", "session-logs-" + Guid.NewGuid().ToString("N"));
        Guid userId = (await fixture.CreateUsersAsync(1, "signout-", CancellationToken.None))[0];
        string bearerToken;
        string cookieToken;

        await using (SessionNodeHost node = await StartAsync(authenticator: null, $"Yanki:Logging:Directory={logDirectory}", "Yanki:Logging:MinimumLevel=Debug"))
        {
            using HttpClient http = node.Server.CreateClient();

            using var signIn = new HttpRequestMessage(HttpMethod.Post, $"{SignInRoute}?user={userId}");
            signIn.Headers.Add(SessionDelivery.HeaderName, SessionDelivery.Bearer);
            using HttpResponseMessage signedIn = await http.SendAsync(signIn);
            bearerToken = (await signedIn.Content.ReadFromJsonAsync<SignInResponse>())!.Token!;

            using (HttpResponseMessage current = await SendAsync(http, HttpMethod.Get, "/api/v1/auth/session", cookie: null, bearerToken, []))
            {
                Assert.Equal(HttpStatusCode.OK, current.StatusCode);
                Assert.Equal(userId, (await current.Content.ReadFromJsonAsync<CurrentSessionResponse>())!.UserId);
            }

            using (HttpResponseMessage signOut = await SendAsync(http, HttpMethod.Post, "/api/v1/auth/signout", cookie: null, bearerToken, []))
            {
                Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
            }

            using (HttpResponseMessage after = await SendAsync(http, HttpMethod.Get, "/api/v1/auth/session", cookie: null, bearerToken, []))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
            }

            // Browser: sign-out with the cookie from the public origin clears it.
            using HttpResponseMessage browser = await http.PostAsync(new Uri($"{SignInRoute}?user={userId}", UriKind.Relative), null);
            string setCookie = Assert.Single(browser.Headers.GetValues("Set-Cookie"));
            cookieToken = setCookie[(SessionCookie.Name.Length + 1)..setCookie.IndexOf(';', StringComparison.Ordinal)];

            using (HttpResponseMessage foreign = await SendAsync(http, HttpMethod.Post, "/api/v1/auth/signout", cookieToken, bearer: null, [Foreign]))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
            }

            using (HttpResponseMessage signOut = await SendAsync(http, HttpMethod.Post, "/api/v1/auth/signout", cookieToken, bearer: null, [SessionNodeHost.PublicUrl]))
            {
                Assert.Equal(HttpStatusCode.NoContent, signOut.StatusCode);
                string cleared = Assert.Single(signOut.Headers.GetValues("Set-Cookie"));
                Assert.StartsWith(SessionCookie.Name + "=;", cleared, StringComparison.Ordinal);
                Assert.Contains("secure", cleared, StringComparison.OrdinalIgnoreCase);
            }

            using (HttpResponseMessage after = await SendAsync(http, HttpMethod.Get, "/api/v1/auth/session", cookieToken, bearer: null, []))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
            }

            // A refused and a malformed token, so their paths are in the log too.
            using HttpResponseMessage unknown = await SendAsync(http, HttpMethod.Get, "/api/v1/auth/session", cookie: null, bearer: "not-a-token", []);
        }

        string log = string.Concat(await Task.WhenAll(System.IO.Directory.GetFiles(logDirectory).Select(ReadSharedAsync)));
        try
        {
            System.IO.Directory.Delete(logDirectory, recursive: true);
        }
        catch (IOException)
        {
            // The file may still be open (see ReadSharedAsync); a leftover temp directory is harmless.
        }

        Assert.Contains("\"EventId\":{\"Id\":2100", log.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        foreach (string token in new[] { bearerToken, cookieToken })
        {
            Assert.DoesNotContain(token, log, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))), log, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("not-a-token", log, StringComparison.Ordinal);
    }

    private Task<SessionNodeHost> StartAsync(ISessionAuthenticator? authenticator, params string[] settings) =>
        SessionNodeHost.StartAsync(
            fixture.ConnectionString,
            settings,
            configureServices: services =>
            {
                if (authenticator is not null)
                {
                    services.AddSingleton<ISessionAuthenticator>(authenticator);
                }
            },
            configureApp: app =>
            {
                RequestDelegate probe = static context =>
                    context.Response.WriteAsync(context.GetSessionPrincipal()!.UserId.ToString("D"));
                app.MapMethods(ProbeRoute, ["GET", "HEAD", "POST", "PUT", "DELETE", "PATCH", "OPTIONS"], probe).RequireSession();

                // Stands in for a sign-in path that has proven the user (Negotiate, LDAP, OIDC).
                app.MapPost(SignInRoute, static async (HttpContext context, ISignInCompleter completer, Guid user) =>
                {
                    var directoryUser = new DirectoryUser(user, Guid.Empty, "yanki.test", "probe", "Probe", UserState.Active, IsOrgAdmin: false);
                    context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.44");
                    return await completer.CompleteAsync(context, directoryUser, SessionAuthMethod.LdapBind, context.RequestAborted);
                });
            });

    private static Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string? cookie, string? bearer, string?[] origins) =>
        SendAsync(http, method, ProbeRoute, cookie, bearer, origins);

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string path, string? cookie, string? bearer, string?[] origins)
    {
        using var request = new HttpRequestMessage(method, path);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie.Name}={cookie}");
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        foreach (string? origin in origins)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return await http.SendAsync(request);
    }

    /// <summary>Accepts every token as one session and counts the lookups it was asked for.</summary>
    private sealed class CountingAuthenticator : ISessionAuthenticator
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public SessionCredentialKind LastKind { get; private set; }

        public string LastToken { get; private set; } = string.Empty;

        public bool Reject { get; set; }

        public bool Fail { get; set; }

        public ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            LastKind = credential.Kind;
            LastToken = credential.Token;
            if (Fail)
            {
                throw new TimeoutException("test");
            }

            return ValueTask.FromResult<SessionPrincipal?>(Reject
                ? null
                : new SessionPrincipal(Guid.CreateVersion7(), Guid.CreateVersion7(), "yanki.test", null, "Probe", IsOrgAdmin: false));
        }
    }
}

/// <summary>A collection that runs alone, after the parallel ones (see <see cref="SessionHttpTests"/>).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SessionLogFileGroup
{
    public const string Name = "Session log file";
}
