using System.Net;
using Yanki.IntegrationTests.Host;

namespace Yanki.IntegrationTests.Contracts;

/// <summary>
/// The chat routes are mapped behind the session requirement from wave 0 on: a body filled later can
/// never be reachable without a session because a route was mapped outside the group.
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
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (method == "POST")
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
