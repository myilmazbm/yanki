using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Media;
using Yanki.Media.Proxy;

namespace Yanki.UnitTests.Media;

/// <summary>
/// P9: the proxy's check of a media token's envelope agrees with LiveKit 1.14.0's own (HS256 with the node's secret, the
/// node's key as issuer, <c>exp</c> required, sixty seconds of leeway either side), so that an unsigned or foreign request
/// never opens a connection to a media node and a token the node would take is never refused.
/// </summary>
public sealed class MediaTokenEnvelopeTests
{
    private static readonly MediaNodeKey Key = new("APIk3yForTests", "a-secret-of-the-test-run-0123456789abcdef");
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_token_passes_only_when_signed_with_the_nodes_secret_issued_for_its_key_and_inside_its_time()
    {
        long now = Now.ToUnixTimeSeconds();

        Assert.Equal(TokenCheck.Valid, Check(Payload(Key.ApiKey, exp: now + 120)));
        Assert.Equal(TokenCheck.Valid, Check(Payload(Key.ApiKey, exp: now + 120, nbf: now - 5)));

        // LiveKit's leeway: 59 s past exp still joins, 61 s does not; nbf likewise.
        Assert.Equal(TokenCheck.Valid, Check(Payload(Key.ApiKey, exp: now - 59)));
        Assert.Equal(TokenCheck.Expired, Check(Payload(Key.ApiKey, exp: now - 61)));
        Assert.Equal(TokenCheck.Valid, Check(Payload(Key.ApiKey, exp: now + 300, nbf: now + 59)));
        Assert.Equal(TokenCheck.Expired, Check(Payload(Key.ApiKey, exp: now + 300, nbf: now + 61)));

        // exp is required; another issuer; another secret; another algorithm; no signature.
        Assert.Equal(TokenCheck.Invalid, Check(Payload(Key.ApiKey, exp: null)));
        Assert.Equal(TokenCheck.Invalid, Check(Payload("another-key", exp: now + 120)));
        Assert.Equal(TokenCheck.Invalid, MediaTokenEnvelope.Check(
            Sign(Header("HS256"), Payload(Key.ApiKey, exp: now + 120), "another-secret"), Key, Now));
        Assert.Equal(TokenCheck.Invalid, Check(Payload(Key.ApiKey, exp: now + 120), header: Header("none")));
        Assert.Equal(TokenCheck.Invalid, Check(Payload(Key.ApiKey, exp: now + 120), header: Header("HS512")));
        Assert.Equal(TokenCheck.Invalid, Check(Payload(Key.ApiKey, exp: now + 120), header: "{\"typ\":\"JWT\"}"));
        string valid = Sign(Header("HS256"), Payload(Key.ApiKey, exp: now + 120), Key.ApiSecret);
        Assert.Equal(TokenCheck.Invalid, MediaTokenEnvelope.Check(valid[..(valid.LastIndexOf('.') + 1)] + "AAAA", Key, Now));

        // A changed payload under the original signature.
        string[] parts = valid.Split('.');
        string forged = parts[0] + "." + B64(Payload(Key.ApiKey, exp: now + 99_999)) + "." + parts[2];
        Assert.Equal(TokenCheck.Invalid, MediaTokenEnvelope.Check(forged, Key, Now));

        // Not a compact JWT at all.
        Assert.Equal(TokenCheck.Malformed, MediaTokenEnvelope.Check("not-a-token", Key, Now));
        Assert.Equal(TokenCheck.Malformed, MediaTokenEnvelope.Check("a.b.c.d", Key, Now));
        Assert.Equal(TokenCheck.Malformed, MediaTokenEnvelope.Check(valid + " ", Key, Now));
        Assert.Equal(TokenCheck.Malformed, MediaTokenEnvelope.Check(new string('a', MediaTokenEnvelope.MaxTokenLength + 1), Key, Now));
    }

    private static TokenCheck Check(string payload, string? header = null) =>
        MediaTokenEnvelope.Check(Sign(header ?? Header("HS256"), payload, Key.ApiSecret), Key, Now);

    private static string Header(string alg) => $"{{\"alg\":\"{alg}\",\"typ\":\"JWT\"}}";

    private static string Payload(string issuer, long? exp, long? nbf = null)
    {
        var claims = new StringBuilder("{\"iss\":\"").Append(issuer).Append("\",\"sub\":\"0190d7a2-4b1e-7c3d-8e9f-0a1b2c3d4e5f\"");
        if (exp is not null)
        {
            claims.Append(",\"exp\":").Append(exp.Value);
        }

        if (nbf is not null)
        {
            claims.Append(",\"nbf\":").Append(nbf.Value);
        }

        return claims.Append(",\"video\":{\"roomJoin\":true,\"room\":\"r\"}}").ToString();
    }

    internal static string Sign(string header, string payload, string secret)
    {
        string input = B64(header) + "." + B64(payload);
        byte[] signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(input));
        return input + "." + Convert.ToBase64String(signature).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string B64(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
