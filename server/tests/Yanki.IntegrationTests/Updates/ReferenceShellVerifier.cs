using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// The shell's rule (docs/protocol.md "Güncellemeler (M4; T5, T6)", "Kabuğun kuralı") as a small reference, written apart
/// from the server's code so that it checks what the server serves rather than agreeing with it. The desktop shell's
/// engineer reads this; every step is in the protocol's order and refuses before the next one runs.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>Parse the route's JSON envelope; <c>format</c> 1.</item>
/// <item><c>keyId</c> must name one of the compiled-in public keys.</item>
/// <item>Base64-decode <c>manifest</c> and <c>signature</c> (64 bytes, P1363); verify ECDSA P-256 / SHA-256 over exactly the
/// decoded bytes with that key. Only after this are the bytes parsed.</item>
/// <item>Parse the manifest; refuse a repeated key (two parsers could pick different values from the same signed bytes).
/// <c>product</c>, <c>platform</c>, <c>channel</c> must be the shell's own.</item>
/// <item>Sequence: below the highest accepted, refuse; equal but with other bytes than were accepted at that sequence,
/// refuse; otherwise remember it (sequence and bytes) persistently. This is what makes a withdrawal stick: the
/// withdrawal's envelope has a higher sequence, so the withdrawn release's old envelope is refused once it was seen.</item>
/// <item>No offer, or <c>version</c> not greater than the running one: stop (nothing to install).</item>
/// <item>Otherwise download <c>package.path</c> and check size and SHA-256 (and the Authenticode signer) on the file handed
/// to msiexec (not modelled here).</item>
/// </list>
/// </remarks>
internal sealed class ReferenceShellVerifier(IReadOnlyDictionary<string, byte[]> trustedKeys, string runningVersion)
{
    /// <summary>The highest sequence accepted so far and its manifest bytes (the shell keeps both on disk).</summary>
    public (long Sequence, byte[] Manifest)? Accepted { get; private set; }

    /// <summary>Checks one answer of <c>GET /updates/desktop/manifest</c>.</summary>
    public ShellVerdict Check(string envelopeJson)
    {
        string keyId, manifestText, signatureText;
        using (JsonDocument envelope = JsonDocument.Parse(envelopeJson))
        {
            JsonElement root = envelope.RootElement;
            if (root.GetProperty("format").GetInt32() != 1)
            {
                return ShellVerdict.Refused("format");
            }

            keyId = root.GetProperty("keyId").GetString()!;
            manifestText = root.GetProperty("manifest").GetString()!;
            signatureText = root.GetProperty("signature").GetString()!;
        }

        if (!trustedKeys.TryGetValue(keyId, out byte[]? publicKey))
        {
            return ShellVerdict.Refused("unknown key");
        }

        byte[] manifest = Convert.FromBase64String(manifestText);
        byte[] signature = Convert.FromBase64String(signatureText);
        using (ECDsa key = ECDsa.Create())
        {
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            if (signature.Length != 64
                || !key.VerifyData(manifest, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return ShellVerdict.Refused("signature");
            }
        }

        using JsonDocument document = JsonDocument.Parse(manifest);
        JsonElement body = document.RootElement;
        if (HasRepeatedKey(body))
        {
            return ShellVerdict.Refused("repeated key");
        }

        if (body.GetProperty("format").GetInt32() != 1
            || body.GetProperty("product").GetString() != "yanki-desktop"
            || body.GetProperty("platform").GetString() != "windows-x64"
            || body.GetProperty("channel").GetString() != "stable")
        {
            return ShellVerdict.Refused("product, platform or channel");
        }

        long sequence = long.Parse(body.GetProperty("sequence").GetString()!, NumberStyles.None, CultureInfo.InvariantCulture);
        if (Accepted is { } accepted
            && (sequence < accepted.Sequence || (sequence == accepted.Sequence && !manifest.AsSpan().SequenceEqual(accepted.Manifest))))
        {
            return ShellVerdict.Refused("sequence");
        }

        Accepted = (sequence, manifest);
        if (!body.TryGetProperty("version", out JsonElement version))
        {
            return ShellVerdict.Nothing;
        }

        string offered = version.GetString()!;
        if (Compare(offered, runningVersion) <= 0)
        {
            return ShellVerdict.Nothing;
        }

        JsonElement package = body.GetProperty("package");
        return ShellVerdict.Install(
            offered,
            package.GetProperty("path").GetString()!,
            long.Parse(package.GetProperty("size").GetString()!, NumberStyles.None, CultureInfo.InvariantCulture),
            package.GetProperty("sha256").GetString()!);
    }

    private static int Compare(string a, string b)
    {
        int[] x = [.. a.Split('.').Select(part => int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture))];
        int[] y = [.. b.Split('.').Select(part => int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture))];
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
