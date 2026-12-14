using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yanki.Core.Media;

namespace Yanki.Media.Proxy;

/// <summary>
/// P9 (the lead's addition to T7): the envelope of a media token, checked before the proxy opens anything upstream. A
/// token passes when it is a compact JWT signed HS256 with the node's API secret, names the node's API key as its issuer
/// and is inside its time, with LiveKit's own sixty seconds of leeway; nothing else. What its grants mean is the media
/// node's decision, which it still takes for every request this lets through.
/// </summary>
/// <remarks>
/// Mirrors LiveKit 1.14.0's own check (<c>livekit/protocol</c> <c>auth/verifier.go</c> at the commit 1.14.0's
/// <c>go.mod</c> pins: HS256 only for a version 1 key, issuer equal to the API key, <c>exp</c> required, a leeway of one
/// minute for <c>exp</c> and <c>nbf</c>), so a token signed with the key the store holds is refused here only when the
/// node would refuse it too. The signature is compared in constant time and is checked before the claims are parsed:
/// an unsigned payload is never read as JSON. Nothing of the token, the key or the secret leaves this class; the result
/// is one value of a closed set.
/// <para><b>One key per node; open during a key change.</b> The check knows only the key
/// <see cref="IMediaNodeKeyStore"/> returns now, while LiveKit's key file may hold several. During a rotation (the store
/// first, LiveKit's file a minute later) a token signed with the previous key, including the refresh token LiveKit hands
/// a participant already in a call, is refused here with 401 although the node would accept it, and the library does
/// not retry a 401. Whether the store keeps the previous key for an overlap or the rotation is done with no call in
/// progress is not decided yet; until then a key change ends the signalling of calls in
/// progress at their next reconnect.</para>
/// </remarks>
internal static class MediaTokenEnvelope
{
    /// <summary>LiveKit's leeway for <c>exp</c> and <c>nbf</c> (<c>tokenLeeway</c> in the verifier).</summary>
    public static readonly TimeSpan Leeway = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The longest token looked at. LiveKit's tokens are a few hundred bytes (more with metadata); the request line of
    /// the whole address is bounded by Kestrel anyway. A longer value is refused without decoding it.
    /// </summary>
    public const int MaxTokenLength = 8 * 1024;

    private const int SignatureLength = 32;

    private static ReadOnlySpan<byte> ExpectedAlgorithm => "HS256"u8;

    /// <summary>
    /// The token's shape alone, without a key: a compact JWT of printable ASCII within <see cref="MaxTokenLength"/>,
    /// a header naming HS256, and a signature of 32 bytes. The proxy runs this before it reads the node's key, so a value
    /// that cannot be a token never makes the key store read the database.
    /// </summary>
    /// <param name="token">The value of the address's <c>access_token</c>.</param>
    /// <returns><see cref="TokenCheck.Valid"/> when the shape holds (the signature and the claims are not looked at),
    /// else <see cref="TokenCheck.Malformed"/> or <see cref="TokenCheck.Invalid"/>.</returns>
    public static TokenCheck CheckShape(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length == 0 || token.Length > MaxTokenLength)
        {
            return TokenCheck.Malformed;
        }

        byte[] ascii = ArrayPool<byte>.Shared.Rent(token.Length);
        try
        {
            Span<byte> given = stackalloc byte[SignatureLength];
            return Shape(token, ascii, given, out _, out _);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(ascii, clearArray: true);
        }
    }

    /// <summary>Checks <paramref name="token"/> against <paramref name="key"/> at <paramref name="now"/>.</summary>
    /// <param name="token">The value of the address's <c>access_token</c>.</param>
    /// <param name="key">The node's key pair, read from the key store for this request.</param>
    /// <param name="now">The current time (<see cref="TimeProvider"/>).</param>
    /// <returns>The outcome; <see cref="TokenCheck.Valid"/> only when every rule holds.</returns>
    public static TokenCheck Check(string token, MediaNodeKey key, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(key);

        if (token.Length == 0 || token.Length > MaxTokenLength)
        {
            return TokenCheck.Malformed;
        }

        byte[] ascii = ArrayPool<byte>.Shared.Rent(token.Length);
        byte[]? secret = null;
        try
        {
            Span<byte> given = stackalloc byte[SignatureLength];
            TokenCheck shape = Shape(token, ascii, given, out int firstDot, out int lastDot);
            if (shape != TokenCheck.Valid)
            {
                return shape;
            }

            ReadOnlySpan<byte> all = ascii.AsSpan(0, token.Length);
            ReadOnlySpan<byte> signingInput = all[..lastDot];
            ReadOnlySpan<byte> payload = all[(firstDot + 1)..lastDot];

            // LiveKit uses the secret's bytes as the HMAC key ([]byte(secret)).
            secret = Encoding.UTF8.GetBytes(key.ApiSecret);
            Span<byte> expected = stackalloc byte[SignatureLength];
            HMACSHA256.HashData(secret, signingInput, expected);
            if (!CryptographicOperations.FixedTimeEquals(expected, given))
            {
                return TokenCheck.Invalid;
            }

            return CheckClaims(payload, key.ApiKey, now);
        }
        finally
        {
            if (secret is not null)
            {
                CryptographicOperations.ZeroMemory(secret);
            }

            ArrayPool<byte>.Shared.Return(ascii, clearArray: true);
        }
    }

    /// <summary>
    /// The key-free part of the check on a token of 1 to <see cref="MaxTokenLength"/> characters: fills
    /// <paramref name="ascii"/> with its bytes and <paramref name="signature"/> with its decoded signature.
    /// </summary>
    private static TokenCheck Shape(string token, byte[] ascii, Span<byte> signature, out int firstDot, out int lastDot)
    {
        firstDot = token.IndexOf('.', StringComparison.Ordinal);
        lastDot = token.LastIndexOf('.');
        if (firstDot <= 0 || lastDot == firstDot || lastDot == token.Length - 1 ||
            token.AsSpan(firstDot + 1, lastDot - firstDot - 1).Contains('.'))
        {
            return TokenCheck.Malformed;
        }

        // Every byte of a compact JWT is ASCII; anything else is not one.
        if (!TryAscii(token, ascii))
        {
            return TokenCheck.Malformed;
        }

        ReadOnlySpan<byte> all = ascii.AsSpan(0, token.Length);
        if (!HeaderIsHs256(all[..firstDot]))
        {
            return TokenCheck.Invalid;
        }

        ReadOnlySpan<byte> encoded = all[(lastDot + 1)..];
        if (Base64Url.GetMaxDecodedLength(encoded.Length) < SignatureLength ||
            Base64Url.DecodeFromUtf8(encoded, signature, out int consumed, out int written) != OperationStatus.Done ||
            consumed != encoded.Length || written != SignatureLength)
        {
            return TokenCheck.Invalid;
        }

        return TokenCheck.Valid;
    }

    private static bool TryAscii(string value, byte[] destination)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c > 0x7E || c < 0x21)
            {
                return false;
            }

            destination[i] = (byte)c;
        }

        return true;
    }

    private static bool HeaderIsHs256(ReadOnlySpan<byte> encoded)
    {
        byte[]? json = DecodeSegment(encoded);
        if (json is null)
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 4 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            bool hs256 = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool isAlg = reader.ValueTextEquals("alg"u8);
                if (!reader.Read())
                {
                    return false;
                }

                if (isAlg)
                {
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals(ExpectedAlgorithm))
                    {
                        return false;
                    }

                    hs256 = true;
                }
                else
                {
                    reader.Skip();
                }
            }

            return hs256 && reader.TokenType == JsonTokenType.EndObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static TokenCheck CheckClaims(ReadOnlySpan<byte> encoded, string apiKey, DateTimeOffset now)
    {
        byte[]? json = DecodeSegment(encoded);
        if (json is null)
        {
            return TokenCheck.Invalid;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return TokenCheck.Invalid;
            }

            if (!root.TryGetProperty("iss", out JsonElement issuer) || issuer.ValueKind != JsonValueKind.String ||
                !string.Equals(issuer.GetString(), apiKey, StringComparison.Ordinal))
            {
                return TokenCheck.Invalid;
            }

            // exp is required (WithExpirationRequired); a token at or past exp + leeway is expired.
            if (!root.TryGetProperty("exp", out JsonElement expiry) || !TryGetSeconds(expiry, out double exp))
            {
                return TokenCheck.Invalid;
            }

            double nowSeconds = now.ToUnixTimeMilliseconds() / 1000d;
            double leeway = Leeway.TotalSeconds;
            if (nowSeconds >= exp + leeway)
            {
                return TokenCheck.Expired;
            }

            if (root.TryGetProperty("nbf", out JsonElement notBefore))
            {
                if (!TryGetSeconds(notBefore, out double nbf))
                {
                    return TokenCheck.Invalid;
                }

                if (nowSeconds + leeway < nbf)
                {
                    return TokenCheck.Expired;
                }
            }

            return TokenCheck.Valid;
        }
        catch (JsonException)
        {
            return TokenCheck.Invalid;
        }
    }

    private static bool TryGetSeconds(JsonElement element, out double seconds)
    {
        seconds = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out seconds) && double.IsFinite(seconds);
    }

    private static byte[]? DecodeSegment(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty)
        {
            return null;
        }

        byte[] decoded = new byte[Base64Url.GetMaxDecodedLength(encoded.Length)];
        if (Base64Url.DecodeFromUtf8(encoded, decoded, out int consumed, out int written) != OperationStatus.Done ||
            consumed != encoded.Length)
        {
            return null;
        }

        return written == decoded.Length ? decoded : decoded.AsSpan(0, written).ToArray();
    }
}

/// <summary>What <see cref="MediaTokenEnvelope.Check"/> found.</summary>
internal enum TokenCheck
{
    /// <summary>Signed with the node's key, issued for it, inside its time.</summary>
    Valid,

    /// <summary>Not a compact JWT of printable ASCII, or longer than <see cref="MediaTokenEnvelope.MaxTokenLength"/>.</summary>
    Malformed,

    /// <summary>Another algorithm, a signature that does not match, another issuer, or no usable <c>exp</c>.</summary>
    Invalid,

    /// <summary>Signed and issued for the node, but past <c>exp</c> or before <c>nbf</c> beyond the leeway.</summary>
    Expired,
}
