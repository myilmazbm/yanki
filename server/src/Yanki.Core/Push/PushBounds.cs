namespace Yanki.Core.Push;

/// <summary>
/// M5 (T15): the bounds of push that the wire does not know. Every bound a client or a browser sends, or a client is
/// announced (a device's name and version, a subscription's address and keys, the server's public key), is
/// <see cref="PushContract"/>'s and nowhere else (one place for a bound, the lead's decision at the end of wave 0); the
/// stores and the schema refer to those constants.
/// </summary>
public static class PushBounds
{
    /// <summary>The server's web push (VAPID) private key: the P-256 scalar. Never leaves the key ring and the inner node.</summary>
    public const int ServerPrivateKeyLength = 32;
}
