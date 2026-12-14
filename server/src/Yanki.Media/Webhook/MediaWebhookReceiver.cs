using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Media;
using Yanki.Media.LiveKit;
using Yanki.Media.Nodes;

namespace Yanki.Media.Webhook;

/// <summary>
/// T4, T5, T6 (docs/protocol.md "Medya webhook'u"): takes one webhook request of a media node, the way the laboratory
/// run recorded LiveKit 1.14.0 sends it (docs/livekit-windows-spike.md §1.9): the <c>Authorization</c> header is a
/// bare JWT (a <c>Bearer</c> prefix is accepted too) signed HS256 with the node's API secret, its issuer the node's API
/// key, its <c>sha256</c> claim the standard, padded Base64 of the SHA-256 of the raw body. The node is the one named in
/// the route; its key is the one <see cref="IMediaNodeKeyStore"/> holds for it, so a key name guessed or taken from
/// another node does not pass. The source address is not a condition.
/// </summary>
/// <remarks>
/// <para><b>Answers at once.</b> The signature and the digest are checked before the body is parsed; a verified event is
/// queued for <see cref="MediaWebhookDispatcher"/> and answered 200 (LiveKit gives an attempt ten seconds and retries).
/// An event id seen before on this node is answered 200 and dropped (LiveKit sends the same event again when an answer
/// is slow); a repeat that reaches another node changes nothing either, because every event is idempotent.</para>
/// <para><b>Never logged</b>: the body (it carries the room's TURN password and user ids), the header, the token, the
/// key. A refusal is one rate-gated line with the node and a reason (5303).</para>
/// </remarks>
public sealed class MediaWebhookReceiver
{
    /// <summary>The largest body taken: LiveKit's events are a few kilobytes.</summary>
    public const int MaxBodyBytes = 64 * 1024;

    /// <summary>How long an event id is remembered.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);

    private const int MaxRememberedIds = 20_000;
    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(1);

    private readonly MediaNodeRegistry _nodes;
    private readonly IMediaNodeKeyStore _keys;
    private readonly MediaWebhookDispatcher _dispatcher;
    private readonly LiveKitMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger<MediaWebhookReceiver> _logger;
    private readonly ConcurrentDictionary<string, long> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LogRateGate> _gates = new(StringComparer.Ordinal);

    /// <summary>Creates the receiver.</summary>
    public MediaWebhookReceiver(
        MediaNodeRegistry nodes,
        IMediaNodeKeyStore keys,
        MediaWebhookDispatcher dispatcher,
        LiveKitMetrics metrics,
        TimeProvider time,
        ILogger<MediaWebhookReceiver> logger)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _nodes = nodes;
        _keys = keys;
        _dispatcher = dispatcher;
        _metrics = metrics;
        _time = time;
        _logger = logger;
    }

    /// <summary>Checks and takes one request.</summary>
    /// <param name="node">The node named in the route.</param>
    /// <param name="authorization">The <c>Authorization</c> header's value, or null.</param>
    /// <param name="body">The raw body.</param>
    /// <param name="cancellationToken">The request's cancellation.</param>
    /// <returns>What to answer.</returns>
    public async Task<MediaWebhookVerdict> ReceiveAsync(string node, string? authorization, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (!_nodes.IsConfigured(node))
        {
            return Refuse("-", "unknown_node", MediaWebhookVerdict.UnknownNode);
        }

        string? token = TokenOf(authorization);
        if (token is null)
        {
            return Refuse(node, "token_missing", MediaWebhookVerdict.Unauthorized);
        }

        MediaNodeKey? key;
        try
        {
            key = await _keys.GetAsync(node, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException(null, ex, cancellationToken);
        }
        catch (Exception ex) when (ex is DbException or DataUnavailableException or InvalidOperationException or CryptographicException)
        {
            return Refuse(node, "key_unavailable", MediaWebhookVerdict.Unavailable);
        }

        if (key is null)
        {
            return Refuse(node, "key_unavailable", MediaWebhookVerdict.Unavailable);
        }

        LiveKitTokenCheck check = LiveKitTokens.Verify(token, key, _time.GetUtcNow(), out JsonDocument? claims);
        if (check != LiveKitTokenCheck.Valid)
        {
            return Refuse(node, check == LiveKitTokenCheck.Expired ? "token_expired" : "token_invalid", MediaWebhookVerdict.Unauthorized);
        }

        using (claims)
        {
            if (!DigestMatches(claims!.RootElement, body.Span))
            {
                return Refuse(node, "digest", MediaWebhookVerdict.Unauthorized);
            }
        }

        MediaWebhookEvent? received = MediaWebhookEvent.Parse(node, body.Span);
        if (received is null)
        {
            // Signed by the node but not readable as an event: answered 200 so it is not sent five times.
            _metrics.Refused("unreadable");
            return MediaWebhookVerdict.Taken;
        }

        _metrics.Event(received.MetricName);
        if (!received.Matters)
        {
            return MediaWebhookVerdict.Taken;
        }

        string seenKey = node + "\n" + received.Id;
        long now = _time.GetTimestamp();
        if (received.Id.Length > 0 && _seen.TryGetValue(seenKey, out long until) && until > now)
        {
            _metrics.Duplicate();
            return MediaWebhookVerdict.Taken;
        }

        if (!_dispatcher.TryEnqueue(received))
        {
            _metrics.Refused("queue_full");
            LogRateGate gate = _gates.GetOrAdd("queue", _ => new LogRateGate(LogInterval, _time));
            if (_logger.IsEnabled(LogLevel.Warning) && gate.TryEnter(out long suppressed))
            {
                LiveKitLog.WebhookQueueFull(_logger, node, suppressed);
            }

            return MediaWebhookVerdict.Unavailable;
        }

        if (received.Id.Length > 0)
        {
            Remember(seenKey, now);
        }

        return MediaWebhookVerdict.Taken;
    }

    private static string? TokenOf(string? authorization)
    {
        if (string.IsNullOrWhiteSpace(authorization))
        {
            return null;
        }

        string value = authorization.Trim();
        if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            value = value["Bearer ".Length..].Trim();
        }

        return value.Length == 0 ? null : value;
    }

    private static bool DigestMatches(JsonElement claims, ReadOnlySpan<byte> body)
    {
        if (!claims.TryGetProperty("sha256", out JsonElement digest) || digest.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(body, hash);
        byte[] expected = Encoding.ASCII.GetBytes(Convert.ToBase64String(hash));
        byte[] given = Encoding.UTF8.GetBytes(digest.GetString() ?? string.Empty);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    private void Remember(string seenKey, long now)
    {
        if (_seen.Count >= MaxRememberedIds)
        {
            foreach (KeyValuePair<string, long> entry in _seen)
            {
                if (entry.Value <= now)
                {
                    _seen.TryRemove(entry.Key, out _);
                }
            }

            if (_seen.Count >= MaxRememberedIds)
            {
                // A flood of distinct ids: forget them all (a repeat after this changes nothing anyway).
                _seen.Clear();
            }
        }

        _seen[seenKey] = now + (long)(RepeatWindow.TotalSeconds * _time.TimestampFrequency);
    }

    private MediaWebhookVerdict Refuse(string node, string reason, MediaWebhookVerdict verdict)
    {
        _metrics.Refused(reason);
        LogRateGate gate = _gates.GetOrAdd(node + "\n" + reason, _ => new LogRateGate(LogInterval, _time));
        if (_logger.IsEnabled(LogLevel.Warning) && gate.TryEnter(out long suppressed))
        {
            LiveKitLog.WebhookRefused(_logger, node, reason, (int)verdict, suppressed);
        }

        return verdict;
    }
}

/// <summary>What the webhook route answers (the value is the HTTP status).</summary>
public enum MediaWebhookVerdict
{
    /// <summary>Taken, a repeat, or an event that changes nothing here.</summary>
    Taken = 200,

    /// <summary>The token, its signature, its issuer, its time or the body's digest does not verify.</summary>
    Unauthorized = 401,

    /// <summary>The node in the route is not configured.</summary>
    UnknownNode = 404,

    /// <summary>The body is larger than <see cref="MediaWebhookReceiver.MaxBodyBytes"/>.</summary>
    TooLarge = 413,

    /// <summary>The node's key cannot be read here, or the queue is full: LiveKit retries.</summary>
    Unavailable = 503,
}
