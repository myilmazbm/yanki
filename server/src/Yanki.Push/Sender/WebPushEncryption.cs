using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>
/// M5 (T15 c): Message Encryption for Web Push (RFC 8291) with the <c>aes128gcm</c> content coding (RFC 8188), one
/// record, made with the platform's cryptography (CNG through <see cref="ECDiffieHellman"/>, <see cref="HKDF"/>,
/// <see cref="AesGcm"/>). A new P-256 key pair and a new 16-byte salt for every message (RFC 8291 §3.1, §3.4). Checked
/// against the standard's own example (RFC 8291 §5 and Appendix A) by a unit test. Nothing here logs.
/// </summary>
internal static class WebPushEncryption
{
    /// <summary>The record size written in the header (RFC 8291 Appendix A uses 4096).</summary>
    public const int RecordSize = 4096;

    /// <summary>Bytes of the coding header: salt (16), rs (4), idlen (1), keyid (65).</summary>
    public const int HeaderBytes = 16 + 4 + 1 + PushContract.P256dhBytes;

    /// <summary>
    /// M5 (P24): the length every push's record is padded to before it is sealed: the plaintext, the delimiter
    /// <c>0x02</c> and zeros (RFC 8188 §2), so that a message, a missed call and a ring have one ciphertext length. The
    /// longest payload the protocol can express (all four fields, the longest kind) is 179 bytes; 256 leaves room.
    /// </summary>
    public const int PaddedRecordBytes = 256;

    /// <summary>The length of every push body: the header, the padded record and the tag (358 bytes).</summary>
    public const int PaddedBodyBytes = HeaderBytes + PaddedRecordBytes + TagBytes;

    private const int TagBytes = 16;

    private static readonly byte[] KeyInfoLabel = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> for the subscription whose public key is <paramref name="userAgentPublicKey"/>
    /// (65 bytes) and authentication secret is <paramref name="authSecret"/> (16 bytes), padded to
    /// <see cref="PaddedRecordBytes"/> (the body is always <see cref="PaddedBodyBytes"/> long).
    /// </summary>
    /// <exception cref="CryptographicException">The subscription's key is not a point of P-256.</exception>
    /// <exception cref="ArgumentException">The plaintext does not fit the padded record.</exception>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] userAgentPublicKey, byte[] authSecret)
    {
        using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return Encrypt(plaintext, userAgentPublicKey, authSecret, sender, salt, PaddedRecordBytes);
    }

    /// <summary>
    /// The same with the sender's key pair and the salt given (the standard's example fixes both), the record padded with
    /// zeros to <paramref name="recordBytes"/> (plaintext, delimiter and padding; 0 for no padding, as in the example).
    /// </summary>
    internal static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] userAgentPublicKey, byte[] authSecret, ECDiffieHellman sender, byte[] salt, int recordBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(userAgentPublicKey);
        ArgumentNullException.ThrowIfNull(authSecret);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(salt);
        if (userAgentPublicKey.Length != PushContract.P256dhBytes || userAgentPublicKey[0] != 0x04)
        {
            throw new CryptographicException("The subscription's public key is not an uncompressed P-256 point.");
        }

        if (authSecret.Length != PushContract.AuthSecretBytes || salt.Length != 16)
        {
            throw new CryptographicException("The authentication secret or the salt has the wrong length.");
        }

        // A single record must hold the plaintext, the delimiter and the tag (RFC 8291 §4).
        if (plaintext.Length + 1 + TagBytes > RecordSize || (recordBytes > 0 && plaintext.Length + 1 > recordBytes) || recordBytes + TagBytes > RecordSize)
        {
            throw new ArgumentException("The payload does not fit one record.", nameof(plaintext));
        }

        byte[] senderPublicKey = UncompressedPoint(sender.ExportParameters(includePrivateParameters: false));
        byte[] ecdhSecret;
        using (ECDiffieHellman receiver = ImportPublicKey(userAgentPublicKey))
        {
            ecdhSecret = sender.DeriveRawSecretAgreement(receiver.PublicKey);
        }

        // key_info = "WebPush: info" || 0x00 || ua_public || as_public; IKM = HKDF(auth_secret, ecdh_secret, key_info, 32).
        byte[] keyInfo = [.. KeyInfoLabel, .. userAgentPublicKey, .. senderPublicKey];
        byte[] ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret, keyInfo);
        byte[] cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, CekInfo);
        byte[] nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, NonceInfo);
        CryptographicOperations.ZeroMemory(ecdhSecret);
        CryptographicOperations.ZeroMemory(ikm);

        int recordLength = Math.Max(plaintext.Length + 1, recordBytes);
        byte[] output = new byte[HeaderBytes + recordLength + TagBytes];
        salt.CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(16, 4), RecordSize);
        output[20] = PushContract.P256dhBytes;
        senderPublicKey.CopyTo(output, 21);

        // The record: plaintext || 0x02 (the last record's delimiter) || zeros (the padding), sealed with AES-128-GCM.
        byte[] record = new byte[recordLength];
        plaintext.CopyTo(record);
        record[plaintext.Length] = 0x02;
        using (var aes = new AesGcm(cek, TagBytes))
        {
            aes.Encrypt(
                nonce,
                record,
                output.AsSpan(HeaderBytes, record.Length),
                output.AsSpan(HeaderBytes + record.Length, TagBytes));
        }

        CryptographicOperations.ZeroMemory(cek);
        return output;
    }

    /// <summary>
    /// The user agent's side (RFC 8291 §3.4), for tests and the fake push service's checks only: decrypts
    /// <paramref name="body"/> with the subscription's private key and authentication secret; null when it does not open.
    /// </summary>
    internal static byte[]? Decrypt(byte[] body, ECDiffieHellman receiver, byte[] authSecret)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(receiver);
        if (body.Length < HeaderBytes + 1 + TagBytes || body[20] != PushContract.P256dhBytes)
        {
            return null;
        }

        byte[] salt = body[..16];
        byte[] senderPublicKey = body[21..HeaderBytes];
        byte[] receiverPublicKey = UncompressedPoint(receiver.ExportParameters(includePrivateParameters: false));
        byte[] ecdhSecret;
        using (ECDiffieHellman sender = ImportPublicKey(senderPublicKey))
        {
            ecdhSecret = receiver.DeriveRawSecretAgreement(sender.PublicKey);
        }

        byte[] keyInfo = [.. KeyInfoLabel, .. receiverPublicKey, .. senderPublicKey];
        byte[] ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret, keyInfo);
        byte[] cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, CekInfo);
        byte[] nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, NonceInfo);
        int length = body.Length - HeaderBytes - TagBytes;
        byte[] record = new byte[length];
        try
        {
            using var aes = new AesGcm(cek, TagBytes);
            aes.Decrypt(nonce, body.AsSpan(HeaderBytes, length), body.AsSpan(HeaderBytes + length, TagBytes), record);
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }

        int end = Array.LastIndexOf(record, (byte)0x02);
        return end < 0 || record.AsSpan(end + 1).ContainsAnyExcept((byte)0) ? null : record[..end];
    }

    /// <summary>A public key of P-256 from its uncompressed form (0x04 || X || Y).</summary>
    /// <exception cref="CryptographicException">Not a point of the curve.</exception>
    internal static ECDiffieHellman ImportPublicKey(byte[] uncompressed)
    {
        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = uncompressed[1..33], Y = uncompressed[33..65] },
        };
        return ECDiffieHellman.Create(parameters);
    }

    /// <summary>0x04 || X || Y, each coordinate 32 bytes.</summary>
    internal static byte[] UncompressedPoint(ECParameters parameters) =>
        [0x04, .. LeftPad(parameters.Q.X!), .. LeftPad(parameters.Q.Y!)];

    /// <summary>A P-256 scalar or coordinate as exactly 32 bytes.</summary>
    internal static byte[] LeftPad(byte[] value)
    {
        if (value.Length == 32)
        {
            return value;
        }

        byte[] padded = new byte[32];
        value.AsSpan(Math.Max(0, value.Length - 32)).CopyTo(padded.AsSpan(Math.Max(0, 32 - value.Length)));
        return padded;
    }
}
