using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Identity;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Chat;

/// <summary>
/// The real host with the chat module's real use cases, endpoints and authorization, over
/// <see cref="InMemoryChatStore"/> in place of the data layer and the hub, and the header session scheme
/// of the admin tests. No SQL. Every test makes its own users, so the shared store and buckets do not
/// couple tests.
/// </summary>
public sealed class ChatHostFixture : IDisposable
{
    /// <summary>The group cap the host runs with (small, so the cap paths are cheap to reach).</summary>
    public const int MaxGroupMembers = 4;

    /// <summary>Member-add requests per user and minute.</summary>
    public const int MemberAddsPerMinute = 5;

    private readonly YankiApplicationFactory _factory = new();
    private readonly WebApplicationFactory<Yanki.Server.Program> _host;

    public ChatHostFixture()
    {
        _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            UseStore(services, Store);
            UseHeaderSessions(services);
            services.Configure<ChatOptions>(static options =>
            {
                options.MaxGroupMembers = MaxGroupMembers;
                options.MemberAddsPerMinute = MemberAddsPerMinute;
                options.MaxGroupTitleLength = 5;
            });
        }));
    }

    internal InMemoryChatStore Store { get; } = new();

    public IServiceProvider Services => _host.Services;

    /// <summary>Replaces the data interfaces and the hub seams of the chat module with <paramref name="store"/>.</summary>
    internal static void UseStore(IServiceCollection services, InMemoryChatStore store)
    {
        Replace<IConversationReader>(services, store);
        Replace<IConversationWriter>(services, store);
        Replace<IChatMessageWriter>(services, store);
        Replace<IReadCursorWriter>(services, store);
        Replace<IConversationMembership>(services, store);

        // M5 (m5-integration): the product's call module wraps the node's sink (P19's membership step); the store takes
        // the node sink's place behind that wrapper.
        Yanki.Server.Endpoints.Meetings.MeetingsRegistration.ReplaceNodeSink(services, store);
    }

    /// <summary>Authenticates from <see cref="AdminHostFixture.SessionHeader"/> instead of a session token.</summary>
    internal static void UseHeaderSessions(IServiceCollection services) =>
        services.PostConfigure<AuthenticationOptions>(static options =>
        {
            if (options.SchemeMap.TryGetValue(IdentityAuthenticationSchemes.Session, out AuthenticationSchemeBuilder? scheme))
            {
                scheme.HandlerType = typeof(HeaderSessionHandler);
            }
        });

    /// <summary>A client whose requests carry a session of <paramref name="userId"/>.</summary>
    public HttpClient Client(Guid userId)
    {
        HttpClient client = _host.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{userId:D};0");
        return client;
    }

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
    }

    private static void Replace<T>(IServiceCollection services, InMemoryChatStore store)
        where T : class
    {
        services.RemoveAll<T>();
        services.AddSingleton<T>((T)(object)store);
    }
}

/// <summary>One HTTP exchange as the tests compare it.</summary>
/// <param name="Status">Status code.</param>
/// <param name="Body">Body text.</param>
/// <param name="RetryAfter">The <c>Retry-After</c> header, if any.</param>
public sealed record ChatHttpAnswer(int Status, string Body, string? RetryAfter)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public static async Task<ChatHttpAnswer> SendAsync(HttpClient client, string method, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request, CancellationToken.None);
        return new ChatHttpAnswer(
            (int)response.StatusCode,
            await response.Content.ReadAsStringAsync(CancellationToken.None),
            response.Headers.RetryAfter?.ToString());
    }

    public static Task<ChatHttpAnswer> PostAsync(HttpClient client, string path, object body) =>
        SendAsync(client, "POST", path, JsonSerializer.Serialize(body, JsonOptions));

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
