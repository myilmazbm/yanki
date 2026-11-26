using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The opaque session token: 32 bytes from <see cref="RandomNumberGenerator"/>, unpadded base64url
/// (43 characters). Only the SHA-256 of its text is stored (<c>sessions.token_hash</c>, standard
/// base64, the same scheme as the sign-in hand-over code).
/// </summary>
internal static class SessionToken
{
    /// <summary>Random bytes behind every token.</summary>
    public const int ByteLength = 32;

    /// <summary>Length of the encoded token.</summary>
    public const int EncodedLength = 43;

    /// <summary>A new token. The caller hands it to the client and keeps nothing but its hash.</summary>
    public static string Create() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(ByteLength));

    /// <summary>
    /// Hashes <paramref name="token"/> when it has the exact shape this issuer produces: 43
    /// base64url characters whose last one carries no stray bits. Anything else cannot be a valid
    /// token and is refused without a lookup.
    /// </summary>
    public static bool TryHash(string? token, out TokenHash hash)
    {
        hash = default;
        if (token is null || token.Length != EncodedLength)
        {
            return false;
        }

        Span<byte> ascii = stackalloc byte[EncodedLength];
        for (int i = 0; i < EncodedLength; i++)
        {
            char c = token[i];
            if (!IsBase64UrlChar(c))
            {
                return false;
            }

            ascii[i] = (byte)c;
        }

        // 43 characters carry 258 bits; the last character's two low bits must be zero, otherwise a
        // second spelling of the same 32 bytes would exist.
        if ((SixBitValue(token[EncodedLength - 1]) & 0b11) != 0)
        {
            return false;
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(ascii, digest);
        hash = new TokenHash(
            BinaryPrimitives.ReadUInt64LittleEndian(digest),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(digest[24..]));
        return true;
    }

    private static bool IsBase64UrlChar(char c) =>
        c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_';

    private static int SixBitValue(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52,
        '-' => 62,
        _ => 63,
    };
}

/// <summary>SHA-256 of a session token, as a cache key that costs no allocation.</summary>
internal readonly record struct TokenHash(ulong A, ulong B, ulong C, ulong D)
{
    /// <summary>The form stored in <c>sessions.token_hash</c>: standard base64 of the 32 digest bytes.</summary>
    public string ToStoredForm()
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(digest, A);
        BinaryPrimitives.WriteUInt64LittleEndian(digest[8..], B);
        BinaryPrimitives.WriteUInt64LittleEndian(digest[16..], C);
        BinaryPrimitives.WriteUInt64LittleEndian(digest[24..], D);
        return Convert.ToBase64String(digest);
    }

    /// <summary>Never prints the digest: it identifies a live session.</summary>
    public override string ToString() => "TokenHash { <redacted> }";
}
