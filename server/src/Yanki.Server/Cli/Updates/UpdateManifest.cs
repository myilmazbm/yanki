using System.Globalization;
using System.Text.Json;
using Yanki.Data.Updates;
using Yanki.Server.Endpoints.Updates;

namespace Yanki.Server.Cli.Updates;

/// <summary>
/// The signed manifest of a desktop update (docs/protocol.md "Güncellemeler (M4; T5, T6)"), in its one canonical byte
/// form. <see cref="ToBytes"/> writes it; <see cref="TryParse"/> reads it back and accepts only bytes that
/// <see cref="ToBytes"/> would write for the values it read: no whitespace, no other key order, no unknown or repeated
/// key, no escape, no byte-order mark. So the bytes that are signed and the values a reader takes from them cannot differ,
/// whichever JSON parser the reader uses.
/// </summary>
/// <remarks>
/// The form, with an offer: <c>{"format":1,"product":"yanki-desktop","platform":"windows-x64","channel":"stable",
/// "sequence":"42","version":"1.4.0","package":{"path":"/updates/desktop/packages/1.4.0","size":"12345678",
/// "sha256":"&lt;64 lower-case hex&gt;"},"publishedAt":"2026-12-06T09:30:00.000Z"}</c>; without one (a withdrawal that
/// offers nothing) it ends after <c>"sequence"</c>. <c>publishedAt</c> has whole milliseconds and <c>Z</c>, as the
/// release's <c>published_at</c> stores it.
/// </remarks>
/// <param name="Sequence">1 to 2^63-1; greater than every envelope stored before it.</param>
/// <param name="Offer">The release offered, or null when the manifest offers none.</param>
internal sealed record UpdateManifest(long Sequence, ReleaseDescription? Offer)
{
    /// <summary>The manifest's <c>format</c>.</summary>
    public const int Format = 1;

    /// <summary>The one product.</summary>
    public const string Product = "yanki-desktop";

    /// <summary>The one platform of M4.</summary>
    public const string Platform = "windows-x64";

    /// <summary>The one channel of M4.</summary>
    public const string Channel = "stable";

    /// <summary>The format of <c>publishedAt</c>.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>The package's path on the node, as the manifest names it.</summary>
    public static string PackagePath(DesktopVersion version) => $"{UpdateEndpoints.RoutePrefix}/packages/{version}";

    /// <summary>The canonical UTF-8 bytes: what is signed and stored.</summary>
    public byte[] ToBytes()
    {
        var buffer = new MemoryStream(512);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("format", Format);
            json.WriteString("product", Product);
            json.WriteString("platform", Platform);
            json.WriteString("channel", Channel);
            json.WriteString("sequence", Sequence.ToString(CultureInfo.InvariantCulture));
            if (Offer is { } offer)
            {
                json.WriteString("version", offer.Version.ToString());
                json.WriteStartObject("package");
                json.WriteString("path", PackagePath(offer.Version));
                json.WriteString("size", offer.Size.ToString(CultureInfo.InvariantCulture));
                json.WriteString("sha256", Convert.ToHexStringLower(offer.Sha256));
                json.WriteEndObject();
                json.WriteString("publishedAt", offer.PublishedAt.ToString(TimeFormat, CultureInfo.InvariantCulture));
            }

            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Reads a manifest; false with a one-line reason when the bytes are not a canonical manifest of this product, platform
    /// and channel.
    /// </summary>
    public static bool TryParse(byte[] bytes, [NotNullWhen(true)] out UpdateManifest? manifest, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        manifest = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "the manifest is not a JSON object";
                return false;
            }

            if (!root.TryGetProperty("format", out JsonElement format) || format.ValueKind != JsonValueKind.Number
                || !format.TryGetInt32(out int formatValue) || formatValue != Format)
            {
                error = "the manifest's format is not 1";
                return false;
            }

            if (!Expect(root, "product", Product, out error) || !Expect(root, "platform", Platform, out error)
                || !Expect(root, "channel", Channel, out error))
            {
                return false;
            }

            if (!TryInt64(root, "sequence", out long sequence))
            {
                error = "the manifest's sequence is not a decimal integer from 1 to 9223372036854775807";
                return false;
            }

            ReleaseDescription? offer = null;
            if (root.TryGetProperty("version", out JsonElement versionElement))
            {
                if (!TryOffer(root, versionElement, out offer, out error))
                {
                    return false;
                }
            }
            else if (root.TryGetProperty("package", out _) || root.TryGetProperty("publishedAt", out _))
            {
                error = "the manifest names a package or a publication time without a version";
                return false;
            }

            var parsed = new UpdateManifest(sequence, offer);
            if (!parsed.ToBytes().AsSpan().SequenceEqual(bytes))
            {
                error = "the manifest is not in canonical form (whitespace, key order, an unknown or repeated key, an escape or a byte-order mark)";
                return false;
            }

            manifest = parsed;
            error = null;
            return true;
        }
        catch (JsonException)
        {
            error = "the manifest is not valid JSON";
            return false;
        }
    }

    private static bool TryOffer(
        JsonElement root,
        JsonElement versionElement,
        out ReleaseDescription? offer,
        [NotNullWhen(false)] out string? error)
    {
        offer = null;
        if (versionElement.ValueKind != JsonValueKind.String
            || !DesktopVersion.TryParse(versionElement.GetString(), out DesktopVersion version))
        {
            error = "the manifest's version is not MAJOR.MINOR.BUILD (0-255, 0-255, 0-65535, no leading zeros)";
            return false;
        }

        if (!root.TryGetProperty("package", out JsonElement package) || package.ValueKind != JsonValueKind.Object)
        {
            error = "the manifest names a version without a package";
            return false;
        }

        if (!package.TryGetProperty("path", out JsonElement path) || path.ValueKind != JsonValueKind.String
            || !string.Equals(path.GetString(), PackagePath(version), StringComparison.Ordinal))
        {
            error = $"the manifest's package path is not {PackagePath(version)}";
            return false;
        }

        if (!TryInt64(package, "size", out long size))
        {
            error = "the manifest's package size is not a decimal integer of at least 1";
            return false;
        }

        if (!package.TryGetProperty("sha256", out JsonElement shaElement) || shaElement.ValueKind != JsonValueKind.String
            || shaElement.GetString() is not { Length: 64 } shaText || !IsLowerHex(shaText))
        {
            error = "the manifest's package sha256 is not 64 lower-case hexadecimal digits";
            return false;
        }

        if (!root.TryGetProperty("publishedAt", out JsonElement publishedElement) || publishedElement.ValueKind != JsonValueKind.String
            || !DateTime.TryParseExact(
                publishedElement.GetString(),
                TimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out DateTime publishedAt))
        {
            error = "the manifest's publishedAt is not a UTC time with milliseconds (yyyy-MM-ddTHH:mm:ss.fffZ)";
            return false;
        }

        offer = new ReleaseDescription(version, size, Convert.FromHexString(shaText), DateTime.SpecifyKind(publishedAt, DateTimeKind.Utc));
        error = null;
        return true;
    }

    private static bool Expect(JsonElement root, string name, string expected, [NotNullWhen(false)] out string? error)
    {
        if (root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            && string.Equals(element.GetString(), expected, StringComparison.Ordinal))
        {
            error = null;
            return true;
        }

        error = $"the manifest's {name} is not {expected}";
        return false;
    }

    /// <summary>An int64 written as a decimal string without sign or leading zero, at least 1.</summary>
    private static bool TryInt64(JsonElement parent, string name, out long value)
    {
        value = 0;
        return parent.TryGetProperty(name, out JsonElement element)
            && element.ValueKind == JsonValueKind.String
            && TryPositiveInt64(element.GetString(), out value);
    }

    /// <summary>Parses a decimal from 1 to <see cref="long.MaxValue"/>, without sign, space or leading zero.</summary>
    public static bool TryPositiveInt64(string? text, out long value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text) || text[0] == '0' || text.Length > 19)
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= 1;
    }

    private static bool IsLowerHex(string text)
    {
        foreach (char c in text)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}
