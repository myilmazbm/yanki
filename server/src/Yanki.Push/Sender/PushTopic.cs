using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>
/// M5 (P24; docs/protocol.md "Cihazlar ve web push", "Yük"): the <c>Topic</c> header (RFC 8030 §5.4) of a push, a keyed
/// digest that differs for every subscription, so that the push service, which sees the topics of every device, cannot
/// tell from them which devices share a conversation or a call. Pending pushes of one conversation (or one ring) on one
/// subscription still replace each other; nothing matches across subscriptions, across conversations or across keys.
/// </summary>
/// <remarks>
/// <para>The construction, exactly (M6's phones and the relay's closed header set rest on it):
/// <c>topicKey = HKDF-SHA-256(IKM = the server's 32-byte VAPID private key, salt = empty, info = "yanki/web-push/topic/v1", L = 32)</c>;
/// <c>topic = base64url(HMAC-SHA-256(topicKey, UTF-8(endpoint) || 0x00 || id))[0..32]</c>, where <c>endpoint</c> is the
/// subscription's push resource URL as stored, and <c>id</c> the 16 bytes of the conversation's id (a message, a missed
/// call) or the call's id (a ring) in RFC 9562 network order. 32 characters of the URL-safe alphabet: 192 bits.</para>
/// <para>The key changes with the server's push key (a new key invalidates every subscription anyway), and no new secret
/// is stored. Nothing here logs.</para>
/// </remarks>
internal static class PushTopic
{
    /// <summary>Characters of a topic (RFC 8030 §5.4 allows at most 32).</summary>
    public const int Length = 32;

    private static readonly byte[] Info = Encoding.ASCII.GetBytes("yanki/web-push/topic/v1");

    /// <summary>The topic key of <paramref name="pair"/>.</summary>
    public static byte[] DeriveKey(WebPushKeyPair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, pair.PrivateKey, 32, salt: [], info: Info);
    }

    /// <summary>The topic of <paramref name="id"/> (a conversation's or a call's) on the subscription <paramref name="endpoint"/>.</summary>
    public static string Of(byte[] topicKey, string endpoint, Guid id)
    {
        ArgumentNullException.ThrowIfNull(topicKey);
        ArgumentNullException.ThrowIfNull(endpoint);
        int endpointBytes = Encoding.UTF8.GetByteCount(endpoint);
        byte[] input = new byte[endpointBytes + 1 + 16];
        Encoding.UTF8.GetBytes(endpoint, input);
        input[endpointBytes] = 0x00;
        if (!id.TryWriteBytes(input.AsSpan(endpointBytes + 1), bigEndian: true, out _))
        {
            throw new InvalidOperationException("A UUID did not fit 16 bytes.");
        }

        byte[] mac = HMACSHA256.HashData(topicKey, input);
        return Base64Url.EncodeToString(mac)[..Length];
    }
}
