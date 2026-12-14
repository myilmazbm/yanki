using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Data;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Contracts;

/// <summary>
/// The M5 routes (m5-contracts) are mapped behind their requirement (a session; org_admin and the media action for the
/// admin panel's; none for the media webhook) and every body answers <c>501 not_implemented</c> until its package fills
/// it. The tables are the M5 HTTP surface; a route missing here is missing from the frozen OpenAPI document too (the
/// webhook is outside the document on purpose). A package that fills a body moves its row out of the 501 check (as M3's
/// and M4's skeleton tests did), never out of the requirement check.
/// </summary>
public sealed class M5EndpointSkeletonTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    private const string Id = "0190f0a1-0000-7000-8000-000000000001";

    /// <summary>
    /// Client routes whose bodies are filled (m5-calls): still behind a session; their answers are their package's tests
    /// (<c>Yanki.IntegrationTests.Calls</c>).
    /// </summary>
    public static TheoryData<string, string> FilledClientRoutes => new()
    {
        { "POST", $"/api/v1/conversations/{Id}/calls" },
        { "GET", "/api/v1/calls" },
        { "GET", $"/api/v1/calls/{Id}" },
        { "POST", $"/api/v1/calls/{Id}/accept" },
        { "POST", $"/api/v1/calls/{Id}/decline" },
        { "POST", $"/api/v1/calls/{Id}/cancel" },
        { "POST", $"/api/v1/calls/{Id}/leave" },
        { "POST", $"/api/v1/calls/{Id}/end" },
        { "POST", $"/api/v1/calls/{Id}/locate" },
    };

    /// <summary>The other client routes of M5: a session is required, and behind it the body answers 501 (m5-meetings, m5-push-core).</summary>
    public static TheoryData<string, string> ClientRoutes => new()
    {
        { "POST", "/api/v1/meetings" },
        { "POST", $"/api/v1/calls/{Id}/join" },
        { "POST", $"/api/v1/calls/{Id}/participants/{Id}/mute" },
        { "DELETE", $"/api/v1/calls/{Id}/participants/{Id}" },
        { "PUT", $"/api/v1/calls/{Id}/participants/{Id}/cohost" },
    };

    /// <summary>The admin panel's media and push reads (m5-admin-media, wave 2).</summary>
    public static TheoryData<string, string> AdminRoutes => new()
    {
        { "GET", "/api/v1/admin/media/nodes" },
        { "GET", "/api/v1/admin/media/calls" },
        { "GET", "/api/v1/admin/push" },
    };

    [Theory]
    [MemberData(nameof(ClientRoutes))]
    public async Task Every_m5_client_route_requires_a_session_and_answers_501_behind_it(string method, string path)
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

    /// <summary>The device and push routes, filled by m5-push-core: a session is still required.</summary>
    public static TheoryData<string, string> FilledRoutes => new()
    {
        { "PUT", $"/api/v1/devices/{Id}" },
        { "PUT", "/api/v1/push/web" },
        { "DELETE", "/api/v1/push/web" },
        { "POST", "/api/v1/push/notification" },
    };

    [Theory]
    [MemberData(nameof(FilledClientRoutes))]
    [MemberData(nameof(FilledRoutes))]
    public async Task Every_filled_m5_client_route_still_requires_a_session(string method, string path)
    {
        using HttpClient anonymous = factory.CreateClient();
        using HttpResponseMessage unauthenticated = await SendAsync(anonymous, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(
            """{"title":"Unauthorized","status":401,"code":"unauthenticated"}""",
            await unauthenticated.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(AdminRoutes))]
    public async Task Every_m5_admin_route_needs_a_session_and_org_admin(string method, string path)
    {
        // org_admin and the action are checked in the session and in the database (AdminAuthorizationTests covers both,
        // these routes included); the 501 behind them: M5AdminSkeletonTests.
        using HttpClient anonymous = factory.CreateClient();
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient member = CreateSessionClient(withSession, orgAdmin: false);

        using HttpResponseMessage unauthenticated = await SendAsync(anonymous, method, path);
        using HttpResponseMessage forbidden = await SendAsync(member, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task The_media_webhook_takes_no_session()
    {
        // m5-livekit filled it: LiveKit's signature is its authentication, not a session (docs/protocol.md "Medya webhook'u").
        // An anonymous request reaches the body: 503 while the media module is not wired on the node (AddYankiMedia, the
        // lead's Modules line), 404 for a node that is not configured once it is; never 401 and no longer 501.
        using HttpClient anonymous = factory.CreateClient();
        using HttpResponseMessage answer = await SendAsync(anonymous, "POST", "/internal/livekit/webhook/media-1");

        Assert.Contains(answer.StatusCode, (HttpStatusCode[])[HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound]);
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
        if (method is "POST" or "PUT" or "PATCH")
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, CancellationToken.None);
    }
}

/// <summary>
/// The M5 admin routes behind a real org admin (session and database agree): every body answers <c>501</c> until
/// m5-admin-media fills it, and then moves its row out of here.
/// </summary>
public sealed class M5AdminSkeletonTests(AdminHostFixture host) : IClassFixture<AdminHostFixture>
{
    [RequiresSqlServerTheory]
    [MemberData(nameof(M5EndpointSkeletonTests.AdminRoutes), MemberType = typeof(M5EndpointSkeletonTests))]
    public async Task Every_m5_admin_route_answers_501_to_an_org_admin(string method, string path)
    {
        (HttpClient admin, Guid _) = await host.AdminAsync(CancellationToken.None);
        using (admin)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
            using HttpResponseMessage pending = await admin.SendAsync(request, CancellationToken.None);

            Assert.Equal(HttpStatusCode.NotImplemented, pending.StatusCode);
        }
    }
}
