using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Yanki.Server.Cli.Updates;

/// <summary>
/// The file <c>yanki updates sign</c> writes and <c>publish</c> and <c>withdraw</c> read: the envelope the manifest route
/// serves (<c>format</c>, <c>keyId</c>, <c>manifest</c>, <c>signature</c>; docs/protocol.md "Güncellemeler (M4; T5, T6)")
/// plus <c>publicKey</c>, the signing key's SubjectPublicKeyInfo DER in standard base64. The public key lets the node check,
/// before it stores anything, that the file is whole and was signed by the key its <c>keyId</c> names; it is not stored and
/// not served. It proves nothing about trust: only the keys compiled into the shell decide that.
/// </summary>
internal sealed record UpdateEnvelopeFile(string KeyId, byte[] Manifest, byte[] Signature, byte[] PublicKey)
{
    /// <summary>The largest envelope file read (a manifest is about 300 bytes).</summary>
    public const int MaxFileBytes = 16 * 1024;

    /// <summary>
    /// The envelope's <c>keyId</c> of a public key: the first 8 bytes of the SHA-256 of its SubjectPublicKeyInfo DER, as 16
    /// lower-case hexadecimal digits.
    /// </summary>
    public static string KeyIdOf(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo)[..8]);

    /// <summary>Signs <paramref name="manifest"/> with <paramref name="key"/> and checks the signature before it returns.</summary>
    public static UpdateEnvelopeFile Sign(IUpdateSigningKey key, UpdateManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(manifest);

        byte[] bytes = manifest.ToBytes();
        byte[] publicKey = key.SubjectPublicKeyInfo;
        byte[] signature = key.Sign(bytes);
        var file = new UpdateEnvelopeFile(KeyIdOf(publicKey), bytes, signature, publicKey);

        // A key store or a hardware module that answers with something else than a P1363 P-256 signature over these bytes
        // is found here, where the key is, and not by every desktop.
        if (!file.TryVerify(out _, out string? error))
        {
            throw new CryptographicException("The signing key produced a signature that does not verify: " + error);
        }

        return file;
    }

    /// <summary>
    /// The file's JSON (UTF-8, one line and a newline). Every value is hexadecimal or base64, so nothing needs escaping;
    /// the relaxed encoder keeps base64's <c>+</c> readable instead of writing <c>+</c>.
    /// </summary>
    public byte[] ToJson()
    {
        var buffer = new MemoryStream(1024);
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteNumber("format", UpdateManifest.Format);
            json.WriteString("keyId", KeyId);
            json.WriteString("manifest", Convert.ToBase64String(Manifest));
            json.WriteString("signature", Convert.ToBase64String(Signature));
            json.WriteString("publicKey", Convert.ToBase64String(PublicKey));
            json.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        return buffer.ToArray();
    }

    /// <summary>Reads the file's JSON; false with a reason when a field is missing or not in the expected form.</summary>
    public static bool TryRead(byte[] json, [NotNullWhen(true)] out UpdateEnvelopeFile? file, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(json);
        file = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out JsonElement format) || format.ValueKind != JsonValueKind.Number
                || !format.TryGetInt32(out int formatValue) || formatValue != UpdateManifest.Format)
            {
                error = "it is not an envelope of format 1";
                return false;
            }

            if (!root.TryGetProperty("keyId", out JsonElement keyId) || keyId.ValueKind != JsonValueKind.String
                || keyId.GetString() is not { Length: 16 } keyIdText)
            {
                error = "its keyId is not 16 hexadecimal digits";
                return false;
            }

            if (!TryBase64(root, "manifest", out byte[]? manifest) || !TryBase64(root, "signature", out byte[]? signature)
                || !TryBase64(root, "publicKey", out byte[]? publicKey))
            {
                error = "its manifest, signature or publicKey is missing or not standard base64 with padding";
                return false;
            }

            file = new UpdateEnvelopeFile(keyIdText, manifest, signature, publicKey);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            error = "it is not valid JSON";
            return false;
        }
    }

    /// <summary>
    /// Checks the file as the shell would, with <see cref="PublicKey"/> in place of a compiled-in key: the key is P-256,
    /// <see cref="KeyId"/> names it, the signature is 64 bytes and verifies over <see cref="Manifest"/>'s exact bytes, and
    /// only then the manifest parses in canonical form.
    /// </summary>
    public bool TryVerify([NotNullWhen(true)] out UpdateManifest? manifest, [NotNullWhen(false)] out string? error)
    {
        manifest = null;
        if (!string.Equals(KeyIdOf(PublicKey), KeyId, StringComparison.Ordinal))
        {
            error = "its keyId does not name its public key";
            return false;
        }

        if (Signature.Length != 64)
        {
            error = "its signature is not 64 bytes (IEEE P1363 r || s)";
            return false;
        }

        using (ECDsa key = ECDsa.Create())
        {
            try
            {
                key.ImportSubjectPublicKeyInfo(PublicKey, out int read);
                if (read != PublicKey.Length || !IsP256(key))
                {
                    error = "its public key is not an ECDSA P-256 key";
                    return false;
                }
            }
            catch (CryptographicException)
            {
                error = "its public key is not an ECDSA P-256 key";
                return false;
            }

            if (!key.VerifyData(Manifest, Signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                error = "its signature does not verify over its manifest (the file was changed after signing)";
                return false;
            }
        }

        if (!UpdateManifest.TryParse(Manifest, out manifest, out string? reason))
        {
            error = reason;
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Whether <paramref name="key"/> is on the NIST P-256 curve.</summary>
    public static bool IsP256(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ECParameters parameters = key.ExportParameters(includePrivateParameters: false);
        if (key.KeySize != 256 || !parameters.Curve.IsNamed)
        {
            return false;
        }

        // Windows names the curve by its friendly name and may leave the dotted value empty; other platforms the reverse.
        return string.Equals(parameters.Curve.Oid.Value, P256Oid, StringComparison.Ordinal)
            || parameters.Curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" or "secp256r1";
    }

    /// <summary>The OID of NIST P-256 (secp256r1).</summary>
    private const string P256Oid = "1.2.840.10045.3.1.7";

    /// <summary>Standard base64 with padding and nothing else (decoded and encoded again to the same text).</summary>
    private static bool TryBase64(JsonElement root, string name, [NotNullWhen(true)] out byte[]? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } text)
        {
            return false;
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(text);
            if (!string.Equals(Convert.ToBase64String(bytes), text, StringComparison.Ordinal))
            {
                return false;
            }

            value = bytes;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
