using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Identity;
using Yanki.Identity.Authorization;
using Yanki.IntegrationTests.Data;

namespace Yanki.IntegrationTests.Identity.Admin;

/// <summary>
/// Default deny on the admin API (docs/m1-plan.md section 4, "Admin/RBAC"): every endpoint needs a
/// session (401 without) and org_admin both in the session and in the database (403 otherwise), and
/// a refused caller changes nothing and leaves no audit row.
/// </summary>
public sealed class AdminAuthorizationTests(AdminHostFixture host) : IClassFixture<AdminHostFixture>
{
    private const string AnyId = "8d7a3f43-2f5e-4c39-9a41-0b8f1d6f1e21";

    private const string ValidCreateBody =
        """{"kind":"active-directory","name":"forbidden-create","homeDomain":"corp.example","enabled":true,"config":{"server":"dc.corp.example"}}""";

    private const string ValidUpdateBody = """{"name":"forbidden-update","enabled":false,"config":{"server":"dc.corp.example"}}""";

    /// <summary>Every admin endpoint, with a body a real admin would send. Must match the mapped routes exactly.</summary>
    public static TheoryData<string, string, string?> Endpoints => new()
    {
        { "GET", "/api/v1/admin/identity-sources", null },
        { "GET", $"/api/v1/admin/identity-sources/{AnyId}", null },
        { "POST", "/api/v1/admin/identity-sources", ValidCreateBody },
        { "PUT", $"/api/v1/admin/identity-sources/{AnyId}", ValidUpdateBody },
        { "DELETE", $"/api/v1/admin/identity-sources/{AnyId}", null },
        { "POST", $"/api/v1/admin/identity-sources/{AnyId}/sync", null },
        { "GET", $"/api/v1/admin/users/{AnyId}/sessions", null },
        { "DELETE", $"/api/v1/admin/users/{AnyId}/sessions", null },
        { "DELETE", $"/api/v1/admin/sessions/{AnyId}", null },

        // M3 admin panel (m3-contracts-seams; bodies filled by m3-admin-api and m3-teams).
        { "GET", "/api/v1/admin/nodes", null },
        { "GET", "/api/v1/admin/search/status", null },
        { "GET", "/api/v1/admin/metrics?name=a", null },
        { "GET", "/api/v1/admin/metrics/names", null },
        { "GET", "/api/v1/admin/client-errors", null },
        { "GET", "/api/v1/admin/loss-audit?day=2026-11-30", null },
        { "GET", "/api/v1/admin/audit-log", null },
        { "GET", "/api/v1/admin/jobs", null },
        { "GET", "/api/v1/admin/teams", null },
        { "GET", $"/api/v1/admin/teams/{AnyId}/channels", null },
        { "GET", $"/api/v1/admin/teams/{AnyId}/members", null },
        { "PUT", $"/api/v1/admin/channels/{AnyId}/archived", """{"archived":true}""" },
        { "DELETE", $"/api/v1/admin/channels/{AnyId}/members/{AnyId}", null },
        { "DELETE", $"/api/v1/admin/teams/{AnyId}/members/{AnyId}", null },
        { "PUT", $"/api/v1/admin/teams/{AnyId}/owner", $$"""{"userId":"{{AnyId}}"}""" },
        { "DELETE", $"/api/v1/admin/conversations/{AnyId}/messages/{AnyId}", null },

        // M4 file administration (m4-contracts; bodies filled by m4-admin-files).
        { "GET", "/api/v1/admin/files/policy", null },
        { "PUT", "/api/v1/admin/files/policy", """{"maxFileBytes":"104857600","blockedExtensions":["exe"],"unscannedDownloadAllowed":false,"revision":"00000000000000000000000000000000"}""" },
        { "GET", "/api/v1/admin/files?state=harmful", null },
        { "GET", "/api/v1/admin/files/scanners", null },

        // M5 media and push reads (m5-contracts; bodies filled by m5-admin-media).
        { "GET", "/api/v1/admin/media/nodes", null },
        { "GET", "/api/v1/admin/media/calls", null },
        { "GET", "/api/v1/admin/push", null },
    };

    [RequiresSqlServerTheory]
    [MemberData(nameof(Endpoints))]
    public async Task Without_a_session_every_endpoint_answers_401(string method, string path, string? body)
    {
        using HttpClient client = host.Client(userId: null, principalIsOrgAdmin: false);
        using HttpResponseMessage response = await SendAsync(client, method, path, body);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [RequiresSqlServerTheory]
    [MemberData(nameof(Endpoints))]
    public async Task A_user_who_is_not_an_admin_gets_403_on_every_endpoint_and_changes_nothing(string method, string path, string? body)
    {
        CancellationToken ct = CancellationToken.None;
        Guid user = await host.CreateUserAsync(orgAdmin: false, ct);
        int revokerCalls = host.Revoker.Calls.Count;
        int syncCalls = host.SyncTrigger.Requests.Count;

        using HttpClient client = host.Client(user, principalIsOrgAdmin: false);
        using HttpResponseMessage response = await SendAsync(client, method, path, body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await host.AuditByAsync(user, ct));
        Assert.Equal(revokerCalls, host.Revoker.Calls.Count);
        Assert.Equal(syncCalls, host.SyncTrigger.Requests.Count);
    }

    [RequiresSqlServerTheory]
    [MemberData(nameof(Endpoints))]
    public async Task A_session_claiming_org_admin_is_refused_when_the_database_no_longer_says_so(string method, string path, string? body)
    {
        // The session was authenticated while the user was an admin; a sync then dropped the group.
        Guid user = await host.CreateUserAsync(orgAdmin: false, CancellationToken.None);

        using HttpClient client = host.Client(user, principalIsOrgAdmin: true);
        using HttpResponseMessage response = await SendAsync(client, method, path, body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [RequiresSqlServerTheory]
    [MemberData(nameof(Endpoints))]
    public async Task The_database_flag_alone_is_not_enough_either(string method, string path, string? body)
    {
        // Promoted after the session was authenticated: the principal must be refreshed first.
        Guid user = await host.CreateUserAsync(orgAdmin: true, CancellationToken.None);

        using HttpClient client = host.Client(user, principalIsOrgAdmin: false);
        using HttpResponseMessage response = await SendAsync(client, method, path, body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [RequiresSqlServerFact]
    public async Task A_disabled_admin_is_refused()
    {
        CancellationToken ct = CancellationToken.None;
        (HttpClient client, Guid user) = await host.AdminAsync(ct);
        using (client)
        {
            await host.ExecuteAsync("UPDATE users SET state = 1 WHERE id = @id;", ct, new Microsoft.Data.SqlClient.SqlParameter("@id", user));
            using HttpResponseMessage response = await client.GetAsync(new Uri("/api/v1/admin/identity-sources", UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    [RequiresSqlServerFact]
    public async Task A_non_admin_gets_403_before_the_body_is_even_read()
    {
        Guid user = await host.CreateUserAsync(orgAdmin: false, CancellationToken.None);
        using HttpClient client = host.Client(user, principalIsOrgAdmin: false);

        using HttpResponseMessage response = await SendAsync(client, "POST", "/api/v1/admin/identity-sources", "{ not json");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [RequiresSqlServerFact]
    public void Every_mapped_admin_endpoint_requires_a_session_and_an_authz_action_and_is_covered_above()
    {
        IReadOnlyList<RouteEndpoint> endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith(IdentityEndpointRouteBuilderExtensions.AdminRoutePrefix, StringComparison.Ordinal) == true)
            .ToList();

        Assert.NotEmpty(endpoints);
        foreach (RouteEndpoint endpoint in endpoints)
        {
            Assert.NotNull(endpoint.Metadata.GetMetadata<AuthzActionMetadata>());
            IReadOnlyList<IAuthorizeData> authorize = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            Assert.Contains(authorize, data => data.Policy == IdentityAuthorizationPolicies.Session);
            Assert.Contains(authorize, data => data.Policy?.StartsWith(AuthzEndpointConventionBuilderExtensions.PolicyPrefix, StringComparison.Ordinal) == true);
        }

        var mapped = endpoints
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                .Select(method => $"{method} {Normalize(endpoint.RoutePattern.RawText!)}"))
            .Order(StringComparer.Ordinal)
            .ToList();
        var tested = Endpoints
            .Select(row => $"{row[0]} {((string)row[1]).Split('?')[0].Replace(AnyId, "{}", StringComparison.Ordinal)}")
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(tested, mapped);
    }

    /// <summary><c>/x/{id:guid}/y</c> becomes <c>/x/{}/y</c>.</summary>
    private static string Normalize(string pattern)
    {
        var builder = new StringBuilder(pattern.Length);
        bool inParameter = false;
        foreach (char c in pattern)
        {
            if (c == '{')
            {
                inParameter = true;
                builder.Append("{}");
            }
            else if (c == '}')
            {
                inParameter = false;
            }
            else if (!inParameter)
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? body)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request, CancellationToken.None);
    }
}
