using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Core.Push;
using Yanki.Push;
using Yanki.Push.Rule;
using Yanki.Push.Sender;

namespace Yanki.UnitTests.Push;

/// <summary>
/// M5 (T15 c): what the sender does with each answer a push service can give (exactly what <see cref="IPushTransport"/>
/// returns), the headers per kind, a record that carries no content and no key, and push off sending nothing.
/// </summary>
public sealed class PushSenderTests
{
    private const string Endpoint = "https://db5.notify.example.net/w/abc";

    /// <summary>The configured ring length (<c>Yanki:Media:RingSeconds</c>), not the default, so the TTL is seen to come from it.</summary>
    private const int RingSeconds = 45;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly FakePushService _service = new();
    private readonly RecordingSubscriptions _subscriptions = new();
    private readonly FakeWebPushKeyStore _keys = new();
    private readonly RingRows _rows = new();
    private readonly ECDiffieHellman _browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

    [Fact]
    public async Task An_accepted_message_push_carries_the_kind_and_ids_only_encrypted_and_signed()
    {
        PushSender sender = Sender();
        Guid conversation = Guid.CreateVersion7();
        Guid message = Guid.CreateVersion7();

        await sender.SendAsync(Work(WebPushPayload.ForMessage(conversation, message)), CancellationToken.None);

        FakePushRecord record = Assert.Single(_service.Records);
        Assert.Equal(new Uri(Endpoint), record.Target);
        Assert.Equal("86400", record.Header(PushHeader.Ttl));
        Assert.Equal("normal", record.Header(PushHeader.Urgency));
        Assert.Equal(await TopicAsync(Endpoint, conversation), record.Header(PushHeader.Topic));
        Assert.Equal("aes128gcm", record.Header(PushHeader.ContentEncoding));
        Assert.StartsWith("vapid t=", record.Header(PushHeader.Authorization), StringComparison.Ordinal);

        // The body opens only with the browser's key and says nothing but the kind and the ids.
        byte[]? opened = WebPushEncryption.Decrypt(record.Body, _browser, _auth);
        Assert.Equal(
            $$"""{"kind":"message","conversationId":"{{conversation:D}}","messageId":"{{message:D}}"}""",
            Encoding.UTF8.GetString(opened!));
        string everything = Encoding.Latin1.GetString(record.Body) + string.Concat(record.Headers.Select(h => h.Value));
        Assert.DoesNotContain(conversation.ToString("D"), everything, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString((await _keys.GetAsync(CancellationToken.None))!.PrivateKey), Convert.ToHexString(record.Body), StringComparison.Ordinal);
        Assert.DoesNotContain(Endpoint, record.ToString(), StringComparison.Ordinal);
        Assert.Empty(_subscriptions.Gone);
    }

    [Fact]
    public async Task A_ring_is_urgent_lives_for_the_configured_ring_length_and_replaces_by_call()
    {
        PushSender sender = Sender();
        Guid call = Guid.CreateVersion7();
        PushWork work = Work(WebPushPayload.ForIncomingCall(Guid.CreateVersion7(), call)) with { Expires = _time.GetUtcNow().AddSeconds(27.4) };
        _rows.Ringing.Add((call, work.Target.UserId));

        await sender.SendAsync(work, CancellationToken.None);

        // P33 a: the ring length, the same for every ring and callee, not the ring's remaining seconds (27.4 here).
        FakePushRecord record = Assert.Single(_service.Records);
        Assert.Equal("45", record.Header(PushHeader.Ttl));
        Assert.Equal("high", record.Header(PushHeader.Urgency));
        Assert.Equal(await TopicAsync(Endpoint, call), record.Header(PushHeader.Topic));

        // A ring whose time is over is not sent at all.
        _time.Advance(TimeSpan.FromSeconds(30));
        await sender.SendAsync(work, CancellationToken.None);
        Assert.Single(_service.Records);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public async Task Gone_removes_the_subscription(int status)
    {
        _service.AnswerWith(_ => PushDelivery.Answered(status));
        PushSender sender = Sender();

        await sender.SendAsync(Work(Message()), CancellationToken.None);

        Assert.Equal([Endpoint], _subscriptions.Gone);
        Assert.Equal(0, sender.RetriesWaiting);
    }

    [Fact]
    public async Task A_rate_limit_or_a_server_error_is_retried_later_at_most_three_times()
    {
        _service.AnswerWith(_ => PushDelivery.Answered(429, TimeSpan.FromSeconds(3)));
        PushSender sender = Sender();

        await sender.SendAsync(Work(Message()), CancellationToken.None);
        Assert.Equal(1, sender.RetriesWaiting);
        sender.PumpRetries();
        Assert.Equal(0, sender.Pending);

        // Retry-After is honoured; then the retry goes to the queue.
        _time.Advance(TimeSpan.FromSeconds(3));
        sender.PumpRetries();
        Assert.Equal(1, sender.Pending);

        // Attempt 2 (500) waits again; attempt 3 is the last.
        _service.AnswerWith(_ => PushDelivery.Answered(503));
        await sender.SendAsync(Work(Message()) with { Attempt = 1 }, CancellationToken.None);
        Assert.Equal(1, sender.RetriesWaiting);
        await sender.SendAsync(Work(Message()) with { Attempt = 2 }, CancellationToken.None);
        Assert.Equal(1, sender.RetriesWaiting);
        Assert.Empty(_subscriptions.Gone);
    }

    [Fact]
    public async Task A_ring_whose_row_no_longer_rings_is_not_sent_on_its_retry()
    {
        _service.AnswerWith(_ => PushDelivery.Answered(503));
        PushSender sender = Sender();
        Guid call = Guid.CreateVersion7();
        PushWork work = Work(WebPushPayload.ForIncomingCall(Guid.CreateVersion7(), call)) with { Expires = _time.GetUtcNow().AddSeconds(30) };
        _rows.Ringing.Add((call, work.Target.UserId));

        await sender.SendAsync(work, CancellationToken.None);
        Assert.Single(_service.Records);
        Assert.Equal(1, sender.RetriesWaiting);

        // Answered on another device before the retry is due: the retry reads the row again and sends nothing.
        _rows.Ringing.Clear();
        _time.Advance(TimeSpan.FromSeconds(2));
        await sender.SendAsync(work with { Attempt = 1 }, CancellationToken.None);
        Assert.Single(_service.Records);
        Assert.Equal(2, _rows.Asked);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(413)]
    public async Task Any_other_answer_is_counted_and_dropped(int status)
    {
        _service.AnswerWith(_ => PushDelivery.Answered(status));
        PushSender sender = Sender();

        await sender.SendAsync(Work(Message()), CancellationToken.None);

        Assert.Single(_service.Records);
        Assert.Equal(0, sender.RetriesWaiting);
        Assert.Empty(_subscriptions.Gone);
    }

    [Theory]
    [InlineData(PushRefusal.Redirect)]
    [InlineData(PushRefusal.NotAllowed)]
    [InlineData(PushRefusal.Unreachable)]
    [InlineData(PushRefusal.Deadline)]
    [InlineData(PushRefusal.RelayUnreachable)]
    public async Task A_refusal_of_the_transport_is_dropped(PushRefusal refusal)
    {
        _service.AnswerWith(_ => PushDelivery.Refused(refusal));
        PushSender sender = Sender();

        await sender.SendAsync(Work(Message()), CancellationToken.None);

        Assert.Equal(0, sender.RetriesWaiting);
        Assert.Empty(_subscriptions.Gone);
    }

    [Theory]
    [InlineData("https://notify.example.net.evil.example/w")]
    [InlineData("https://evilnotify.example.net/w")]
    [InlineData("https://intranet.corp.example/w")]
    public async Task A_target_off_the_allow_list_never_reaches_the_transport(string endpoint)
    {
        PushSender sender = Sender();

        await sender.SendAsync(Work(Message()) with { Target = Target(endpoint) }, CancellationToken.None);

        Assert.Empty(_service.Records);
    }

    [Fact]
    public async Task With_push_off_nothing_is_built_or_sent()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IPushTransport>(_ => throw new InvalidOperationException("Push is off: no transport may be built."));
        PushSender sender = Sender(enabled: false, services);

        await sender.SendAsync(Work(Message()), CancellationToken.None);

        Assert.Equal(PushRoute.Off, new PushTransportResolver(Options(enabled: false), services.BuildServiceProvider()).Route);
    }

    [Fact]
    public async Task The_topic_is_keyed_per_subscription_conversation_and_key()
    {
        PushSender sender = Sender();
        Guid first = Guid.CreateVersion7();
        Guid second = Guid.CreateVersion7();
        const string Other = "https://db5.notify.example.net/w/other";

        await sender.SendAsync(Work(WebPushPayload.ForMessage(first, Guid.CreateVersion7())), CancellationToken.None);
        await sender.SendAsync(Work(WebPushPayload.ForMissedCall(first, Guid.CreateVersion7())), CancellationToken.None);
        await sender.SendAsync(Work(WebPushPayload.ForMessage(second, Guid.CreateVersion7())), CancellationToken.None);
        await sender.SendAsync(Work(WebPushPayload.ForMessage(first, Guid.CreateVersion7())) with { Target = Target(Other) }, CancellationToken.None);
        await _keys.SetAsync(VapidToken.Generate(), CancellationToken.None);
        await sender.SendAsync(Work(WebPushPayload.ForMessage(first, Guid.CreateVersion7())), CancellationToken.None);

        string[] topics = [.. _service.Records.Select(r => r.Header(PushHeader.Topic)!)];
        Assert.Equal(topics[0], topics[1]);
        Assert.Equal(4, topics.Skip(1).Distinct().Count());
        Assert.All(topics, t => Assert.Matches("^[A-Za-z0-9_-]{32}$", t));
    }

    [Fact]
    public void The_topic_is_the_protocols_construction_exactly()
    {
        // A known answer computed once outside .NET (RFC 5869 HKDF and RFC 2104 HMAC by hand, RFC 4648 base64url) from
        // docs/protocol.md "Yük": the info label, the 0x00 separator, the UUID's network-order bytes and the cut to 32 are
        // what M6's phones and the relay rest on.
        byte[] privateKey = [.. Enumerable.Range(1, 32).Select(static b => (byte)b)];
        byte[] key = PushTopic.DeriveKey(new WebPushKeyPair(new byte[65], privateKey));

        Assert.Equal(
            "7-sQ4OP7w0fDTipjas-d4a7nd5ufABsF",
            PushTopic.Of(key, "https://fcm.googleapis.com/fcm/send/known-answer", Guid.Parse("0190f3a2-7b1c-7def-8a12-3456789abcde")));
    }

    [Fact]
    public async Task Every_kind_has_one_ciphertext_length_and_opens_to_the_protocols_payload()
    {
        PushSender sender = Sender();
        Guid conversation = Guid.CreateVersion7();
        Guid call = Guid.CreateVersion7();
        PushWork ring = Work(WebPushPayload.ForIncomingCall(conversation, call)) with { Expires = _time.GetUtcNow().AddSeconds(30) };
        _rows.Ringing.Add((call, ring.Target.UserId));

        await sender.SendAsync(Work(WebPushPayload.ForMessage(conversation, Guid.CreateVersion7())), CancellationToken.None);
        await sender.SendAsync(Work(WebPushPayload.ForMissedCall(conversation, call)), CancellationToken.None);
        await sender.SendAsync(ring, CancellationToken.None);

        Assert.Equal(3, _service.Records.Count);
        Assert.All(_service.Records, r => Assert.Equal(WebPushEncryption.PaddedBodyBytes, r.Body.Length));
        Assert.Equal(
            $$"""{"kind":"incoming_call","conversationId":"{{conversation:D}}","callId":"{{call:D}}"}""",
            Encoding.UTF8.GetString(WebPushEncryption.Decrypt(_service.Records[2].Body, _browser, _auth)!));
    }

    [Fact]
    public async Task Without_a_subject_nothing_is_sent_and_the_server_address_is_never_the_contact()
    {
        PushSender silent = Sender(subject: null);
        await silent.SendAsync(Work(Message()), CancellationToken.None);
        Assert.Empty(_service.Records);

        PushSender sender = Sender();
        await sender.SendAsync(Work(Message()), CancellationToken.None);
        string token = Assert.Single(_service.Records).Header(PushHeader.Authorization)!["vapid t=".Length..];
        string claims = Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(token.Split('.')[1]));
        Assert.Contains("\"sub\":\"mailto:push-admin@corp.example\"", claims, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_names_a_missing_subject_and_the_key_is_not_announced()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IPushTransport>(_service);
        ServiceProvider provider = services.BuildServiceProvider();
        var resolver = new PushTransportResolver(Options(enabled: true, subject: null), provider);

        Yanki.Core.Diagnostics.DoctorResult result = await new PushDoctorCheck(Options(enabled: true, subject: null), resolver, _keys).RunAsync(CancellationToken.None);

        Assert.Equal(Yanki.Core.Diagnostics.DoctorSeverity.Error, result.Severity);
        Assert.Contains("Yanki:Push:Subject is not set", result.Message, StringComparison.Ordinal);
        Assert.Null(await new PushAvailability(resolver, _keys).GetAnnouncedPublicKeyAsync(CancellationToken.None));
        Assert.NotNull(await new PushAvailability(new PushTransportResolver(Options(enabled: true), provider), _keys).GetAnnouncedPublicKeyAsync(CancellationToken.None));
        Assert.False(PushOptions.IsSubject("https://user:pw@corp.example/"));
        Assert.False(PushOptions.IsSubject("mailto:nobody"));
        Assert.False(PushOptions.IsSubject("http://corp.example/"));
    }

    private async Task<string> TopicAsync(string endpoint, Guid id) =>
        PushTopic.Of(PushTopic.DeriveKey((await _keys.GetAsync(CancellationToken.None))!), endpoint, id);

    private static WebPushPayload Message() => WebPushPayload.ForMessage(Guid.CreateVersion7(), Guid.CreateVersion7());

    private PushWork Work(WebPushPayload payload) =>
        new(Target(Endpoint), payload, _time.GetUtcNow(), _time.GetUtcNow().AddDays(1));

    private PushTarget Target(string endpoint) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), endpoint, WebPushEncryption.UncompressedPoint(_browser.ExportParameters(false)), _auth);

    private static IOptions<PushOptions> Options(bool enabled, string? subject = "mailto:push-admin@corp.example") => Microsoft.Extensions.Options.Options.Create(new PushOptions
    {
        Enabled = enabled,
        Subject = subject,
        AllowedHosts = ["notify.example.net"],
        Relay = new PushRelayOptions { Url = "https://relay.corp.example:9445", AllowedThumbprints = [new string('a', 40)] },
    });

    private PushSender Sender(bool enabled = true, ServiceCollection? services = null, string? subject = "mailto:push-admin@corp.example")
    {
        if (services is null)
        {
            services = new ServiceCollection();
            services.AddSingleton<IPushTransport>(_service);
        }

        IOptions<PushOptions> options = Options(enabled, subject);
        return new PushSender(
            new PushTransportResolver(options, services.BuildServiceProvider()),
            _keys,
            _subscriptions,
            _rows,
            options,
            Microsoft.Extensions.Options.Options.Create(new MediaOptions { RingSeconds = RingSeconds }),
            new PushMetrics(),
            _time,
            NullLogger<PushSender>.Instance);
    }

    /// <summary>The ring state the sender reads before each attempt of an incoming call.</summary>
    private sealed class RingRows : IPushRuleSource
    {
        public HashSet<(Guid CallId, Guid UserId)> Ringing { get; } = [];

        public int Asked { get; private set; }

        public Task<bool> IsRingingAsync(Guid callId, Guid userId, CancellationToken cancellationToken)
        {
            Asked++;
            return Task.FromResult(Ringing.Contains((callId, userId)));
        }

        public Task<Guid> ReadStartCursorAsync(TimeSpan margin, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MessagePage> ReadMessagesAsync(Guid? after, Guid? upTo, TimeSpan margin, TimeSpan maxAge, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> ReadMessageIdsAsync(Guid after, Guid upTo, TimeSpan margin, TimeSpan maxAge, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<MessagePage> ReadMessagesByIdAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RingingRow>> ReadRingingAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ParticipantNow>> ReadParticipantsAsync(IReadOnlyCollection<(Guid CallId, Guid UserId)> rows, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<(Guid ConversationId, Guid UserId), long>> ReadLastReadAsync(
            IReadOnlyCollection<(Guid ConversationId, Guid UserId)> memberships, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingSubscriptions : IPushSubscriptionStore
    {
        public List<string> Gone { get; } = [];

        public Task<bool> RemoveGoneAsync(string endpoint, CancellationToken cancellationToken)
        {
            Gone.Add(endpoint);
            return Task.FromResult(true);
        }

        public Task<PushSubscriptionPut> PutAsync(PushSubscriptionRegistration registration, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RemoveAsync(Guid userId, string endpoint, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RemoveForSessionsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RemoveForUserAsync(Guid userId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<PushTarget>> ReadForUsersAsync(IReadOnlyCollection<Guid> userIds, DateTime now, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
