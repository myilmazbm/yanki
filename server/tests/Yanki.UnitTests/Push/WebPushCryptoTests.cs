using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yanki.Core.Push;
using Yanki.Push.Sender;

namespace Yanki.UnitTests.Push;

/// <summary>
/// M5 (T15 c): the web push message against the standards' own examples, not only against itself: RFC 8291 §5 and
/// Appendix A (encryption, byte for byte) and RFC 8292 §2.4 (the ES256 signature format, verified on the RFC's token).
/// </summary>
public sealed class WebPushCryptoTests
{
    // RFC 8291 §5 and Appendix A.
    private const string Plaintext = "When I grow up, I want to be a watermelon";
    private const string AuthSecret = "BTBZMqHH6r4Tts7J_aSIgg";
    private const string ReceiverPrivate = "q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94";
    private const string ReceiverPublic = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
    private const string SenderPrivate = "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw";
    private const string SenderPublic = "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
    private const string Salt = "DGv6ra1nlYgDCS1FRnbzlw";
    private const string Body =
        "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml" +
        "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT" +
        "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

    [Fact]
    public void Encryption_reproduces_the_rfc_8291_example_byte_for_byte()
    {
        using ECDiffieHellman sender = Key(SenderPrivate, SenderPublic);

        byte[] body = WebPushEncryption.Encrypt(
            Encoding.ASCII.GetBytes(Plaintext), B(ReceiverPublic), B(AuthSecret), sender, B(Salt));

        Assert.Equal(Body, Base64Url.EncodeToString(body));
        Assert.Equal(WebPushEncryption.HeaderBytes + Plaintext.Length + 1 + 16, body.Length);
    }

    [Fact]
    public void The_receiver_of_the_example_opens_a_fresh_message_and_finds_only_kind_and_ids()
    {
        using ECDiffieHellman receiver = Key(ReceiverPrivate, ReceiverPublic);
        Guid conversation = Guid.CreateVersion7();
        Guid message = Guid.CreateVersion7();
        byte[] json = WebPushPayload.ForMessage(conversation, message).ToUtf8Json();

        byte[] first = WebPushEncryption.Encrypt(json, B(ReceiverPublic), B(AuthSecret));
        byte[] second = WebPushEncryption.Encrypt(json, B(ReceiverPublic), B(AuthSecret));

        // A new salt and key pair every message: the same payload never encrypts the same way twice.
        Assert.NotEqual(first[..16], second[..16]);
        Assert.Equal(json, WebPushEncryption.Decrypt(first, receiver, B(AuthSecret)));
        using JsonDocument payload = JsonDocument.Parse(WebPushEncryption.Decrypt(second, receiver, B(AuthSecret)));
        Assert.Equal(
            ["kind", "conversationId", "messageId"],
            payload.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(PushContract.KindMessage, payload.RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public void The_vapid_signature_has_the_format_of_rfc_8292_and_verifies()
    {
        // RFC 8292 §2.4: the example's token verifies with the example's key under the same ES256 routine that checks ours,
        // so the signature format (r || s, base64url) is the standard's.
        const string exampleToken =
            "eyJ0eXAiOiJKV1QiLCJhbGciOiJFUzI1NiJ9.eyJhdWQiOiJodHRwczovL3B1c2guZXhhbXBsZS5uZXQiLCJleHAiOjE0NTM1MjM3NjgsInN1YiI6Im1haWx0bzpwdXNoQGV4YW1wbGUuY29tIn0." +
            "i3CYb7t4xfxCDquptFOepC9GAu_HLGkMlMuCGSK2rpiUfnK9ojFwDXb1JrErtmysazNjjvW2L9OkSSHzvoD1oA";
        const string exampleKey = "BA1Hxzyi1RUM1b5wjxsn7nGxAszw2u61m164i3MrAIxHF6YK5h4SDYic-dRuU_RCPCfA5aq9ojSwk5Y2EmClBPs";
        Assert.True(VapidToken.Verify(exampleToken, B(exampleKey)));

        WebPushKeyPair pair = VapidToken.Generate();
        Assert.True(VapidToken.IsValid(pair));
        var expires = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        string header = VapidToken.CreateAuthorization(pair, "https://push.example.net", expires, "https://chat.corp.example");

        Assert.StartsWith("vapid t=", header, StringComparison.Ordinal);
        string[] parts = header["vapid t=".Length..].Split(", k=");
        Assert.Equal(Base64Url.EncodeToString(pair.PublicKey), parts[1]);
        Assert.True(VapidToken.Verify(parts[0], pair.PublicKey));
        Assert.False(VapidToken.Verify(parts[0], VapidToken.Generate().PublicKey));
        string[] jwt = parts[0].Split('.');
        Assert.Equal("""{"typ":"JWT","alg":"ES256"}""", Encoding.UTF8.GetString(Base64Url.DecodeFromChars(jwt[0])));
        Assert.Equal(
            """{"aud":"https://push.example.net","exp":1800000000,"sub":"https://chat.corp.example"}""",
            Encoding.UTF8.GetString(Base64Url.DecodeFromChars(jwt[1])));
        Assert.Equal(64, Base64Url.DecodeFromChars(jwt[2]).Length);
    }

    private static byte[] B(string base64Url) => Base64Url.DecodeFromChars(base64Url);

    private static ECDiffieHellman Key(string privateKey, string publicKey)
    {
        byte[] q = B(publicKey);
        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = B(privateKey),
            Q = new ECPoint { X = q[1..33], Y = q[33..65] },
        });
    }
}
