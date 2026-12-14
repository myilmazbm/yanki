using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Push;
using Yanki.Push.Relay;

namespace Yanki.IntegrationTests.Push;

/// <summary>
/// The relay's gate (T15 c) against a loopback HTTPS stand-in of a push service: what it forwards, and each refusal with
/// the proof that nothing left (no connect asked for, no request seen).
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "xunit disposes it through IAsyncLifetime.DisposeAsync.")]
public sealed class PushRelayGateTests : IAsyncLifetime
{
    private const string Allowed = "notify.windows.com";
    private const string Host = "db5p.notify.windows.com";

    private FakePushEndpoint _service = null!;
    private StandInEgress _egress = null!;
    private PushRelayGate _gate = null!;

    public async Task InitializeAsync()
    {
        _service = await FakePushEndpoint.StartAsync();
        _egress = new StandInEgress(_service, new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Host] = [IPAddress.Loopback],
            ["inward.notify.windows.com"] = [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.1.2.3")],
            ["mapped.notify.windows.com"] = [IPAddress.Parse("::ffff:192.168.1.10")],
        });
        _gate = new PushRelayGate(
            Options.Create(new PushOptions { AllowedHosts = [Allowed] }),
            _egress,
            TimeProvider.System,
            NullLogger<PushRelayGate>.Instance);
    }

    public async Task DisposeAsync()
    {
        _gate.Dispose();
        await _service.DisposeAsync();
    }

    [Fact]
    public async Task Forwards_the_closed_set_of_headers_and_the_body_untouched_and_carries_the_answer_back()
    {
        byte[] body = [.. Enumerable.Range(0, 300).Select(static i => (byte)(i * 7))];
        PushHeaderValue[] headers =
        [
            new(PushHeader.Ttl, "60"),
            new(PushHeader.Urgency, "high"),
            new(PushHeader.Topic, "c1"),
            new(PushHeader.ContentEncoding, "aes128gcm"),
            new(PushHeader.ContentType, "application/octet-stream"),
            new(PushHeader.Authorization, "vapid t=abc.def.ghi, k=BPub"),
        ];

        PushDelivery delivery = await _gate.SendAsync(Request($"https://{Host}/w/?token=opaque", headers, body), CancellationToken.None);

        Assert.Equal(PushDelivery.Answered(201), delivery);
        SeenPush seen = Assert.Single(_service.Requests);
        Assert.Equal("POST", seen.Method);
        Assert.Equal("/w/?token=opaque", seen.PathAndQuery);
        Assert.Equal(body, seen.Body);
        Assert.Equal(
            ["Authorization", "Content-Encoding", "Content-Length", "Content-Type", "Host", "Topic", "TTL", "Urgency"],
            seen.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Host, seen.Headers["Host"]);
        Assert.Equal("vapid t=abc.def.ghi, k=BPub", seen.Headers["Authorization"]);
        Assert.Equal("aes128gcm", seen.Headers["Content-Encoding"]);
    }

    [Fact]
    public async Task Carries_a_retry_after_back()
    {
        _service.Answer = static context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = "7";
            return Task.CompletedTask;
        };

        PushDelivery delivery = await _gate.SendAsync(Request($"https://{Host}/w/"), CancellationToken.None);

        Assert.Equal(PushDelivery.Answered(429, TimeSpan.FromSeconds(7)), delivery);
    }

    [Theory]
    [InlineData("https://evilnotify.windows.com/w/", PushRefusal.NotAllowed)]
    [InlineData("https://notify.windows.com.evil.example/w/", PushRefusal.NotAllowed)]
    [InlineData("https://127.0.0.1/w/", PushRefusal.NotAllowed)]
    [InlineData("https://[::1]/w/", PushRefusal.NotAllowed)]
    [InlineData("https://db5p.notify.windows.com:8443/w/", PushRefusal.NotHttps443)]
    [InlineData("http://db5p.notify.windows.com/w/", PushRefusal.NotHttps443)]
    [InlineData("https://user@db5p.notify.windows.com/w/", PushRefusal.NotHttps443)]
    [InlineData("https://inward.notify.windows.com/w/", PushRefusal.NotAllowed)]
    [InlineData("https://mapped.notify.windows.com/w/", PushRefusal.NotAllowed)]
    [InlineData("https://nowhere.notify.windows.com/w/", PushRefusal.Unreachable)]
    public async Task Refuses_a_target_that_is_not_an_allowed_push_service_and_sends_nothing(string target, PushRefusal refusal)
    {
        PushDelivery delivery = await _gate.SendAsync(Request(target), CancellationToken.None);

        Assert.Equal(PushDelivery.Refused(refusal), delivery);
        Assert.Equal(0, _egress.Connects);
        Assert.Equal(0, _service.Connections);
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task Never_follows_a_redirect()
    {
        _service.Answer = static context =>
        {
            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = $"https://{Host}/elsewhere";
            return Task.CompletedTask;
        };

        PushDelivery delivery = await _gate.SendAsync(Request($"https://{Host}/w/"), CancellationToken.None);

        Assert.Equal(PushDelivery.Refused(PushRefusal.Redirect), delivery);
        Assert.Equal("/w/", Assert.Single(_service.Requests).PathAndQuery);
    }

    [Fact]
    public async Task Gives_up_at_the_deadline()
    {
        _service.Answer = static async context =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status201Created;
        };

        var watch = Stopwatch.StartNew();
        PushDelivery delivery = await _gate.SendAsync(
            Request($"https://{Host}/w/", deadline: DateTimeOffset.UtcNow.AddMilliseconds(400)),
            CancellationToken.None);

        Assert.Equal(PushDelivery.Refused(PushRefusal.Deadline), delivery);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"The gate waited {watch.Elapsed} past a 400 ms deadline.");

        // A deadline already past sends nothing.
        int before = _service.Requests.Count;
        PushDelivery late = await _gate.SendAsync(
            Request($"https://{Host}/w/", deadline: DateTimeOffset.UtcNow.AddSeconds(-1)),
            CancellationToken.None);
        Assert.Equal(PushDelivery.Refused(PushRefusal.Deadline), late);
        Assert.Equal(before, _service.Requests.Count);
    }

    [Fact]
    public async Task Cannot_write_a_header_value_that_would_end_the_line()
    {
        PushHeaderValue[] smuggled = [new(PushHeader.Topic, "a\r\nX-Injected: 1")];

        await Assert.ThrowsAsync<ArgumentException>(
            () => _gate.SendAsync(Request($"https://{Host}/w/", smuggled), CancellationToken.None));
        Assert.Equal(0, _egress.Connects);
        Assert.Empty(_service.Requests);
    }

    private static PushRequest Request(string target, PushHeaderValue[]? headers = null, byte[]? body = null, DateTimeOffset? deadline = null) =>
        new(new Uri(target), headers ?? [], body ?? [1, 2, 3], deadline ?? DateTimeOffset.UtcNow.AddSeconds(10));
}
