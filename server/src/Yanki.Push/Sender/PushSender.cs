using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>One push to one subscription, as the rule decided it.</summary>
/// <param name="Target">The subscription.</param>
/// <param name="Payload">What it says.</param>
/// <param name="Origin">When the thing it tells of happened (the message's write, the call's transition): the delay's start.</param>
/// <param name="Expires">After this the push is worthless: a ringing call's deadline; a day for the rest.</param>
public sealed record PushWork(PushTarget Target, WebPushPayload Payload, DateTimeOffset Origin, DateTimeOffset Expires)
{
    /// <summary>Attempts made so far (0 before the first).</summary>
    public int Attempt { get; init; }

    /// <summary>The kind only.</summary>
    public override string ToString() => $"PushWork {{ Kind = {Payload.Kind}, Attempt = {Attempt} }}";
}

/// <summary>
/// M5 (T15 a, c): turns a <see cref="PushWork"/> into the web push request (the payload encrypted for the subscription,
/// RFC 8291, padded to one length for every kind; the <c>Authorization</c> signed with the server's key, RFC 8292, whose
/// contact is <c>Yanki:Push:Subject</c>; TTL and urgency per kind; a topic keyed per subscription, P24) and hands
/// it to the one transport the settings name. What the push service answers decides what follows: 2xx is done; 404 and
/// 410 remove the subscription; 429 and 5xx are retried later, at most <see cref="MaxAttempts"/> attempts in all and never
/// past the push's expiry; anything else is counted and dropped. An incoming call is sent only while the person's row
/// still rings, read again before every attempt. A read of the server's key that fails for a passing reason (SQL Server
/// away) is retried the same way, and no failure of one push ends a worker. Runs on the api node that owns the rule, off the send
/// path: the rule queues, <see cref="RunAsync"/>'s workers send. Nothing of a subscription reaches a log, a tag or an
/// error text.
/// </summary>
internal sealed class PushSender : Rule.IPushQueue
{
    /// <summary>Attempts per push, the first included.</summary>
    public const int MaxAttempts = 3;

    /// <summary>The TTL of a message and a missed call (RFC 8030 §5.2), seconds: a day (docs/protocol.md "Yük").</summary>
    public const int DefaultTtlSeconds = 86_400;

    /// <summary>How long one attempt may wait for the push service (within the relay's bound).</summary>
    public static readonly TimeSpan AttemptDeadline = TimeSpan.FromSeconds(10);

    /// <summary>Pushes waiting to be sent at most; beyond it a push is dropped and counted.</summary>
    public const int QueueCapacity = 10_000;

    private static readonly TimeSpan TokenRenewal = TimeSpan.FromHours(1);
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private readonly PushTransportResolver _transports;
    private readonly IWebPushKeyStore _keys;
    private readonly IPushSubscriptionStore _subscriptions;
    private readonly Rule.IPushRuleSource _rows;
    private readonly PushMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<PushSender> _logger;
    private readonly PushHostAllowList _allowList;
    private readonly int _ringSeconds;
    private readonly Channel<PushWork> _queue = Channel.CreateBounded<PushWork>(new BoundedChannelOptions(QueueCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleWriter = false,
        SingleReader = false,
    });

    private readonly Lock _retryGate = new();
    private readonly PriorityQueue<PushWork, DateTimeOffset> _retries = new();
    private readonly ConcurrentDictionary<string, CachedToken> _tokens = new(StringComparer.Ordinal);
    private TopicKey? _topicKey;
    private long _overflow;
    private long _lastOverflowLog;
    private long _lastNotOperableLog;
    private long _lastFailedLog;

    /// <summary>Creates the sender.</summary>
    public PushSender(
        PushTransportResolver transports,
        IWebPushKeyStore keys,
        IPushSubscriptionStore subscriptions,
        Rule.IPushRuleSource rows,
        IOptions<PushOptions> push,
        IOptions<MediaOptions> media,
        PushMetrics metrics,
        TimeProvider time,
        ILogger<PushSender> logger)
    {
        ArgumentNullException.ThrowIfNull(push);
        ArgumentNullException.ThrowIfNull(media);
        _allowList = new PushHostAllowList(push.Value.AllowedHosts ?? []);
        _ringSeconds = media.Value.RingSeconds;
        _transports = transports;
        _keys = keys;
        _subscriptions = subscriptions;
        _rows = rows;
        _metrics = metrics;
        _time = time;
        _logger = logger;
    }

    /// <summary>Pushes waiting in the queue (diagnostic).</summary>
    public int Pending => _queue.Reader.Count;

    /// <summary>Queues <paramref name="work"/>; false (and counted) when the queue is full.</summary>
    public bool Queue(PushWork work)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_queue.Writer.TryWrite(work))
        {
            return true;
        }

        _metrics.Attempt(work.Payload.Kind, PushMetrics.Outcomes.Overflow);
        long dropped = Interlocked.Increment(ref _overflow);
        if (Throttle(ref _lastOverflowLog))
        {
            PushLog.Overflow(_logger, "send", dropped);
            Interlocked.Exchange(ref _overflow, 0);
        }

        return false;
    }

    /// <summary>Moves every retry that is due into the queue.</summary>
    public void PumpRetries()
    {
        DateTimeOffset now = _time.GetUtcNow();
        while (true)
        {
            PushWork work;
            lock (_retryGate)
            {
                if (!_retries.TryPeek(out work!, out DateTimeOffset due) || due > now)
                {
                    return;
                }

                _retries.Dequeue();
            }

            Queue(work);
        }
    }

    /// <summary>Retries waiting for their time (diagnostic, tests).</summary>
    public int RetriesWaiting
    {
        get
        {
            lock (_retryGate)
            {
                return _retries.Count;
            }
        }
    }

    /// <summary>Runs <paramref name="workers"/> senders until <paramref name="cancellationToken"/> fires.</summary>
    public Task RunAsync(int workers, CancellationToken cancellationToken)
    {
        var tasks = new Task[Math.Max(1, workers)];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = ConsumeAsync(cancellationToken);
        }

        return Task.WhenAll(tasks);
    }

    /// <summary>One worker: ends only when <paramref name="cancellationToken"/> fires, whatever a push does.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Nothing restarts a worker, and the node keeps the rule's claim: a push that fails is counted, logged and dropped.")]
    private async Task ConsumeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (PushWork work in _queue.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await SendAsync(work, cancellationToken);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Failed(work.Payload.Kind, ex);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The node stops: what is queued is dropped (a push is best effort; the client's own read is the truth).
        }
    }

    /// <summary>Sends one push now (one attempt) and acts on the answer.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "One push failing must never stop the sender; the failure is counted without its message.")]
    public async Task SendAsync(PushWork work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        PushPayloadKind kind = work.Payload.Kind;
        DateTimeOffset now = _time.GetUtcNow();
        if (work.Expires <= now)
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.Expired);
            return;
        }

        IPushTransport? transport = _transports.Resolve();
        if (transport is null)
        {
            NotOperable(kind, "no transport (the relay's client is not available and Yanki:Push:DirectSend is off)");
            return;
        }

        // P23: the VAPID contact is the organisation's setting, never the server's own address; without it nothing is sent.
        if (_transports.Subject is not { } subject)
        {
            NotOperable(kind, "no contact for the push services (Yanki:Push:Subject)");
            return;
        }

        WebPushKeyPair? pair;
        try
        {
            pair = await _keys.GetAsync(cancellationToken);
        }
        catch (Exception ex) when (IsUnusableKey(ex))
        {
            NotOperable(kind, "the web push key cannot be read on this node");
            return;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // SQL Server is away for a moment: the push waits and is tried again. The wait and the attempts bound the
            // reads, and the owner of the rule releases no retry while its own passes fail (PushRuleWorker).
            LogNotOperable("the web push key could not be read for now; the push is tried again later");
            RetryLater(work, retryAfter: null, statusCode: 0);
            return;
        }

        if (pair is null)
        {
            NotOperable(kind, "no web push key (yanki push key generate)");
            return;
        }

        if (!Uri.TryCreate(work.Target.Endpoint, UriKind.Absolute, out Uri? target))
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.BadSubscription);
            return;
        }

        // The allow-list before anything leaves the node, whatever the transport (and again at the relay).
        if (_allowList.Check(target) is var refusal and not PushRefusal.None)
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.Refused);
            PushLog.Dropped(_logger, WebPushPayload.KindName(kind), RefusalName(refusal), 0);
            return;
        }

        // docs/protocol.md "Push kuralı", rule 3: a ring is not pushed if the person's row no longer rings when it is sent
        // (answered on another device, declined, cancelled). Asked before every attempt, the first and each retry.
        if (kind == PushPayloadKind.IncomingCall && !await StillRingingAsync(work, cancellationToken))
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.NotRinging);
            return;
        }

        byte[] body;
        try
        {
            body = WebPushEncryption.Encrypt(work.Payload.ToUtf8Json(), work.Target.P256dh, work.Target.Auth);
        }
        catch (CryptographicException)
        {
            // The browser's key is not a point of the curve: this subscription can never be sent to.
            _metrics.Attempt(kind, PushMetrics.Outcomes.BadSubscription);
            await RemoveAsync(work.Target.Endpoint, cancellationToken);
            return;
        }

        string topic = PushTopic.Of(TopicKeyOf(pair), work.Target.Endpoint, work.Payload.TopicId);
        PushRequest request = new(target, Headers(work, topic, Authorization(pair, target, now, subject), _ringSeconds), body, now + AttemptDeadline);
        _metrics.Delay(kind, Math.Max(0, (now - work.Origin).TotalMilliseconds));

        PushDelivery delivery;
        try
        {
            delivery = await transport.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            delivery = PushDelivery.Refused(PushRefusal.Unreachable);
        }

        await HandleAsync(work, delivery, cancellationToken);
    }

    private async Task HandleAsync(PushWork work, PushDelivery delivery, CancellationToken cancellationToken)
    {
        PushPayloadKind kind = work.Payload.Kind;
        if (delivery.Accepted)
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.Accepted);
            return;
        }

        if (delivery.SubscriptionGone)
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.Gone);
            PushLog.Gone(_logger);
            await RemoveAsync(work.Target.Endpoint, cancellationToken);
            return;
        }

        if (delivery.Refusal == PushRefusal.None && delivery.StatusCode is 429 or >= 500)
        {
            RetryLater(work, delivery.RetryAfter, delivery.StatusCode);
            return;
        }

        string outcome = delivery.Refusal == PushRefusal.None ? PushMetrics.Outcomes.Rejected : PushMetrics.Outcomes.Refused;
        _metrics.Attempt(kind, outcome);
        PushLog.Dropped(_logger, WebPushPayload.KindName(kind), delivery.Refusal == PushRefusal.None ? outcome : RefusalName(delivery.Refusal), delivery.StatusCode);
    }

    /// <summary>Puts <paramref name="work"/> aside for its next attempt; dropped (and counted) after the last one or past its expiry.</summary>
    private void RetryLater(PushWork work, TimeSpan? retryAfter, int statusCode)
    {
        PushPayloadKind kind = work.Payload.Kind;
        int attempts = work.Attempt + 1;
        DateTimeOffset due = _time.GetUtcNow() + RetryDelay(attempts, retryAfter);
        if (attempts >= MaxAttempts || due >= work.Expires)
        {
            _metrics.Attempt(kind, PushMetrics.Outcomes.RetryExhausted);
            PushLog.Dropped(_logger, WebPushPayload.KindName(kind), PushMetrics.Outcomes.RetryExhausted, statusCode);
            return;
        }

        _metrics.Attempt(kind, PushMetrics.Outcomes.Retry);
        lock (_retryGate)
        {
            _retries.Enqueue(work with { Attempt = attempts }, due);
        }
    }

    /// <summary>
    /// Whether a failed key read says that this node cannot use the key (configuration, a damaged or foreign value), which
    /// no retry helps. Not so when SQL Server is behind it: an error of the database anywhere in the chain (the key ring
    /// is read from SQL too), or SqlClient's own <see cref="InvalidOperationException"/> when no pooled connection was free.
    /// </summary>
    private static bool IsUnusableKey(Exception exception)
    {
        if (exception is not (InvalidOperationException or CryptographicException or FormatException))
        {
            return false;
        }

        for (Exception? e = exception; e is not null; e = e.InnerException)
        {
            if (e is DbException or InvalidOperationException { Source: "Microsoft.Data.SqlClient" })
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The wait before a retry: the service's <c>Retry-After</c>, or 2 s then 4 s; between 1 s and a minute.</summary>
    internal static TimeSpan RetryDelay(int attempts, TimeSpan? retryAfter)
    {
        TimeSpan wait = retryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempts));
        return wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : wait;
    }

    /// <summary>
    /// The headers of a push (docs/protocol.md "Yük"): TTL and urgency by kind, the subscription's topic (<see cref="PushTopic"/>).
    /// An incoming call's TTL is the configured ring length (<paramref name="ringSeconds"/>, <c>Yanki:Media:RingSeconds</c>),
    /// the same for every ring and every callee (P33 a): the ring's remaining seconds were nearly the same small number on
    /// every callee's request at one moment and linked them for the push service. Nothing is sent past the ring's end: the
    /// row is read before every attempt and an expired push is not sent.
    /// </summary>
    internal static List<PushHeaderValue> Headers(PushWork work, string topic, string authorization, int ringSeconds)
    {
        bool ringing = work.Payload.Kind == PushPayloadKind.IncomingCall;
        int ttl = ringing ? Math.Clamp(ringSeconds, 0, DefaultTtlSeconds) : DefaultTtlSeconds;
        return
        [
            new(PushHeader.Ttl, ttl.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(PushHeader.Urgency, ringing ? "high" : "normal"),
            new(PushHeader.Topic, topic),
            new(PushHeader.ContentEncoding, "aes128gcm"),
            new(PushHeader.ContentType, "application/octet-stream"),
            new(PushHeader.Authorization, authorization),
        ];
    }

    private string Authorization(WebPushKeyPair pair, Uri target, DateTimeOffset now, string subject)
    {
        string audience = VapidToken.AudienceOf(target);
        if (_tokens.TryGetValue(audience, out CachedToken? cached) && cached.RenewAfter > now
            && cached.PublicKey.AsSpan().SequenceEqual(pair.PublicKey) && cached.Subject == subject)
        {
            return cached.Value;
        }

        string value = VapidToken.CreateAuthorization(pair, audience, now + VapidToken.Lifetime, subject);
        _tokens[audience] = new CachedToken(value, now + TokenRenewal, pair.PublicKey, subject);
        return value;
    }

    /// <summary>The topic key of the current pair, derived once per key (a new key gives a new one).</summary>
    private byte[] TopicKeyOf(WebPushKeyPair pair)
    {
        TopicKey? current = Volatile.Read(ref _topicKey);
        if (current is not null && current.PublicKey.AsSpan().SequenceEqual(pair.PublicKey))
        {
            return current.Key;
        }

        current = new TopicKey(pair.PublicKey, PushTopic.DeriveKey(pair));
        Volatile.Write(ref _topicKey, current);
        return current.Key;
    }

    /// <summary>
    /// Whether the ring's row still rings. A failed read sends the push (the rule saw the row ringing moments ago and the
    /// push lives no longer than the ring; the service worker asks the server what to show in any case).
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed state read must not stop the sender; the push then goes as the rule decided it.")]
    private async Task<bool> StillRingingAsync(PushWork work, CancellationToken cancellationToken)
    {
        if (work.Payload.CallId is not { } callId)
        {
            return false;
        }

        try
        {
            return await _rows.IsRingingAsync(callId, work.Target.UserId, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed removal is retried by the next gone answer; it must not stop the sender.")]
    private async Task RemoveAsync(string endpoint, CancellationToken cancellationToken)
    {
        try
        {
            await _subscriptions.RemoveGoneAsync(endpoint, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The next push to it answers gone again.
        }
    }

    private void NotOperable(PushPayloadKind kind, string reason)
    {
        _metrics.Attempt(kind, PushMetrics.Outcomes.NotOperable);
        LogNotOperable(reason);
    }

    private void LogNotOperable(string reason)
    {
        if (Throttle(ref _lastNotOperableLog))
        {
            PushLog.NotOperable(_logger, reason);
        }
    }

    /// <summary>A push that failed in a way nothing above expects: counted as one this node could not send, and dropped.</summary>
    private void Failed(PushPayloadKind kind, Exception exception)
    {
        _metrics.Attempt(kind, PushMetrics.Outcomes.NotOperable);
        if (Throttle(ref _lastFailedLog))
        {
            PushLog.SendFailed(_logger, WebPushPayload.KindName(kind), exception);
        }
    }

    private bool Throttle(ref long last)
    {
        long now = _time.GetTimestamp();
        long previous = Interlocked.Read(ref last);
        if (previous != 0 && _time.GetElapsedTime(previous, now) < LogInterval)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref last, now, previous) == previous;
    }

    private static string RefusalName(PushRefusal refusal) => refusal switch
    {
        PushRefusal.NotAllowed => "not_allowed",
        PushRefusal.NotHttps443 => "not_https_443",
        PushRefusal.Redirect => "redirect",
        PushRefusal.Deadline => "deadline",
        PushRefusal.Unreachable => "unreachable",
        PushRefusal.RelayUnreachable => "relay_unreachable",
        _ => "other",
    };

    private sealed record CachedToken(string Value, DateTimeOffset RenewAfter, byte[] PublicKey, string Subject);

    private sealed record TopicKey(byte[] PublicKey, byte[] Key);
}
