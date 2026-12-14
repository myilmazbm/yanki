using System.Buffers.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Protocol.V1;
using Yanki.Realtime.Hub.Delivery;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// M5 (m5-calls, m5-integration; docs/protocol.md "Düzey 5 (T16)", "Sınırlar (M5)"): what a node announcing level 5 adds to
/// <c>Welcome.limits</c>: the ring length, the ring limit, the participant limit (<c>Yanki:Media</c>, or the contract's
/// defaults on a host without the settings), and the two announcements that are not limits, both from the node's one
/// <see cref="ICallWelcomeSource"/>: whether calls are available (the call module runs here and a media node is
/// configured) and the web push public key (only while push is operable here: on, with a way out, a contact and a key).
/// A host without the source (a test host that composes the realtime module alone) announces neither.
/// </summary>
/// <remarks>
/// The settings and the source's two fixed answers are read once. The public key is read from the source and kept for
/// <see cref="KeyLifetime"/>: a stale value is announced at once while one refresh runs; only the first handshake of the
/// process waits for the read. A failed refresh keeps announcing the last good key and is retried after
/// <see cref="RetryAfter"/>. A failed read before any good one caches nothing: the handshakes that waited for it announce no
/// key (open for the lead: such a client drops its browser subscription), the next handshake reads again. Nothing here is
/// logged but the failure (no key text).
/// </remarks>
internal sealed class CallAnnouncement
{
    /// <summary>How long a read key is announced before it is read again (the store's own cache is 60 s too).</summary>
    internal static readonly TimeSpan KeyLifetime = TimeSpan.FromSeconds(60);

    /// <summary>The pause after a failed key read.</summary>
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly Lazy<Fixed> _fixed;
    private readonly Lazy<ICallWelcomeSource?> _source;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private Task<string?>? _read;
    private string? _key;
    private bool _hasKey;
    private DateTimeOffset _keyDue;

    public CallAnnouncement(IServiceProvider services, TimeProvider time, ILogger logger)
    {
        _time = time;
        _logger = logger;
        _fixed = new Lazy<Fixed>(() => Read(services));
        _source = new Lazy<ICallWelcomeSource?>(services.GetService<ICallWelcomeSource>);
    }

    /// <summary>The values to announce; completes synchronously except before the first key read.</summary>
    public ValueTask<CallWelcome> GetAsync(CancellationToken cancellationToken)
    {
        Fixed values = _fixed.Value;
        if (!values.PushOperable)
        {
            return ValueTask.FromResult(values.Welcome(null));
        }

        Task<string?>? pending;
        lock (_gate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (_hasKey && now < _keyDue)
            {
                return ValueTask.FromResult(values.Welcome(_key));
            }

            _read ??= Task.Run(() => ReadKeyAsync(CancellationToken.None), CancellationToken.None);
            if (_hasKey)
            {
                // Stale: announced while the refresh runs.
                return ValueTask.FromResult(values.Welcome(_key));
            }

            pending = _read;
        }

        return WaitAsync(pending, values, cancellationToken);
    }

    /// <summary>Fills the M5 fields of <paramref name="limits"/>.</summary>
    public static void Fill(ServerLimits limits, CallWelcome calls)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(calls);
        limits.RingSeconds = calls.RingSeconds;
        limits.RingMaxMembers = calls.RingMaxMembers;
        limits.MaxCallParticipants = calls.MaxCallParticipants;

        // Not limits: false and empty are absent on the wire.
        limits.CallsEnabled = calls.CallsEnabled;
        if (calls.WebPushPublicKey is { } key)
        {
            limits.WebPushPublicKey = key;
        }
    }

    private static async ValueTask<CallWelcome> WaitAsync(Task<string?> read, Fixed values, CancellationToken cancellationToken) =>
        values.Welcome(await read.WaitAsync(cancellationToken));

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed read keeps the last good key; the next read after the pause tries again.")]
    private async Task<string?> ReadKeyAsync(CancellationToken cancellationToken)
    {
        string? key;
        try
        {
            byte[]? bytes = await _source.Value!.GetWebPushPublicKeyAsync(cancellationToken);
            key = bytes is { Length: > 0 } ? Base64Url.EncodeToString(bytes) : null;
        }
        catch (Exception ex)
        {
            CallHintLog.PushKeyReadFailed(_logger, ex);
            lock (_gate)
            {
                // A client that is not told the key drops its browser subscription ("Düzey 5 (T16)"): a failed refresh
                // keeps announcing the last good key and only tries again sooner. Before any good read there is no key to
                // keep: nothing is cached, so the next handshake reads again (one read at a time).
                _keyDue = _time.GetUtcNow() + RetryAfter;
                _read = null;
                return _hasKey ? _key : null;
            }
        }

        lock (_gate)
        {
            _key = key;
            _hasKey = true;
            _keyDue = _time.GetUtcNow() + KeyLifetime;
            _read = null;
        }

        return key;
    }

    private Fixed Read(IServiceProvider services)
    {
        MediaOptions media = services.GetService<IOptions<MediaOptions>>()?.Value ?? new MediaOptions();
        ICallWelcomeSource? source = _source.Value;
        return new Fixed(
            (uint)Math.Clamp(media.RingSeconds, CallContract.MinRingSeconds, CallContract.MaxRingSeconds),
            (uint)Math.Clamp(media.RingLimit, CallContract.MinRingMaxMembers, CallContract.MaxRingMaxMembers),
            (uint)Math.Clamp(media.ParticipantLimit, CallContract.MinMaxParticipants, CallContract.MaxMaxParticipants),
            source?.CallsAvailable == true,
            source?.WebPushOperable == true);
    }

    private sealed record Fixed(uint RingSeconds, uint RingMaxMembers, uint MaxCallParticipants, bool CallsEnabled, bool PushOperable)
    {
        public CallWelcome Welcome(string? key) => new(RingSeconds, RingMaxMembers, MaxCallParticipants, CallsEnabled, key);
    }
}

/// <summary>The M5 fields of one <c>Welcome</c>.</summary>
/// <param name="RingSeconds">The ring length.</param>
/// <param name="RingMaxMembers">The largest group that rings.</param>
/// <param name="MaxCallParticipants">The seats of a call.</param>
/// <param name="CallsEnabled">The call module runs on this node and at least one media node is configured.</param>
/// <param name="WebPushPublicKey">The VAPID public key (base64url) while push is operable on this node; null otherwise.</param>
internal sealed record CallWelcome(uint RingSeconds, uint RingMaxMembers, uint MaxCallParticipants, bool CallsEnabled, string? WebPushPublicKey);
