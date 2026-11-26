using System.Formats.Asn1;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Identity;
using Yanki.Identity.SignIn.Ldap;
using Yanki.IntegrationTests.Host;
using Yanki.Server;
using Yanki.Server.Hosting;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Identity.SignIn;

/// <summary>Runs only on Windows, where SSPI (the real Negotiate handshake) exists.</summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Negotiate needs SSPI (Windows).";
        }
    }
}

/// <summary>
/// The real Negotiate handler on a real loopback socket with TLS and the host's <c>Http1AndHttp2</c>,
/// signing in with this process's own Windows credentials (<c>UseDefaultCredentials</c>).
/// </summary>
/// <remarks>
/// <b>This proves the pipeline, not Kerberos.</b> Against <c>localhost</c> there is no
/// <c>HTTP/localhost</c> SPN, so SPNEGO falls back to NTLM on a developer machine and in CI; the tests
/// accept whichever package was negotiated and assert the K5 behaviour for it. Kerberos itself (a
/// ticket for <c>HTTP/&lt;node&gt;</c> from another domain-joined machine) is a lab check.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class NegotiateSocketTests(ITestOutputHelper output) : IDisposable
{
    private const string Path = IdentityEndpointRouteBuilderExtensions.AuthRoutePrefix + "/negotiate";

    private const string RefusedBody = """{"title":"Sign-in refused.","status":403,"code":"sign_in_refused"}""";

    private readonly X509Certificate2 _certificate = CreateCertificate();
    private readonly FakeDirectoryUserResolver _resolver = new();
    private readonly FakeSignInCompleter _completer = new();
    private readonly InMemorySignInAuditLog _audit = new();
    private readonly string _sid = WindowsIdentity.GetCurrent().User!.Value;

    public void Dispose() => _certificate.Dispose();

    [WindowsFact]
    public async Task Default_credentials_sign_in_on_a_real_socket_beside_HTTP_2()
    {
        DirectoryUser user = TestUsers.Active();
        _resolver.BySid[_sid] = user;
        await using SignInTestHost host = await StartAsync(allowNtlm: true);
        using HttpClient http = CreateClient(host, defaultCredentials: true, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);

        using HttpResponseMessage response = await http.PostAsync(new Uri(Path, UriKind.Relative), null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpVersion.Version11, response.Version);
        (DirectoryUser signedIn, SessionAuthMethod method) = Assert.Single(_completer.Calls);
        Assert.Equal(user.UserId, signedIn.UserId);
        Assert.Contains(method, new[] { SessionAuthMethod.Kerberos, SessionAuthMethod.Ntlm });
        output.WriteLine($"Negotiated package: {method}");

        // Matched by the primary SID of the account the handshake proved.
        Assert.Equal(_sid, Assert.Single(_resolver.Lookups));
        Assert.Equal(method, Assert.Single(_audit.Entries, e => e.Action == SignInAuditActions.NegotiateSucceeded).Method);
        Assert.Contains(host.Logs.Lines, l => l.Contains("[2411]", StringComparison.Ordinal) && l.Contains(method.ToString(), StringComparison.Ordinal));
    }

    [WindowsFact]
    public async Task An_HTTP_2_request_is_reset_with_HTTP_1_1_REQUIRED()
    {
        await using SignInTestHost host = await StartAsync(allowNtlm: true);
        using HttpClient http = CreateClient(host, defaultCredentials: false, HttpVersionPolicy.RequestVersionExact);

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(
            () => http.PostAsync(new Uri(Path, UriKind.Relative), null));

        Exception? cause = error;
        while (cause is not null and not HttpProtocolException)
        {
            cause = cause.InnerException;
        }

        Assert.Equal(0xd, Assert.IsType<HttpProtocolException>(cause).ErrorCode);
        Assert.Empty(_audit.Entries);

        // The listener itself speaks HTTP/2; only the sign-in endpoint asks for HTTP/1.1.
        using HttpResponseMessage other = await http.PostAsync(new Uri("/api/v1/other", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(HttpVersion.Version20, other.Version);
    }

    [WindowsFact]
    public async Task Ntlm_is_refused_unless_allowed()
    {
        _resolver.BySid[_sid] = TestUsers.Active();
        await using SignInTestHost host = await StartAsync(allowNtlm: false);
        using HttpClient http = CreateClient(host, defaultCredentials: true, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);

        using HttpResponseMessage response = await http.PostAsync(new Uri(Path, UriKind.Relative), null);

        SignInAuditEntry row = Assert.Single(_audit.Entries);
        if (row.Method == SessionAuthMethod.Kerberos)
        {
            // A domain-joined machine that obtained a ticket: Kerberos is always allowed.
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return;
        }

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("ntlm_not_allowed", row.Outcome);
        Assert.Empty(_resolver.Lookups);
        Assert.Empty(_completer.Calls);
        Assert.Contains(host.Logs.Lines, l => l.Contains("[2412]", StringComparison.Ordinal));
    }

    [WindowsFact]
    public async Task The_handler_ignores_a_Negotiate_header_on_any_other_path()
    {
        await using SignInTestHost host = await StartAsync(allowNtlm: true);
        using HttpClient http = CreateClient(host, defaultCredentials: false, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);

        using var other = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v1/other", UriKind.Relative));
        other.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", "AAAAAAAAAAAAAAAA");
        using HttpResponseMessage otherResponse = await http.SendAsync(other);

        Assert.Equal(HttpStatusCode.OK, otherResponse.StatusCode);
        Assert.False(otherResponse.Headers.Contains(HeaderNames.WWWAuthenticate));
        Assert.Empty(_audit.Entries);

        // The same garbage on the sign-in path is a failed handshake, answered by the handler and audited.
        using var signIn = new HttpRequestMessage(HttpMethod.Post, new Uri(Path, UriKind.Relative));
        signIn.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", "AAAAAAAAAAAAAAAA");
        using HttpResponseMessage signInResponse = await http.SendAsync(signIn);

        Assert.NotEqual(HttpStatusCode.OK, signInResponse.StatusCode);
        Assert.Equal(SignInAuditActions.NegotiateFailed, Assert.Single(_audit.Entries).Action);
        Assert.DoesNotContain("AAAAAAAAAAAAAAAA", host.Logs.All, StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task Off_the_sign_in_path_a_challenge_is_a_bare_401()
    {
        await using SignInTestHost host = await StartAsync(allowNtlm: true);
        using HttpClient http = CreateClient(host, defaultCredentials: true, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);

        // The lone Negotiate scheme is the implicit default: an endpoint that requires authorization
        // challenges it. Off the sign-in path that challenge carries no WWW-Authenticate, so neither a
        // browser nor this client (which has credentials to offer) starts a handshake.
        using HttpResponseMessage response = await http.PostAsync(new Uri(SignInTestHost.ProtectedPath, UriKind.Relative), null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(response.Headers.Contains(HeaderNames.WWWAuthenticate));
        Assert.Empty(_audit.Entries);
        Assert.Empty(_completer.Calls);
    }

    [WindowsFact]
    public async Task With_NTLM_off_an_NTLM_token_is_refused_before_SSPI()
    {
        _resolver.BySid[_sid] = TestUsers.Active();
        byte[] negotiateMessage = NtlmNegotiateMessage();
        string raw = "Negotiate " + Convert.ToBase64String(negotiateMessage);

        // SPNEGO that offers Kerberos first but carries the NTLM message as its optimistic token.
        string wrapped = "Negotiate " + Convert.ToBase64String(SpnegoInit(["1.2.840.48018.1.2.2", "1.2.840.113554.1.2.2", "1.3.6.1.4.1.311.2.2.10"], negotiateMessage));

        await using (SignInTestHost host = await StartAsync(allowNtlm: false))
        await using (RawHttpsConnection connection = await RawHttpsConnection.OpenAsync(host.BaseAddress!, _certificate.Thumbprint))
        {
            foreach (string authorization in new[] { raw, wrapped })
            {
                RawHttpResponse response = await connection.PostAsync(Path, authorization);

                // SSPI answers an NTLM negotiate message with a challenge in WWW-Authenticate; this answer
                // has none, so it came before SSPI.
                Assert.Equal(403, response.StatusCode);
                Assert.Empty(response.Values(HeaderNames.WWWAuthenticate));
                Assert.Equal(RefusedBody, response.Body);
            }

            // Such a token costs nothing to send: the refusals are counted, the first one is written.
            SignInAuditEntry row = Assert.Single(_audit.Entries);
            Assert.Equal(SignInAuditActions.NegotiateRefused, row.Action);
            Assert.Equal("ntlm_not_allowed", row.Outcome);
            Assert.Equal(SessionAuthMethod.Ntlm, row.Method);
            Assert.Equal(1, row.Refusals);
            Assert.Empty(_resolver.Lookups);
            Assert.Empty(_completer.Calls);
            Assert.Contains(host.Logs.Lines, l => l.Contains("[2412]", StringComparison.Ordinal));
        }

        // The same message with NTLM allowed does reach SSPI, which answers with the next leg.
        await using (SignInTestHost host = await StartAsync(allowNtlm: true))
        await using (RawHttpsConnection connection = await RawHttpsConnection.OpenAsync(host.BaseAddress!, _certificate.Thumbprint))
        {
            RawHttpResponse response = await connection.PostAsync(Path, raw);

            Assert.Equal(401, response.StatusCode);
            Assert.Contains(response.Values(HeaderNames.WWWAuthenticate), v => v.Length > "Negotiate ".Length);
        }
    }

    [WindowsFact]
    public async Task Failed_handshakes_use_up_the_address_allowance_and_then_SSPI_is_not_asked()
    {
        await using SignInTestHost host = await StartAsync(
            allowNtlm: true,
            new() { ["Yanki:Identity:Negotiate:MaxFailuresPerClientAddress"] = "2" });
        using HttpClient http = CreateClient(host, defaultCredentials: false, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);

        async Task<HttpResponseMessage> SendAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Path, UriKind.Relative));
            request.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", "AAAAAAAAAAAAAAAA");
            return await http.SendAsync(request);
        }

        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage failed = await SendAsync();
            Assert.NotEqual(HttpStatusCode.OK, failed.StatusCode);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, failed.StatusCode);
        }

        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage limited = await SendAsync();
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        }

        // Two handshakes failed in SSPI; the first refusal is written with its count, the second only counted.
        Assert.Equal(
            [
                (SignInAuditActions.NegotiateFailed, "handshake_failed", (int?)null),
                (SignInAuditActions.NegotiateFailed, "handshake_failed", null),
                (SignInAuditActions.NegotiateRefused, "address_rate_limited", 1),
            ],
            _audit.Entries.Select(e => (e.Action, e.Outcome, e.Refusals)));
    }

    [WindowsFact]
    public async Task NTLM_refused_before_SSPI_does_not_use_up_the_address_allowance()
    {
        await using SignInTestHost host = await StartAsync(
            allowNtlm: false,
            new() { ["Yanki:Identity:Negotiate:MaxFailuresPerClientAddress"] = "2" });
        using HttpClient http = CreateClient(host, defaultCredentials: false, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);
        string ntlm = Convert.ToBase64String(NtlmNegotiateMessage());

        for (int i = 0; i < 5; i++)
        {
            using HttpResponseMessage refused = await SendAsync(http, ntlm);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        // A Kerberos token from the same address still reaches SSPI (which rejects this made-up one).
        using HttpResponseMessage kerberos = await SendAsync(http, Convert.ToBase64String(BogusKerberosToken()));

        Assert.NotEqual(HttpStatusCode.TooManyRequests, kerberos.StatusCode);
        Assert.Contains(_audit.Entries, e => e.Outcome is "handshake_failed" or "handshake_error");
        Assert.Single(_audit.Entries, e => e.Outcome == "ntlm_not_allowed");
    }

    [WindowsFact]
    public async Task An_address_with_its_maximum_in_SSPI_gets_429_before_SSPI()
    {
        await using SignInTestHost host = await StartAsync(
            allowNtlm: true,
            new() { ["Yanki:Identity:Negotiate:MaxConcurrentHandshakesPerClientAddress"] = "1" });
        using HttpClient http = CreateClient(host, defaultCredentials: false, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);
        var throttle = host.Services.GetRequiredService<Yanki.Identity.SignIn.Negotiate.NegotiateSignInThrottle>();

        // Stands in for a leg of the same address that is still inside SSPI.
        using (System.Threading.RateLimiting.RateLimitLease v4 = throttle.EnterHandshake("127.0.0.1"))
        using (System.Threading.RateLimiting.RateLimitLease v6 = throttle.EnterHandshake("::1"))
        {
            Assert.True(v4.IsAcquired && v6.IsAcquired);
            using HttpResponseMessage busy = await SendAsync(http, "AAAAAAAAAAAAAAAA");

            Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
            Assert.True(busy.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            Assert.False(busy.Headers.Contains(HeaderNames.WWWAuthenticate));
            SignInAuditEntry row = Assert.Single(_audit.Entries);
            Assert.Equal((SignInAuditActions.NegotiateRefused, "address_concurrency_limited"), (row.Action, row.Outcome));
        }

        // Once that leg has left, the same token reaches SSPI again.
        using HttpResponseMessage failed = await SendAsync(http, "AAAAAAAAAAAAAAAA");
        Assert.NotEqual(HttpStatusCode.TooManyRequests, failed.StatusCode);
        Assert.Equal("handshake_failed", _audit.Entries.Last().Outcome);
    }

    [WindowsFact]
    public async Task Concurrent_failing_handshakes_reach_SSPI_no_more_than_the_allowance_plus_the_concurrency()
    {
        const int failures = 2;
        const int concurrency = 1;
        await using SignInTestHost host = await StartAsync(
            allowNtlm: true,
            new()
            {
                ["Yanki:Identity:Negotiate:MaxFailuresPerClientAddress"] = failures.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Yanki:Identity:Negotiate:MaxConcurrentHandshakesPerClientAddress"] = concurrency.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
        using HttpClient http = CreateClient(host, defaultCredentials: false, HttpVersionPolicy.RequestVersionExact, HttpVersion.Version11);

        // Many connections, one token each, all at once (what N type-3 messages sent together look like).
        HttpResponseMessage[] responses = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => SendAsync(http, "AAAAAAAAAAAAAAAA")));
        try
        {
            int inSspi = _audit.Entries.Count(e => e.Outcome == "handshake_failed");
            output.WriteLine($"Reached SSPI: {inSspi} of {responses.Length}");
            Assert.InRange(inSspi, 1, failures + concurrency - 1);
            Assert.Equal(responses.Length - inSspi, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
        }
        finally
        {
            foreach (HttpResponseMessage response in responses)
            {
                response.Dispose();
            }
        }
    }

    [WindowsFact]
    public async Task A_completed_sign_in_leaves_no_identity_on_the_connection()
    {
        _resolver.BySid[_sid] = TestUsers.Active();
        await using SignInTestHost host = await StartAsync(allowNtlm: true);
        await using RawHttpsConnection connection = await RawHttpsConnection.OpenAsync(host.BaseAddress!, _certificate.Thumbprint);
        using var client = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions { Package = "Negotiate", TargetName = "HTTP/localhost" });

        byte[]? token = client.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out _);
        RawHttpResponse response;
        while (true)
        {
            Assert.NotNull(token);
            response = await connection.PostAsync(Path, "Negotiate " + Convert.ToBase64String(token));
            string? next = response.Values(HeaderNames.WWWAuthenticate).FirstOrDefault(v => v.Length > "Negotiate ".Length);
            if (response.StatusCode != 401 || next is null)
            {
                break;
            }

            token = client.GetOutgoingBlob(Convert.FromBase64String(next["Negotiate ".Length..]), out _);
        }

        Assert.Equal(200, response.StatusCode);
        output.WriteLine($"Negotiated package: {Assert.Single(_completer.Calls).Method}");

        // The same connection, no header: no identity is left over from the sign-in (a pooling proxy
        // may send another user's request on it).
        RawHttpResponse again = await connection.PostAsync(Path);

        Assert.Equal(401, again.StatusCode);
        Assert.Equal("Negotiate", Assert.Single(again.Values(HeaderNames.WWWAuthenticate)));
        Assert.Single(_completer.Calls);
    }

    [WindowsFact]
    public async Task In_the_real_host_only_the_sign_in_endpoint_challenges()
    {
        YankiTestEnvironment.Ensure();
        string dataDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yanki-tests", "data-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dataDirectory);
        var arguments = new HostStartupArguments(
            ConfigFile: null,
            Roles: null,
            Urls: ["http://127.0.0.1:0"],
            Settings:
            [
                "Yanki:Realtime:AllowDevTokens=false",
                "Yanki:Database:MigrateOnStartup=false",
                "Yanki:Server:AllowInsecureHttp=true",
                "Yanki:Server:Certificate:Source=DevCert",
            ],
            HostSettings: ["--environment", "Production"])
        {
            DataDirectory = dataDirectory,
        };

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();
        YankiHostFactory.ValidateStartup(app);
        YankiHostFactory.ConfigureApplication(app);
        Modules.MapModules(app);
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };

            using HttpResponseMessage ping = await http.GetAsync(new Uri("/api/v1/ping", UriKind.Relative));
            using HttpResponseMessage negotiate = await http.PostAsync(new Uri(Path, UriKind.Relative), null);

            Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
            Assert.False(ping.Headers.Contains(HeaderNames.WWWAuthenticate));
            Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
            Assert.Equal("Negotiate", Assert.Single(negotiate.Headers.WwwAuthenticate).Scheme);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            try
            {
                System.IO.Directory.Delete(dataDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    /// <summary>The NTLM negotiate message (type 1) this process's own credentials start with.</summary>
    private static byte[] NtlmNegotiateMessage()
    {
        using var ntlm = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions { Package = "NTLM", TargetName = "HTTP/localhost" });
        byte[] message = ntlm.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out NegotiateAuthenticationStatusCode status)!;
        Assert.Equal(NegotiateAuthenticationStatusCode.ContinueNeeded, status);
        Assert.True(message.AsSpan().StartsWith("NTLMSSP\0"u8));
        return message;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Negotiate", token);
        return await http.SendAsync(request);
    }

    /// <summary>A GSS-API token that names Kerberos but carries no valid AP-REQ.</summary>
    private static byte[] BogusKerberosToken()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 0, isConstructed: true)))
        {
            writer.WriteObjectIdentifier("1.2.840.113554.1.2.2");
            writer.WriteOctetString(new byte[16]);
        }

        return writer.Encode();
    }

    /// <summary>A GSS-API SPNEGO <c>NegTokenInit</c> (RFC 4178) offering <paramref name="mechanisms"/>.</summary>
    private static byte[] SpnegoInit(string[] mechanisms, byte[] mechToken)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence(new Asn1Tag(TagClass.Application, 0, isConstructed: true)))
        {
            writer.WriteObjectIdentifier("1.3.6.1.5.5.2");
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (writer.PushSequence())
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                using (writer.PushSequence())
                {
                    foreach (string mechanism in mechanisms)
                    {
                        writer.WriteObjectIdentifier(mechanism);
                    }
                }

                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
                {
                    writer.WriteOctetString(mechToken);
                }
            }
        }

        return writer.Encode();
    }

    private async Task<SignInTestHost> StartAsync(bool allowNtlm, Dictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?> { ["Yanki:Identity:Negotiate:AllowNtlm"] = allowNtlm ? "true" : "false" };
        foreach ((string key, string? value) in overrides ?? [])
        {
            settings[key] = value;
        }

        return await StartKestrelAsync(settings);
    }

    private async Task<SignInTestHost> StartKestrelAsync(Dictionary<string, string?> settings) =>
        await SignInTestHost.StartKestrelAsync(
            settings,
            services =>
            {
                services.AddSingleton<IDirectoryUserResolver>(_resolver);
                services.AddSingleton<Yanki.Identity.ISignInCompleter>(_completer);
                services.AddSingleton<ISignInAuditLog>(_audit);
            },
            _certificate);

    private HttpClient CreateClient(SignInTestHost host, bool defaultCredentials, HttpVersionPolicy policy, Version? version = null)
    {
        string thumbprint = _certificate.Thumbprint;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            Credentials = defaultCredentials ? CredentialCache.DefaultCredentials : null,
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && string.Equals(certificate.GetCertHashString(), thumbprint, StringComparison.OrdinalIgnoreCase),
            },
        };

        return new HttpClient(handler)
        {
            BaseAddress = host.BaseAddress,
            DefaultRequestVersion = version ?? HttpVersion.Version20,
            DefaultVersionPolicy = policy,
        };
    }

    /// <summary>A throw-away TLS certificate for <c>localhost</c>; nothing is written to a certificate store.</summary>
    private static X509Certificate2 CreateCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 ephemeral = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));

        // SChannel cannot use an ephemeral key for a server credential; a PKCS#12 round trip gives it one.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), password: null);
    }
}
