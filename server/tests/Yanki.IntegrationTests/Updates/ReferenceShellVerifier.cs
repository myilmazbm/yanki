using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// The shell's rule (docs/protocol.md "Güncellemeler (M4; T5, T6)", "Kabuğun kuralı") as a small reference, written apart
/// from the server's code so that it checks what the server serves rather than agreeing with it. The desktop shell's
/// engineer reads this; every step is in the protocol's order and refuses before the next one runs. Nothing it reads
/// makes it throw: whatever does not have the protocol's form is refused with a reason.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>Parse the route's JSON envelope; <c>format</c> 1; <c>keyId</c>, <c>manifest</c>, <c>signature</c> strings.</item>
/// <item><c>keyId</c> must name one of the compiled-in public keys.</item>
/// <item>Base64-decode <c>manifest</c> and <c>signature</c> (64 bytes, P1363); verify ECDSA P-256 / SHA-256 over exactly the
/// decoded bytes with that key. Only after this are the bytes parsed.</item>
/// <item>Parse the manifest; refuse a repeated key (two parsers could pick different values from the same signed bytes).
/// <c>product</c>, <c>platform</c>, <c>channel</c> must be the shell's own.</item>
/// <item>Form: <c>sequence</c> and <c>package.size</c> are decimal <c>int64</c> strings without leading zeros (sequence at
/// least 1); <c>version</c>, <c>package</c> and <c>publishedAt</c> come all together or not at all; <c>version</c> is
/// canonical <c>MAJOR.MINOR.BUILD</c> within the MSI's limits; <c>package.path</c> is exactly
/// <c>/updates/desktop/packages/</c> + <c>version</c>; <c>package.sha256</c> is 64 lower-case hex digits. A manifest that
/// fails its form is refused before its sequence is remembered.</item>
/// <item>Sequence: below the highest accepted, refuse; equal but with other bytes than were accepted at that sequence,
/// refuse; otherwise remember it (sequence and bytes) persistently. This is what makes a withdrawal stick: the
/// withdrawal's envelope has a higher sequence, so the withdrawn release's old envelope is refused once it was seen.</item>
/// <item>No offer, or <c>version</c> not greater than the running one: stop (nothing to install).</item>
/// <item>Otherwise download <c>package.path</c> from the origin the shell is configured with (the path is joined to that
/// origin, never resolved as a URL of its own) and check size and SHA-256 (and the Authenticode signer) on the file handed
/// to msiexec (not modelled here).</item>
/// </list>
/// </remarks>
internal sealed class ReferenceShellVerifier(IReadOnlyDictionary<string, byte[]> trustedKeys, string runningVersion)
{
    /// <summary>The package path prefix; <c>package.path</c> is this followed by the offered version.</summary>
    public const string PackagePathPrefix = "/updates/desktop/packages/";

    /// <summary>The highest sequence accepted so far and its manifest bytes (the shell keeps both on disk).</summary>
    public (long Sequence, byte[] Manifest)? Accepted { get; private set; }

    /// <summary>Checks one answer of <c>GET /updates/desktop/manifest</c>.</summary>
    public ShellVerdict Check(string envelopeJson)
    {
        if (!TryReadEnvelope(envelopeJson, out string? keyId, out string? manifestText, out string? signatureText))
        {
            return ShellVerdict.Refused("envelope");
        }

        if (!trustedKeys.TryGetValue(keyId, out byte[]? publicKey))
        {
            return ShellVerdict.Refused("unknown key");
        }

        byte[] manifest = new byte[manifestText.Length];
        byte[] signature = new byte[signatureText.Length];
        if (!Convert.TryFromBase64String(manifestText, manifest, out int manifestLength)
            || !Convert.TryFromBase64String(signatureText, signature, out int signatureLength))
        {
            return ShellVerdict.Refused("signature");
        }

        manifest = manifest[..manifestLength];
        signature = signature[..signatureLength];
        using (ECDsa key = ECDsa.Create())
        {
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            if (signature.Length != 64
                || !key.VerifyData(manifest, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return ShellVerdict.Refused("signature");
            }
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(manifest);
        }
        catch (JsonException)
        {
            return ShellVerdict.Refused("manifest form");
        }

        using (document)
        {
            JsonElement body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object)
            {
                return ShellVerdict.Refused("manifest form");
            }

            if (HasRepeatedKey(body))
            {
                return ShellVerdict.Refused("repeated key");
            }

            if (!body.TryGetProperty("format", out JsonElement format) || format.ValueKind != JsonValueKind.Number
                || !format.TryGetInt32(out int formatValue) || formatValue != 1
                || Text(body, "product") != "yanki-desktop"
                || Text(body, "platform") != "windows-x64"
                || Text(body, "channel") != "stable")
            {
                return ShellVerdict.Refused("product, platform or channel");
            }

            if (!TryCanonicalInt64(Text(body, "sequence"), out long sequence) || sequence < 1)
            {
                return ShellVerdict.Refused("manifest form");
            }

            // The offer's three fields come together or not at all, each in its one form.
            bool hasVersion = body.TryGetProperty("version", out _);
            bool hasPackage = body.TryGetProperty("package", out JsonElement package);
            bool hasPublishedAt = body.TryGetProperty("publishedAt", out _);
            if (hasVersion != hasPackage || hasVersion != hasPublishedAt)
            {
                return ShellVerdict.Refused("manifest form");
            }

            (string Version, string Path, long Size, string Sha256)? offer = null;
            if (hasVersion)
            {
                string? version = Text(body, "version");
                string? path = package.ValueKind == JsonValueKind.Object ? Text(package, "path") : null;
                string? sha256 = package.ValueKind == JsonValueKind.Object ? Text(package, "sha256") : null;
                if (version is null || !TryVersion(version, out _)
                    || path != PackagePathPrefix + version
                    || package.ValueKind != JsonValueKind.Object
                    || !TryCanonicalInt64(Text(package, "size"), out long size) || size < 1
                    || sha256 is not { Length: 64 } || !sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                    || Text(body, "publishedAt") is null)
                {
                    return ShellVerdict.Refused("manifest form");
                }

                offer = (version, path, size, sha256);
            }

            if (Accepted is { } accepted
                && (sequence < accepted.Sequence || (sequence == accepted.Sequence && !manifest.AsSpan().SequenceEqual(accepted.Manifest))))
            {
                return ShellVerdict.Refused("sequence");
            }

            Accepted = (sequence, manifest);
            if (offer is not { } offered || !TryVersion(runningVersion, out int[]? running) || !TryVersion(offered.Version, out int[]? candidate)
                || Compare(candidate, running) <= 0)
            {
                return ShellVerdict.Nothing;
            }

            return ShellVerdict.Install(offered.Version, offered.Path, offered.Size, offered.Sha256);
        }
    }

    private static bool TryReadEnvelope(
        string json,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? keyId,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? manifest,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? signature)
    {
        keyId = manifest = signature = null;
        try
        {
            using JsonDocument envelope = JsonDocument.Parse(json);
            JsonElement root = envelope.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out JsonElement format) || format.ValueKind != JsonValueKind.Number
                || !format.TryGetInt32(out int value) || value != 1)
            {
                return false;
            }

            keyId = Text(root, "keyId");
            manifest = Text(root, "manifest");
            signature = Text(root, "signature");
            return keyId is not null && manifest is not null && signature is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The string value of <paramref name="name"/>, or null when it is absent or not a string.</summary>
    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A decimal int64 in its one form: digits only, no sign, no leading zero (except "0" itself).</summary>
    private static bool TryCanonicalInt64(string? text, out long value)
    {
        value = 0;
        return text is { Length: > 0 and <= 19 }
            && text.All(char.IsAsciiDigit)
            && (text.Length == 1 || text[0] != '0')
            && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    /// <summary><c>MAJOR.MINOR.BUILD</c> in its one form, within the MSI's limits (255, 255, 65535).</summary>
    private static bool TryVersion(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out int[]? parts)
    {
        parts = null;
        string[] split = text.Split('.');
        if (split.Length != 3)
        {
            return false;
        }

        int[] limits = [255, 255, 65_535];
        var values = new int[3];
        for (int i = 0; i < 3; i++)
        {
            if (!TryCanonicalInt64(split[i], out long part) || part > limits[i])
            {
                return false;
            }

            values[i] = (int)part;
        }

        parts = values;
        return true;
    }

    private static int Compare(int[] x, int[] y)
    {
        for (int i = 0; i < 3; i++)
        {
            if (x[i] != y[i])
            {
                return x[i].CompareTo(y[i]);
            }
        }

        return 0;
    }

    private static bool HasRepeatedKey(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!names.Add(property.Name) || HasRepeatedKey(property.Value))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>What the shell does with a manifest.</summary>
internal sealed record ShellVerdict(string Kind, string? Reason = null, string? Version = null, string? Path = null, long Size = 0, string? Sha256 = null)
{
    public static ShellVerdict Nothing { get; } = new("nothing");

    public static ShellVerdict Refused(string reason) => new("refused", reason);

    public static ShellVerdict Install(string version, string path, long size, string sha256) => new("install", null, version, path, size, sha256);
}
