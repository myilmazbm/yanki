using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Ids;
using Yanki.Core.Users;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Users;

/// <summary>
/// The directory endpoints in the real host over an in-memory directory (docs/protocol.md "Kullanıcı dizini"): the
/// order of the checks (format, then the shared bucket, then the read), the limits, and the exact wire fields.
/// </summary>
public sealed class UserEndpointTests : IDisposable
{
    private const int Burst = 3;

    private readonly FakeDirectory _directory = new();
    private readonly YankiApplicationFactory _factory = new();
    private readonly WebApplicationFactory<Yanki.Server.Program> _host;

    public UserEndpointTests()
    {
        _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IUserDirectory>();
            services.AddSingleton<IUserDirectory>(_directory);
            ChatHostFixture.UseHeaderSessions(services);
            services.Configure<UserDirectoryOptions>(static options =>
            {
                options.RequestsPerSecond = 0.1;
                options.Burst = Burst;
            });
        }));
    }

    [Fact]
    public async Task Only_the_protocol_fields_leave_the_server_and_upn_is_omitted_when_absent()
    {
        DirectoryUserRecord bob = new(Guid.NewGuid(), "Bora Kaya", "bob@corp.example", true);
        DirectoryUserRecord dave = new(Guid.NewGuid(), "Cavit Er", null, false);
        _directory.Users.AddRange([bob, dave]);
        using HttpClient client = Client();

        ChatHttpAnswer resolved = await ChatHttpAnswer.PostAsync(client, "/api/v1/users/resolve", new { userIds = new[] { bob.Id, dave.Id, bob.Id, Guid.NewGuid() } });

        Assert.Equal(200, resolved.Status);
        JsonElement[] users = [.. resolved.Json.GetProperty("users").EnumerateArray().OrderBy(u => u.GetProperty("displayName").GetString(), StringComparer.Ordinal)];
        Assert.Equal(
            [$$"""{"id":"{{bob.Id:D}}","displayName":"Bora Kaya","active":true,"upn":"bob@corp.example"}""", $$"""{"id":"{{dave.Id:D}}","displayName":"Cavit Er","active":false}"""],
            users.Select(u => u.GetRawText()));
        Assert.Equal(3, _directory.LastResolve!.Count); // duplicates once

        ChatHttpAnswer found = await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/users/search?q=%20%C3%87A%C4%9EL%20&limit=5");
        Assert.Equal((200, """{"users":[]}"""), (found.Status, found.Body));
        Assert.Equal(("cagl", 5), _directory.LastSearch); // trimmed and folded
    }

    [Theory]
    [InlineData("POST", "/api/v1/users/resolve", """{"userIds":[]}""")]
    [InlineData("POST", "/api/v1/users/resolve", """{"userIds":["not-an-id"]}""")]
    [InlineData("POST", "/api/v1/users/resolve", """{"ids":[]}""")]
    [InlineData("POST", "/api/v1/users/resolve", """[]""")]
    [InlineData("GET", "/api/v1/users/search", null)]
    [InlineData("GET", "/api/v1/users/search?q=", null)]
    [InlineData("GET", "/api/v1/users/search?q=%20%20", null)]
    [InlineData("GET", "/api/v1/users/search?q=ca&limit=0", null)]
    [InlineData("GET", "/api/v1/users/search?q=ca&limit=51", null)]
    [InlineData("GET", "/api/v1/users/search?q=ca&limit=+5", null)]
    public async Task A_malformed_request_is_bad_request_and_spends_no_budget(string method, string path, string? body)
    {
        using HttpClient client = Client();
        for (int i = 0; i <= Burst; i++)
        {
            ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, method, path, body);
            Assert.Equal((400, """{"title":"Bad Request","status":400,"code":"bad_request"}"""), (answer.Status, answer.Body));
        }

        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/users/search?q=a")).Status);
    }

    [Fact]
    public async Task The_limits_of_one_call_are_200_distinct_ids_and_100_code_points()
    {
        using HttpClient client = Client();
        Guid[] ids = [.. Enumerable.Range(0, 200).Select(_ => Guid.NewGuid())];
        string emoji = string.Concat(Enumerable.Repeat("😀", 100)); // 100 code points, 200 UTF-16 units

        Assert.Equal(200, (await ChatHttpAnswer.PostAsync(client, "/api/v1/users/resolve", new { userIds = ids.Concat(ids) })).Status);
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/users/search?q={Uri.EscapeDataString(emoji)}")).Status);
        Assert.Equal(400, (await ChatHttpAnswer.PostAsync(client, "/api/v1/users/resolve", new { userIds = ids.Append(Guid.NewGuid()) })).Status);
        Assert.Equal(400, (await ChatHttpAnswer.SendAsync(client, "GET", $"/api/v1/users/search?q={Uri.EscapeDataString(emoji + "a")}")).Status);
    }

    [Fact]
    public async Task Resolve_and_search_share_one_bucket_per_user()
    {
        using HttpClient client = Client();
        using HttpClient other = Client();
        for (int i = 0; i < Burst; i++)
        {
            string path = i % 2 == 0 ? "/api/v1/users/search?q=a" : "/api/v1/users/search?q=b";
            Assert.Equal(200, (await ChatHttpAnswer.SendAsync(client, "GET", path)).Status);
        }

        ChatHttpAnswer limited = await ChatHttpAnswer.PostAsync(client, "/api/v1/users/resolve", new { userIds = new[] { Guid.NewGuid() } });

        Assert.Equal(429, limited.Status);
        Assert.Equal("rate_limited", limited.Json.GetProperty("code").GetString());
        Assert.True(limited.Json.GetProperty("retryAfterMs").GetInt64() > 0);
        Assert.NotNull(limited.RetryAfter);
        Assert.Equal(200, (await ChatHttpAnswer.SendAsync(other, "GET", "/api/v1/users/search?q=a")).Status);
    }

    [Fact]
    public async Task A_transient_backend_failure_is_unavailable()
    {
        _directory.Unavailable = true;
        using HttpClient client = Client();

        ChatHttpAnswer answer = await ChatHttpAnswer.SendAsync(client, "GET", "/api/v1/users/search?q=a");

        Assert.Equal((503, """{"title":"Service Unavailable","status":503,"code":"unavailable"}"""), (answer.Status, answer.Body));
    }

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
    }

    private HttpClient Client()
    {
        HttpClient client = _host.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{UuidV7.Shared.Next():D};0");
        return client;
    }

    private sealed class FakeDirectory : IUserDirectory
    {
        public List<DirectoryUserRecord> Users { get; } = [];

        public bool Unavailable { get; set; }

        public IReadOnlyCollection<Guid>? LastResolve { get; private set; }

        public (string Prefix, int Limit)? LastSearch { get; private set; }

        public Task<IReadOnlyList<DirectoryUserRecord>> ResolveAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            LastResolve = userIds;
            return Task.FromResult<IReadOnlyList<DirectoryUserRecord>>([.. Users.Where(u => userIds.Contains(u.Id))]);
        }

        public Task<IReadOnlyList<DirectoryUserRecord>> SearchAsync(string foldedPrefix, int limit, CancellationToken cancellationToken)
        {
            ThrowIfUnavailable();
            LastSearch = (foldedPrefix, limit);
            return Task.FromResult(UserDirectoryIndex.Build([.. Users.Where(u => u.Active)]).Search(foldedPrefix, limit));
        }

        private void ThrowIfUnavailable()
        {
            if (Unavailable)
            {
                throw new DataUnavailableException(DataUnavailableException.DefaultMessage);
            }
        }
    }
}
