using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yanki.Core.Push;

namespace Yanki.Push.Sender;

/// <summary>
/// M5 (T15 c): Voluntary Application Server Identification (RFC 8292). The <c>Authorization</c> value
/// <c>vapid t=&lt;JWT&gt;, k=&lt;public key&gt;</c>: a JWT signed with ES256 (ECDSA on P-256 over SHA-256, the signature as
/// r || s), whose <c>aud</c> is the push resource's origin, <c>exp</c> at most 24 hours ahead, and <c>sub</c> the
/// organisation's contact (<c>Yanki:Push:Subject</c>, P23; never the server's own address). Made on the inner node with the key from the key ring; never logged
/// (the value is a credential for its lifetime).
/// </summary>
internal static class VapidToken
{
    /// <summary>The token's lifetime: half of the standard's 24-hour bound, so a clock a few hours off is still accepted.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    private static readonly string Header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);

    /// <summary>The <c>Authorization</c> header value for <paramref name="audience"/> (an origin, <c>https://host</c>).</summary>
    public static string CreateAuthorization(WebPushKeyPair pair, string audience, DateTimeOffset expires, string? subject)
    {
        ArgumentNullException.ThrowIfNull(pair);
        ArgumentException.ThrowIfNullOrEmpty(audience);

        using var buffer = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("aud", audience);
            writer.WriteNumber("exp", expires.ToUnixTimeSeconds());
            if (!string.IsNullOrEmpty(subject))
            {
                writer.WriteString("sub", subject);
            }

            writer.WriteEndObject();
        }

        string signingInput = Header + "." + Base64Url.EncodeToString(buffer.ToArray());
        byte[] signature;
        using (ECDsa key = ImportPrivateKey(pair))
        {
            // IEEE P1363 (r || s, 64 bytes) is .NET's default format and the one JWS requires (RFC 7518 §3.4).
            signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        return "vapid t=" + signingInput + "." + Base64Url.EncodeToString(signature) + ", k=" + Base64Url.EncodeToString(pair.PublicKey);
    }

    /// <summary>
    /// Whether <paramref name="jwt"/>'s ES256 signature verifies with the uncompressed public key <paramref name="publicKey"/>
    /// (the push service's side; for tests against the standard's example).
    /// </summary>
    public static bool Verify(string jwt, byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(jwt);
        ArgumentNullException.ThrowIfNull(publicKey);
        int last = jwt.LastIndexOf('.');
        if (last < 0)
        {
            return false;
        }

        byte[] signature = Base64Url.DecodeFromChars(jwt.AsSpan(last + 1));
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = publicKey[1..33], Y = publicKey[33..65] },
        });
        return key.VerifyData(Encoding.ASCII.GetBytes(jwt[..last]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>The origin a push resource's token is for: <c>https://host</c> (port 443 is implied and never written).</summary>
    public static string AudienceOf(Uri target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Scheme + "://" + target.IdnHost;
    }

    /// <summary>A new web push key pair (P-256), from the platform's generator.</summary>
    public static WebPushKeyPair Generate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters parameters = key.ExportParameters(includePrivateParameters: true);
        try
        {
            // A copy: the exported scalar is wiped below.
            return new WebPushKeyPair(WebPushEncryption.UncompressedPoint(parameters), [.. WebPushEncryption.LeftPad(parameters.D!)]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(parameters.D);
        }
    }

    /// <summary>Whether <paramref name="pair"/> is a usable P-256 pair whose halves belong together.</summary>
    public static bool IsValid(WebPushKeyPair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        if (pair.PublicKey is not { Length: PushContract.VapidPublicKeyBytes } || pair.PublicKey[0] != 0x04
            || pair.PrivateKey is not { Length: PushBounds.ServerPrivateKeyLength })
        {
            return false;
        }

        try
        {
            using ECDsa key = ImportPrivateKey(pair);
            byte[] probe = "yanki-vapid-probe"u8.ToArray();
            byte[] signature = key.SignData(probe, HashAlgorithmName.SHA256);
            using var check = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = pair.PublicKey[1..33], Y = pair.PublicKey[33..65] },
            });
            return check.VerifyData(probe, signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static ECDsa ImportPrivateKey(WebPushKeyPair pair) => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        D = pair.PrivateKey,
        Q = new ECPoint { X = pair.PublicKey[1..33], Y = pair.PublicKey[33..65] },
    });
}
