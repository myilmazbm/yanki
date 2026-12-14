namespace Yanki.Core.Push;

/// <summary>
/// M5 (m5-schema): the bounds of devices, web push subscriptions and the web push key from the shared vocabulary (T15).
/// The wire's own constants are <c>PushContract</c>'s (m5-contracts); where both name a bound they are the same number.
/// </summary>
public static class PushBounds
{
    /// <summary>A device's name, in UTF-16 units (the <c>devices.name</c> column is wider: 128).</summary>
    public const int DeviceNameMaxLength = 100;

    /// <summary>The application's version a device reports (the <c>devices.app_version</c> column is wider: 64).</summary>
    public const int AppVersionMaxLength = 32;

    /// <summary>A web push endpoint: an <c>https</c> URL of at most this many ASCII characters.</summary>
    public const int EndpointMaxLength = 2_048;

    /// <summary>The browser's public key (<c>p256dh</c>): an uncompressed P-256 point.</summary>
    public const int P256dhLength = 65;

    /// <summary>The subscription's authentication secret (<c>auth</c>).</summary>
    public const int AuthLength = 16;

    /// <summary>The server's web push (VAPID) public key: an uncompressed P-256 point, announced in base64url.</summary>
    public const int ServerPublicKeyLength = 65;

    /// <summary>The server's web push (VAPID) private key: the P-256 scalar.</summary>
    public const int ServerPrivateKeyLength = 32;

    /// <summary>
    /// True when <paramref name="endpoint"/> is acceptable as a web push endpoint: an absolute <c>https</c> URL of at
    /// most <see cref="EndpointMaxLength"/> printable ASCII characters, with a host and no user information. Whether
    /// its host is on the allow-list is <see cref="PushHostAllowList"/>'s question, asked by the sender and the relay.
    /// </summary>
    public static bool IsValidEndpoint([NotNullWhen(true)] string? endpoint)
    {
        if (string.IsNullOrEmpty(endpoint) || endpoint.Length > EndpointMaxLength)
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

        return Uri.TryCreate(endpoint, UriKind.Absolute, out Uri? uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host.Length > 0 &&
            uri.UserInfo.Length == 0;
    }
}
