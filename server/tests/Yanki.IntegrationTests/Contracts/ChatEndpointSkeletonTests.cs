using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Identity;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Contracts;

/// <summary>
/// The chat routes are mapped behind the session requirement from wave 0 on: a body filled later can
/// never be reachable without a session because a route was mapped outside the group. Their problem
/// bodies have the protocol's exact shape whoever writes them (docs/protocol.md "Hata eşlemesi").
/// </summary>
public sealed class ChatEndpointSkeletonTests(YankiApplicationFactory factory) : IClassFixture<YankiApplicationFactory>
{
    private const string Conversation = "0190f0a1-0000-7000-8000-000000000001";

    public static TheoryData<string, string> Routes => new()
    {
        { "GET", "/api/v1/sync" },
        { "GET", $"/api/v1/conversations/{Conversation}/messages" },
        { "GET", $"/api/v1/conversations/{Conversation}/changes?sinceRev=0" },
        { "GET", $"/api/v1/conversations/{Conversation}/members" },
        { "POST", "/api/v1/conversations/dm" },
        { "POST", "/api/v1/conversations/group" },
        { "POST", $"/api/v1/conversations/{Conversation}/members" },
        { "DELETE", $"/api/v1/conversations/{Conversation}/members/{Conversation}" },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_chat_route_requires_a_session(string method, string path)
    {
        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage response = await SendAsync(client, method, path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            """{"title":"Unauthorized","status":401,"code":"unauthenticated"}""",
            await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_handler_problem_has_exactly_title_status_and_code()
    {
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient client = CreateSessionClient(withSession);

        using HttpResponseMessage first = await SendAsync(client, "GET", "/api/v1/sync");
        using HttpResponseMessage second = await SendAsync(client, "GET", "/api/v1/sync");

        Assert.Equal(HttpStatusCode.NotImplemented, first.StatusCode);
        Assert.Equal("application/problem+json", first.Content.Headers.ContentType?.MediaType);
        string body = await first.Content.ReadAsStringAsync(CancellationToken.None);
        Assert.Equal("""{"title":"Not implemented.","status":501,"code":"not_implemented"}""", body);
        Assert.Equal(body, await second.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_method_the_route_does_not_serve_is_bad_request_in_the_protocol_shape()
    {
        using WebApplicationFactory<Yanki.Server.Program> withSession = WithSession();
        using HttpClient client = CreateSessionClient(withSession);

        using HttpResponseMessage response = await SendAsync(client, "PUT", "/api/v1/sync");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(
            """{"title":"Method Not Allowed","status":405,"code":"bad_request"}""",
            await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(405, "bad_request")]
    [InlineData(413, "limit_exceeded")]
    [InlineData(415, "bad_request")]
    public void A_framework_problem_on_a_chat_route_gets_the_protocol_code(int status, string code)
    {
        // Kestrel's 413 cannot be provoked through the test server (it has no body size limit), and no wave-0
        // handler binds a body (no 415 yet); the shaping every framework problem on a chat route passes
        // through is exercised directly.
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Path = "/api/v1/conversations/group";
        var context = new Microsoft.AspNetCore.Http.ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails = new Microsoft.AspNetCore.Mvc.ProblemDetails { Status = status, Title = "t" },
        };

        Yanki.Server.Endpoints.Chat.ChatEndpointsRegistration.ShapeChatProblem(context);

        Assert.Equal(code, context.ProblemDetails.Extensions["code"]);
    }

    private WebApplicationFactory<Yanki.Server.Program> WithSession() =>
        factory.WithWebHostBuilder(static builder =>
            builder.ConfigureTestServices(static services =>
                services.PostConfigure<AuthenticationOptions>(static options =>
                {
                    if (options.SchemeMap.TryGetValue(IdentityAuthenticationSchemes.Session, out AuthenticationSchemeBuilder? scheme))
                    {
                        scheme.HandlerType = typeof(HeaderSessionHandler);
                    }
                })));

    private static HttpClient CreateSessionClient(WebApplicationFactory<Yanki.Server.Program> withSession)
    {
        HttpClient client = withSession.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{Guid.CreateVersion7():D};0");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (method == "POST")
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, CancellationToken.None);
    }
}
