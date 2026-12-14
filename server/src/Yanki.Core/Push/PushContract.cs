using System.Buffers.Text;

namespace Yanki.Core.Push;

/// <summary>
/// M5 (docs/protocol.md "Cihazlar ve web push (T15)", "Push kuralı (T15 a)", "Aktarıcı (T15 c)"; docs/m5-plan.md T15,
/// K4): the constants of the device and push contract and the pure checks of what a client or a browser sends, one home
/// for the registration routes and the rule (m5-push-core), the relay (m5-push-relay), the store (m5-schema) and their
/// tests. Names and bounds follow the shared vocabulary of wave 0. Pure; no I/O. Nothing here is logged by its callers:
/// a subscription's address and keys are personal data (docs/m5-plan.md §5).
/// </summary>
public static class PushContract
{
    /// <summary>Most characters of a device's name (a user-given label of the installation).</summary>
    public const int MaxDeviceNameLength = 100;

    /// <summary>Most characters of the application's version a device reports.</summary>
    public const int MaxAppVersionLength = 32;

    /// <summary>Most characters of a web push subscription's address: ASCII, https, port 443.</summary>
    public const int MaxEndpointLength = 2048;

    /// <summary>Bytes of a subscription's public key (<c>p256dh</c>): an uncompressed P-256 point (first byte 4).</summary>
    public const int P256dhBytes = 65;

    /// <summary>Bytes of a subscription's authentication secret (<c>auth</c>).</summary>
    public const int AuthSecretBytes = 16;

    /// <summary>Bytes of the server's VAPID public key (an uncompressed P-256 point), announced base64url in <c>Welcome.limits</c>.</summary>
    public const int VapidPublicKeyBytes = 65;

    /// <summary>
    /// How long a push to a person's devices without an open connection waits while another device of that person has one
    /// (T15 a); a message read in that time is not pushed.
    /// </summary>
    public static readonly TimeSpan OtherDeviceDelay = TimeSpan.FromSeconds(10);

    /// <summary>Most bytes of a push request's body (the encrypted payload) the relay forwards.</summary>
    public const int MaxBodyBytes = 4096;

    /// <summary>Most milliseconds a relay call may wait for the push service (<c>PushSendRequest.deadline_ms</c>).</summary>
    public const int MaxRelayDeadlineMs = 30_000;

    /// <summary>Most characters of one relayed header value.</summary>
    public const int MaxRelayHeaderValueLength = 4096;

    /// <summary>Most UTF-16 units of the message text <c>POST /api/v1/push/notification</c> answers (cut, never split inside a pair).</summary>
    public const int MaxNotificationTextLength = 200;

    /// <summary>The payload kind of a new message (T15 a).</summary>
    public const string KindMessage = "message";

    /// <summary>
    /// The payload kind of a missed call: the person's own participant row ended missed (rung, neither answered nor
    /// declined). Carries the call's id; never sent to a person who declined, answered or was not rung.
    /// </summary>
    public const string KindMissedCall = "missed_call";

    /// <summary>The payload kind of a call that rings the person.</summary>
    public const string KindIncomingCall = "incoming_call";

    /// <summary>
    /// Whether <paramref name="endpoint"/> is a subscription address the server stores: at most
    /// <see cref="MaxEndpointLength"/> ASCII characters, an absolute <c>https</c> URL on port 443 (written or implied),
    /// with a host, without user info and without a fragment. The allow-list is checked apart
    /// (<see cref="HostMatches"/>).
    /// </summary>
    public static bool IsEndpoint([NotNullWhen(true)] string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint) || endpoint.Length > MaxEndpointLength)
        {
            return false;
        }

        foreach (char c in endpoint)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.Port == 443
            && uri.HostNameType == UriHostNameType.Dns
            && uri.UserInfo.Length == 0
            && uri.Fragment.Length == 0;
    }

    /// <summary>
    /// Whether <paramref name="host"/> matches the allow-list entry <paramref name="suffix"/> on whole labels: equal to it,
    /// or ending with <c>"." + suffix</c> (ASCII, case-insensitive). <c>notify.windows.com</c> matches
    /// <c>db5.notify.windows.com</c>, never <c>evilnotify.windows.com</c>.
    /// </summary>
    public static bool HostMatches(string host, string suffix)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(suffix);
        if (suffix.Length == 0 || host.Length < suffix.Length)
        {
            return false;
        }

        if (host.Length == suffix.Length)
        {
            return string.Equals(host, suffix, StringComparison.OrdinalIgnoreCase);
        }

        return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host[host.Length - suffix.Length - 1] == '.';
    }

    /// <summary>Decodes a subscription's <c>p256dh</c> (base64url, padding optional): <see cref="P256dhBytes"/> bytes, the first 4.</summary>
    public static bool TryDecodeP256dh(string? text, out byte[] key) =>
        TryDecode(text, P256dhBytes, out key) && key[0] == 4;

    /// <summary>Decodes a subscription's <c>auth</c> (base64url, padding optional): <see cref="AuthSecretBytes"/> bytes.</summary>
    public static bool TryDecodeAuthSecret(string? text, out byte[] secret) => TryDecode(text, AuthSecretBytes, out secret);

    private static bool TryDecode(string? text, int length, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(text) || text.Length > ((length + 2) / 3 * 4))
        {
            return false;
        }

        string unpadded = text.TrimEnd('=');
        byte[] buffer = new byte[length + 3];
        if (Base64Url.DecodeFromChars(unpadded, buffer, out int consumed, out int written) != System.Buffers.OperationStatus.Done
            || consumed != unpadded.Length
            || written != length)
        {
            return false;
        }

        bytes = buffer[..length];
        return true;
    }
}
