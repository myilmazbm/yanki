using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Contracts;

/// <summary>
/// The M3 routes (m3-contracts-seams) are mapped behind their session (and, for the admin panel, org_admin) requirement
/// from wave 0 on, so a body filled later can never be reachable without them; until a package fills its body the route
/// answers <c>501 not_implemented</c> in the API's problem shape. The table is the M3 HTTP surface: a route missing here
/// is missing from the frozen OpenAPI document too.
/// </summary>
public sealed class M3EndpointSkeletonTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    private const string Id = "0190f0a1-0000-7000-8000-000000000001";
    private const string NotImplementedBody = """{"title":"Not implemented.","status":501,"code":"not_implemented"}""";

    public static TheoryData<string, string> ClientRoutes => new()
    {
        { "GET", $"/api/v1/conversations/{Id}/threads/{Id}" },
        { "GET", $"/api/v1/conversations/{Id}/messages/{Id}/reactions?emoji=%F0%9F%91%8D" },
        { "GET", $"/api/v1/conversations/{Id}/audit?fromSeq=1&toSeq=2" },
        { "PUT", $"/api/v1/conversations/{Id}/settings" },
        { "GET", "/api/v1/teams" },
        { "POST", "/api/v1/teams" },
        { "GET", $"/api/v1/teams/{Id}" },
        { "PATCH", $"/api/v1/teams/{Id}" },
        { "GET", $"/api/v1/teams/{Id}/members" },
        { "POST", $"/api/v1/teams/{Id}/members" },
        { "DELETE", $"/api/v1/teams/{Id}/members/{Id}" },
        { "PUT", $"/api/v1/teams/{Id}/members/{Id}/role" },
        { "GET", $"/api/v1/teams/{Id}/channels" },
        { "POST", $"/api/v1/teams/{Id}/channels" },
        { "POST", $"/api/v1/channels/{Id}/join" },
        { "POST", $"/api/v1/channels/{Id}/leave" },
        { "POST", $"/api/v1/channels/{Id}/members" },
        { "DELETE", $"/api/v1/channels/{Id}/members/{Id}" },
        { "PUT", $"/api/v1/channels/{Id}/members/{Id}/role" },
        { "PATCH", $"/api/v1/channels/{Id}" },
        { "POST", "/api/v1/users/resolve" },
        { "GET", "/api/v1/users/search?q=a" },
        { "GET", "/api/v1/search?q=a" },
        { "POST", "/api/v1/client-errors" },
    };

    /// <summary>Client routes whose package filled the body: they keep the session requirement above, not the 501.</summary>
    private static readonly HashSet<string> FilledClientRoutes = new(StringComparer.Ordinal)
    {
        $"GET /api/v1/conversations/{Id}/threads/{Id}", // m3-chat
        $"GET /api/v1/conversations/{Id}/messages/{Id}/reactions?emoji=%F0%9F%91%8D", // m3-chat
        $"GET /api/v1/conversations/{Id}/audit?fromSeq=1&toSeq=2", // m3-chat
        $"PUT /api/v1/conversations/{Id}/settings", // m3-teams, as every team and channel route below
        "GET /api/v1/teams",
        "POST /api/v1/teams",
        $"GET /api/v1/teams/{Id}",
        $"PATCH /api/v1/teams/{Id}",
        $"GET /api/v1/teams/{Id}/members",
        $"POST /api/v1/teams/{Id}/members",
        $"DELETE /api/v1/teams/{Id}/members/{Id}",
        $"PUT /api/v1/teams/{Id}/members/{Id}/role",
        $"GET /api/v1/teams/{Id}/channels",
        $"POST /api/v1/teams/{Id}/channels",
        $"POST /api/v1/channels/{Id}/join",
        $"POST /api/v1/channels/{Id}/leave",
        $"POST /api/v1/channels/{Id}/members",
        $"DELETE /api/v1/channels/{Id}/members/{Id}",
        $"PUT /api/v1/channels/{Id}/members/{Id}/role",
        $"PATCH /api/v1/channels/{Id}",
        "POST /api/v1/users/resolve", // m3-users
        "GET /api/v1/users/search?q=a", // m3-users
        "GET /api/v1/search?q=a", // m3-search-query
    };

    public static TheoryData<string, string> NotImplementedClientRoutes
    {
        get
        {
            var routes = new TheoryData<string, string>();
            foreach (object[] row in ClientRoutes)
            {
                if (!FilledClientRoutes.Contains($"{row[0]} {row[1]}"))
                {
                    routes.Add((string)row[0], (string)row[1]);
                }
            }

            return routes;
        }
    }

    public static TheoryData<string, string> AdminRoutes => new()
    {
        { "GET", "/api/v1/admin/nodes" },
        { "GET", "/api/v1/admin/search/status" },
        { "GET", "/api/v1/admin/metrics?name=a" },
        { "GET", "/api/v1/admin/metrics/names" },
        { "GET", "/api/v1/admin/client-errors" },
        { "GET", "/api/v1/admin/loss-audit?day=2026-11-30" },
        { "GET", "/api/v1/admin/audit-log" },
        { "GET", "/api/v1/admin/jobs" },
        { "GET", "/api/v1/admin/teams" },
        { "GET", $"/api/v1/admin/teams/{Id}/channels" },
        { "PUT", $"/api/v1/admin/channels/{Id}/archived" },
        { "DELETE", $"/api/v1/admin/channels/{Id}/members/{Id}" },
        { "DELETE", $"/api/v1/admin/teams/{Id}/members/{Id}" },
        { "PUT", $"/api/v1/admin/teams/{Id}/owner" },
        { "DELETE", $"/api/v1/admin/conversations/{Id}/messages/{Id}" },
    };

    [Theory]
    [MemberData(nameof(ClientRoutes))]
    public async Task Every_m3_client_route_requires_a_session_and_answers_in_the_chat_shape(string method, string path)
    {
        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage response = await SendAsync(client, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            """{"title":"Unauthorized","status":401,"code":"unauthenticated"}""",
            await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(NotImplementedClientRoutes))]
    public async Task Every_m3_client_route_answers_not_implemented_until_its_package_fills_it(string method, string path)
    {
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient client = CreateSessionClient(withSession, orgAdmin: false);

        using HttpResponseMessage response = await SendAsync(client, method, path);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Equal(NotImplementedBody, await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Theory]
    [MemberData(nameof(AdminRoutes))]
    public async Task Every_m3_admin_route_needs_a_session_and_org_admin(string method, string path)
    {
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
        if (method is "POST" or "PUT" or "PATCH")
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, CancellationToken.None);
    }
}
