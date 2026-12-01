using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Operations;
using Yanki.IntegrationTests.Chat;
using Yanki.IntegrationTests.Host;
using Yanki.IntegrationTests.Identity.Admin;

namespace Yanki.IntegrationTests.Operations;

/// <summary>
/// <c>POST /api/v1/client-errors</c> through the real host (T11, P19 i): the order of its answers (session, 413, 400,
/// 429), what reaches the store after scrubbing, and the completion report going to the loss audit instead of the error
/// table. The sink and the recorder are captured; the SQL writers are covered by <see cref="OperationsDataTests"/>.
/// </summary>
public sealed class ClientErrorIntakeTests : IDisposable
{
    private const int Burst = 3;

    private readonly YankiApplicationFactory _factory = new();
    private readonly WebApplicationFactory<Yanki.Server.Program> _host;
    private readonly CapturingSink _sink = new();
    private readonly CapturingRecorder _recorder = new();

    public ClientErrorIntakeTests() =>
        _host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            ChatHostFixture.UseStore(services, new InMemoryChatStore());
            ChatHostFixture.UseHeaderSessions(services);
            services.AddSingleton<IClientErrorSink>(_sink);
            services.AddSingleton<ILossAuditRecorder>(_recorder);
            services.Configure<OperationsOptions>(static options =>
            {
                options.MaxClientErrorBytes = 2_048;
                options.ClientErrorBurst = Burst;
                options.ClientErrorsPerMinute = 0.1;
            });
        }));

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task The_intake_needs_a_session()
    {
        using HttpClient anonymous = _host.CreateClient();
        using HttpResponseMessage response = await anonymous.PostAsync(
            new Uri("/api/v1/client-errors", UriKind.Relative), Json("""{"kind":"unhandled","message":"x","occurredAt":"2026-12-01T10:00:00Z"}"""));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_sink.Reports);
    }

    [Fact]
    public async Task A_report_is_scrubbed_before_it_is_stored()
    {
        Guid user = Guid.CreateVersion7();
        using HttpClient client = Client(user);
        const string Conversation = "0190f0a1-0000-7000-8000-000000000001";
        string body = $$"""
            {
              "kind": "unhandled",
              "message": "send failed for ali@corp.example with Bearer abcDEF123456 at https://yanki.corp.example/api/v1/sync?token=s3cr3t",
              "occurredAt": "2026-12-01T10:00:00+03:00",
              "platform": "web",
              "appVersion": "1.2.3+abc",
              "stack": "Error\n    at C:\\Users\\ali\\app.js:1\n    at token eyJhbGciOi.eyJzdWIiOi.c2ln and 9f8e7d6c5b4a39281706f5e4d3c2b1a0",
              "context": { "conversationId": "{{Conversation}}", "seq": 42, "draftText": "merhaba", "userName": "Ali", "nested": { "code": "E1" } }
            }
            """;

        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/v1/client-errors", UriKind.Relative), Json(body));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        ClientErrorReport report = Assert.Single(_sink.Reports);
        Assert.Equal(user, report.UserId);
        Assert.Equal(ClientErrorKinds.Unhandled, report.Kind);
        Assert.Equal(DevicePlatform.Web, report.Platform);
        Assert.Equal("1.2.3+abc", report.AppVersion);
        Assert.Equal(new DateTime(2026, 12, 1, 7, 0, 0, DateTimeKind.Utc), report.OccurredAt);
        Assert.Equal(
            "send failed for <email> with Bearer <token> at https://yanki.corp.example/api/v1/sync?<query>",
            report.Message);
        Assert.Equal("Error\n    at C:\\Users\\<user>\\app.js:1\n    at token <token> and <token>", report.Stack);
        Assert.Equal($$$"""{"conversationId":"{{{Conversation}}}","seq":42,"nested":{"code":"E1"}}""", report.Context);
    }

    [Fact]
    public async Task The_answers_follow_the_documented_order()
    {
        using HttpClient client = Client(Guid.CreateVersion7());
        var uri = new Uri("/api/v1/client-errors", UriKind.Relative);
        string tooLarge = $$"""{"kind":"unhandled","message":"{{new string('a', 3_000)}}","occurredAt":"2026-12-01T10:00:00Z"}""";

        // Size first: an oversized body with an unknown kind is 413, and spends no token.
        using (HttpResponseMessage response = await client.PostAsync(uri, Json(tooLarge.Replace("unhandled", "nope", StringComparison.Ordinal))))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        }

        // Shape next: an unknown kind, audit counts on an ordinary report, a completion without counts, a context that
        // is not an object. None spends a token.
        foreach (string invalid in new[]
        {
            """{"kind":"nope","message":"x","occurredAt":"2026-12-01T10:00:00Z"}""",
            """{"kind":"unhandled","message":"x","occurredAt":"2026-12-01T10:00:00Z","audit":{"conversationsChecked":1,"mismatches":0,"failedOperations":0}}""",
            """{"kind":"audit_completed","message":"x","occurredAt":"2026-12-01T10:00:00Z"}""",
            """{"kind":"unhandled","message":"x","occurredAt":"2026-12-01T10:00:00Z","context":[1]}""",
            """{"kind":"unhandled","message":"x","occurredAt":"2026-12-01T10:00:00"}""",
        })
        {
            using HttpResponseMessage response = await client.PostAsync(uri, Json(invalid));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        // Then the bucket: the burst passes, the next is 429 with Retry-After.
        for (int i = 0; i < Burst; i++)
        {
            using HttpResponseMessage accepted = await client.PostAsync(uri, Json("""{"kind":"ws_close","message":"1006","occurredAt":"2026-12-01T10:00:00Z"}"""));
            Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        }

        using HttpResponseMessage limited = await client.PostAsync(uri, Json("""{"kind":"ws_close","message":"1006","occurredAt":"2026-12-01T10:00:00Z"}"""));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(Burst, _sink.Reports.Count);
    }

    [Fact]
    public async Task A_completion_report_updates_the_loss_audit_and_is_not_stored_as_an_error()
    {
        Guid user = Guid.CreateVersion7();
        using HttpClient client = Client(user);

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/v1/client-errors", UriKind.Relative),
            Json("""{"kind":"audit_completed","message":"done","occurredAt":"2026-12-01T10:00:00Z","platform":"windows","appVersion":"0.3.0","audit":{"conversationsChecked":12,"mismatches":1,"failedOperations":2}}"""));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(_sink.Reports);
        LossAuditCompletion completion = Assert.Single(_recorder.Completions);
        Assert.Equal(user, completion.Sighting.UserId);
        Assert.Equal(DevicePlatform.Windows, completion.Platform);
        Assert.Equal("0.3.0", completion.AppVersion);
        Assert.Equal((12, 1, 2), (completion.ConversationsChecked, completion.Mismatches, completion.FailedOperations));
    }

    private HttpClient Client(Guid userId)
    {
        HttpClient client = _host.CreateClient();
        client.DefaultRequestHeaders.Add(AdminHostFixture.SessionHeader, $"{userId:D};0");
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private sealed class CapturingSink : IClientErrorSink
    {
        public ConcurrentQueue<ClientErrorReport> Reports { get; } = new();

        public bool TryAccept(ClientErrorReport report)
        {
            Reports.Enqueue(report);
            return true;
        }
    }

    private sealed class CapturingRecorder : ILossAuditRecorder
    {
        public ConcurrentQueue<LossAuditCompletion> Completions { get; } = new();

        public bool Enabled => true;

        public void Synced(LossAuditSighting sighting)
        {
        }

        public void DigestRequested(LossAuditSighting sighting)
        {
        }

        public void Completed(LossAuditCompletion completion) => Completions.Enqueue(completion);
    }
}
