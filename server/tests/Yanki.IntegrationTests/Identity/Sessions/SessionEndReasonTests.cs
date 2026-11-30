using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Identity.Sessions;
using Yanki.IntegrationTests.Data;
using Yanki.Testing.Realtime;

namespace Yanki.IntegrationTests.Identity.Sessions;

/// <summary>
/// docs/m3-plan.md P18 (b): <c>GET /api/v1/auth/session</c> answers 401 with <c>{"reason":"revoked"}</c> only when the
/// presented session exists and was ended on purpose; an expired session and no credential get the plain 401. The web
/// client deletes its local data on the reason and keeps it otherwise (K11 d), so a wrong reason loses or leaks data.
/// </summary>
[Collection(SessionLogFileGroup.Name)]
public sealed class SessionEndReasonTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string SessionPath = "/api/v1/auth/session";

    [RequiresSqlServerFact]
    public async Task A_revoked_session_is_told_why()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost node = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        string token = await InsertSessionAsync(expired: false, cts.Token);
        await SessionParts.ExecuteAsync(
            fixture,
            "UPDATE sessions SET revoked_at = SYSUTCDATETIME() WHERE token_hash = @hash;",
            cts.Token,
            new SqlParameter("@hash", Hash(token)));

        using HttpResponseMessage response = await GetSessionAsync(node, token, cts.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
        Assert.Equal("revoked", body.RootElement.GetProperty("reason").GetString());
    }

    [RequiresSqlServerFact]
    public async Task An_expired_session_gets_no_reason()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost node = await SessionNodeHost.StartAsync(fixture.ConnectionString);
        string token = await InsertSessionAsync(expired: true, cts.Token);

        using HttpResponseMessage response = await GetSessionAsync(node, token, cts.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("reason", await response.Content.ReadAsStringAsync(cts.Token), StringComparison.Ordinal);
    }

    [RequiresSqlServerFact]
    public async Task No_credential_and_an_unknown_token_get_no_reason()
    {
        using CancellationTokenSource cts = TestTimeouts.Cts();
        await using SessionNodeHost node = await SessionNodeHost.StartAsync(fixture.ConnectionString);

        using HttpResponseMessage none = await GetSessionAsync(node, token: null, cts.Token);
        using HttpResponseMessage unknown = await GetSessionAsync(node, SessionToken.Create(), cts.Token);

        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.DoesNotContain("reason", await none.Content.ReadAsStringAsync(cts.Token), StringComparison.Ordinal);
        Assert.DoesNotContain("reason", await unknown.Content.ReadAsStringAsync(cts.Token), StringComparison.Ordinal);
    }

    /// <summary>A session row written straight to SQL (never authenticated, so no node has it cached).</summary>
    private async Task<string> InsertSessionAsync(bool expired, CancellationToken ct)
    {
        Guid userId = (await fixture.CreateUsersAsync(1, "end-reason-" + Guid.NewGuid().ToString("N")[..8] + "-", ct))[0];
        string token = SessionToken.Create();
        var store = new SqlSessionStore(new Yanki.Data.SqlConnectionSource(Microsoft.Extensions.Options.Options.Create(
            new Yanki.Data.DatabaseOptions { ConnectionString = fixture.ConnectionString })));
        DateTime now = DateTime.UtcNow;
        Assert.True(await store.InsertAsync(
            Guid.CreateVersion7(),
            Hash(token),
            userId,
            deviceId: null,
            SessionAuthMethod.LdapBind,
            ipAddress: null,
            userAgent: null,
            issuedAt: expired ? now.AddDays(-2) : now,
            expiresAt: expired ? now.AddDays(-1) : now.AddDays(1),
            ct));
        return token;
    }

    private static string Hash(string token)
    {
        Assert.True(SessionToken.TryHash(token, out TokenHash hash));
        return hash.ToStoredForm();
    }

    private static async Task<HttpResponseMessage> GetSessionAsync(SessionNodeHost node, string? token, CancellationToken ct)
    {
        using HttpClient http = node.Server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, SessionPath);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await http.SendAsync(request, ct);
    }
}
