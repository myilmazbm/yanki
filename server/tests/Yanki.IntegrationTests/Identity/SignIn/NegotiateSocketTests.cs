using System.Net;
using System.Net.Http.Headers;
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

    private async Task<SignInTestHost> StartAsync(bool allowNtlm) =>
        await SignInTestHost.StartKestrelAsync(
            new Dictionary<string, string?> { ["Yanki:Identity:Negotiate:AllowNtlm"] = allowNtlm ? "true" : "false" },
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
