using System.Globalization;
using System.Text.Json;
using Yanki.Core.Files;

namespace Yanki.Files.Uploads;

/// <summary>
/// The format step of an open (docs/protocol.md "Açma sırası", the <c>400</c>): a JSON object in exactly one of the two
/// forms, the name, type and placeholder rules (T10), both dimensions or none, an integer size of at least 1, a
/// thumbnail's type among the three images. Properties of neither form are ignored, as on the other chat routes; a
/// property of the other form is not. A JSON <c>null</c> counts as absent.
/// </summary>
public static class OpenUploadParser
{
    private static readonly string[] FileOnly = ["conversationId", "name", "width", "height", "placeholder"];

    /// <summary>Parses <paramref name="body"/>; false for every <c>400</c> of the format step.</summary>
    public static bool TryParse(JsonElement body, [NotNullWhen(true)] out OpenUpload? request)
    {
        request = null;
        if (body.ValueKind != JsonValueKind.Object
            || !TryGetString(body, "mediaType", out string? mediaType)
            || !FileContract.IsValidMediaType(mediaType)
            || !TryGetSize(body, out long size))
        {
            return false;
        }

        if (Present(body, "previewOf"))
        {
            // Thumbnail form: previewOf, mediaType and size only.
            if (FileOnly.Any(name => Present(body, name))
                || !TryGetId(body, "previewOf", out Guid previewOf)
                || !FileContract.ThumbnailMediaTypes.Contains(mediaType))
            {
                return false;
            }

            request = new OpenUpload(mediaType, size, ConversationId: null, Name: null, Width: null, Height: null, Placeholder: null, previewOf);
            return true;
        }

        if (!TryGetId(body, "conversationId", out Guid conversationId)
            || !TryGetString(body, "name", out string? name)
            || !FileContract.IsValidName(name)
            || !TryGetOptionalDimension(body, "width", out int? width)
            || !TryGetOptionalDimension(body, "height", out int? height)
            || !FileContract.AreValidImageDimensions(width, height)
            || !TryGetOptionalString(body, "placeholder", out string? placeholder)
            || (placeholder is not null && !FileContract.IsValidPlaceholder(placeholder)))
        {
            return false;
        }

        request = new OpenUpload(mediaType, size, conversationId, name, width, height, placeholder, PreviewOf: null);
        return true;
    }

    private static bool Present(JsonElement body, string name) =>
        body.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null;

    private static bool TryGetString(JsonElement body, string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (!body.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return value is not null;
    }

    private static bool TryGetOptionalString(JsonElement body, string name, out string? value)
    {
        value = null;
        if (!Present(body, name))
        {
            return true;
        }

        return TryGetString(body, name, out value);
    }

    /// <summary>A canonical, non-zero UUID (the chat API's id rule).</summary>
    private static bool TryGetId(JsonElement body, string name, out Guid id)
    {
        id = Guid.Empty;
        return TryGetString(body, name, out string? text) && Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;
    }

    /// <summary>An int64 written as a JSON integer or as a string of decimal digits (the API's int64 rule), at least 1.</summary>
    private static bool TryGetSize(JsonElement body, out long size)
    {
        size = 0;
        if (!body.TryGetProperty("size", out JsonElement element))
        {
            return false;
        }

        bool parsed = element.ValueKind switch
        {
            JsonValueKind.Number => element.TryGetInt64(out size),
            JsonValueKind.String => long.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out size),
            _ => false,
        };
        return parsed && size >= 1;
    }

    private static bool TryGetOptionalDimension(JsonElement body, string name, out int? value)
    {
        value = null;
        if (!Present(body, name))
        {
            return true;
        }

        JsonElement element = body.GetProperty(name);
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int number))
        {
            return false;
        }

        value = number;
        return true;
    }
}
