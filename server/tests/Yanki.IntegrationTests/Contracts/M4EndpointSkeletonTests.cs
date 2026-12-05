using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Contracts;

/// <summary>
/// The M4 routes (m4-contracts) are mapped behind their requirement (a session; org_admin and an action for the admin
/// panel's; none for the desktop updates, whose bodies m4-updates-server filled); the client routes answer <c>501 not_implemented</c> until their
/// wave-1 package fills the body: nothing behind a frozen signature does anything yet. The tables are the M4 HTTP surface; a route
/// missing here is missing from the frozen OpenAPI document too. A package that fills a body moves its row out of the
/// 501 check (as M3's skeleton test did), never out of the requirement check.
/// </summary>
public sealed class M4EndpointSkeletonTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    private const string Id = "0190f0a1-0000-7000-8000-000000000001";

    public static TheoryData<string, string> ClientRoutes => new()
    {
        { "PATCH", $"/api/v1/conversations/{Id}" },
    };

    /// <summary>Client routes whose bodies are filled: still behind a session (their answers are their packages' tests).</summary>
    public static TheoryData<string, string> FilledClientRoutes => new()
    {
        { "GET", $"/api/v1/conversations/{Id}/attachments/{Id}" },
        { "GET", $"/api/v1/conversations/{Id}/attachments/{Id}/preview" },
    };

    /// <summary>The upload routes, filled by m4-files-upload: behind a session they answer (an unknown upload is 404, an empty open 400).</summary>
    public static TheoryData<string, string, int> UploadRoutes => new()
    {
        { "POST", "/api/v1/uploads", 400 },
        { "PUT", $"/api/v1/uploads/{Id}/parts/1", 404 },
        { "GET", $"/api/v1/uploads/{Id}", 404 },
        { "POST", $"/api/v1/uploads/{Id}/complete", 404 },
        { "DELETE", $"/api/v1/uploads/{Id}", 404 },
    };

    public static TheoryData<string, string> AnonymousRoutes => new()
    {
        { "GET", "/updates/desktop/manifest" },
        { "GET", "/updates/desktop/packages/1.0.0" },
    };

    public static TheoryData<string, string> AdminRoutes => new()
    {
        { "GET", "/api/v1/admin/files/policy" },
        { "PUT", "/api/v1/admin/files/policy" },
        { "GET", "/api/v1/admin/files?state=harmful" },
    };

    [Theory]
    [MemberData(nameof(ClientRoutes))]
    public async Task Every_m4_client_route_requires_a_session_and_answers_501_behind_it(string method, string path)
    {
        using HttpClient anonymous = factory.CreateClient();
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient member = CreateSessionClient(withSession, orgAdmin: false);

        using HttpResponseMessage unauthenticated = await SendAsync(anonymous, method, path);
        using HttpResponseMessage pending = await SendAsync(member, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(
            """{"title":"Unauthorized","status":401,"code":"unauthenticated"}""",
            await unauthenticated.Content.ReadAsStringAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.NotImplemented, pending.StatusCode);
        Assert.Contains("\"code\":\"not_implemented\"", await pending.Content.ReadAsStringAsync(CancellationToken.None), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(UploadRoutes))]
    public async Task Every_upload_route_requires_a_session_and_answers_behind_it(string method, string path, int status)
    {
        using HttpClient anonymous = factory.CreateClient();
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient member = CreateSessionClient(withSession, orgAdmin: false);

        using HttpResponseMessage unauthenticated = await SendAsync(anonymous, method, path);
        using HttpResponseMessage answered = await SendAsync(member, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(status, (int)answered.StatusCode);
    }

    [Theory]
    [MemberData(nameof(FilledClientRoutes))]
    public async Task Every_filled_m4_client_route_still_requires_a_session(string method, string path)
    {
        using HttpClient anonymous = factory.CreateClient();
        using HttpResponseMessage unauthenticated = await SendAsync(anonymous, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(
            """{"title":"Unauthorized","status":401,"code":"unauthenticated"}""",
            await unauthenticated.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(AnonymousRoutes))]
    public async Task The_update_routes_need_no_session(string method, string path)
    {
        // m4-updates-server filled both bodies: the host's database holds no release, so an anonymous request is answered
        // 404 by the body (not 401 by a requirement). The answers themselves: Updates/UpdateRouteTests.
        using HttpClient anonymous = factory.CreateClient();
        using HttpResponseMessage answer = await SendAsync(anonymous, method, path);

        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
    }

    [Theory]
    [InlineData("https://Chat.Corp.Example:443/app/", "https://chat.corp.example")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData(null, null)]
    public async Task Ping_says_the_public_origin_anonymously_and_nothing_without_one(string? publicUrl, string? expected)
    {
        // T1 (a): the desktop shell compares this with the origin it loaded; absent, not empty, without a public url.
        string dataDirectory = Path.Combine(Path.GetTempPath(), "yanki-ping-" + Guid.NewGuid().ToString("N"));
        try
        {
            string[] settings = publicUrl is null ? [] : [$"Yanki:Server:PublicUrl={publicUrl}"];
            await using (Microsoft.AspNetCore.Builder.WebApplication app = RoleHost.Build("api", dataDirectory, settings))
            {
                await app.StartAsync(CancellationToken.None);
                using var anonymous = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = RoleHost.ClientAddress(app) };
                using HttpResponseMessage ping = await anonymous.GetAsync(new Uri("/api/v1/ping", UriKind.Relative), CancellationToken.None);

                Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
                using var body = System.Text.Json.JsonDocument.Parse(await ping.Content.ReadAsStringAsync(CancellationToken.None));
                bool present = body.RootElement.TryGetProperty("publicOrigin", out System.Text.Json.JsonElement origin);
                Assert.Equal(expected is not null, present);
                Assert.Equal(expected, present ? origin.GetString() : null);
            }
        }
        finally
        {
            RoleHost.DeleteDataDirectory(dataDirectory);
        }
    }

    [Theory]
    [MemberData(nameof(AdminRoutes))]
    public async Task Every_m4_admin_route_needs_a_session_and_org_admin(string method, string path)
    {
        // org_admin is checked in the session and in the database (AdminAuthorizationTests covers both, these routes
        // included); the bodies behind are wave 2's and answer 501 until then.
        using HttpClient anonymous = factory.CreateClient();
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient member = CreateSessionClient(withSession, orgAdmin: false);

        using HttpResponseMessage unauthenticated = await SendAsync(anonymous, method, path);
        using HttpResponseMessage forbidden = await SendAsync(member, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private WebApplicationFactory<Yanki.Server.Program> WithSession() =>
        factory.WithWebHostBuilder(static builder =>
            builder.ConfigureTestServices(static services =>
            {
                Chat.ChatHostFixture.UseStore(services, new Chat.InMemoryChatStore());
                Chat.ChatHostFixture.UseHeaderSessions(services);
            }));

    private static HttpClient CreateSessionClient(WebApplicationFactory<Yanki.Server.Program> withSession, bool orgAdmin)
    {
        HttpClient client = withSession.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{Guid.CreateVersion7():D};{(orgAdmin ? 1 : 0)}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (method is "PUT" && path.Contains("/parts/", StringComparison.Ordinal))
        {
            request.Content = new ByteArrayContent([1, 2, 3]);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }
        else if (method is "POST" or "PUT" or "PATCH")
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, CancellationToken.None);
    }
}
