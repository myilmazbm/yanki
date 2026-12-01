using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yanki.Server.Endpoints.Ops;

/// <summary>
/// The server's second pass over a client error report (T11: no token, message body or personal data is stored). The
/// client keeps user content out; this pass removes what slips through anyway and bounds every field:
/// <list type="bullet">
/// <item>bearer and other authorization values, JWT-shaped strings and long opaque runs (tokens, cookies) become
/// <c>&lt;token&gt;</c>; canonical UUIDs (conversation and message ids) stay;</item>
/// <item>e-mail addresses and UPNs become <c>&lt;email&gt;</c>; URL query strings and fragments become <c>?&lt;query&gt;</c>;
/// the user part of profile paths (<c>C:\Users\…</c>, <c>/home/…</c>, <c>/Users/…</c>) becomes <c>&lt;user&gt;</c>;</item>
/// <item>control characters go (stacks keep their line breaks); text is cut to its column or limit;</item>
/// <item>the context object keeps only plain keys whose names do not suggest content or identity
/// (<see cref="DeniedKeyParts"/>), numbers, booleans and short scrubbed strings, at most three levels deep; a context
/// that is still too large is replaced by <c>{"truncated":true}</c>.</item>
/// </list>
/// Pure and thread-safe.
/// </summary>
internal static partial class ClientErrorScrubber
{
    /// <summary>The <c>client_errors.message</c> column.</summary>
    public const int MaxMessageLength = 1_024;

    /// <summary>The longest stored stack.</summary>
    public const int MaxStackLength = 8_192;

    /// <summary>The longest stored context (UTF-8 bytes of its JSON).</summary>
    public const int MaxContextBytes = 4_096;

    /// <summary>The longest string value kept in the context.</summary>
    public const int MaxContextString = 256;

    /// <summary>The <c>client_errors.app_version</c> column.</summary>
    public const int MaxAppVersionLength = 64;

    private const int MaxContextDepth = 3;
    private const int MaxContextItems = 32;
    private const string TruncatedContext = """{"truncated":true}""";
    private const string Unreadable = "<unreadable>";

    /// <summary>Context keys containing any of these (any case) are dropped with their value.</summary>
    internal static readonly string[] DeniedKeyParts =
    [
        "token", "password", "passwd", "secret", "cookie", "auth", "credential", "session", "key",
        "body", "text", "content", "draft", "html", "markdown",
        "name", "email", "mail", "upn", "user", "phone", "address", "query", "search", "url", "href", "path",
    ];

    /// <summary>A scrubbed message: never null, at most <see cref="MaxMessageLength"/> characters.</summary>
    public static string Message(string? text) => Text(text, MaxMessageLength, keepLineBreaks: false) ?? string.Empty;

    /// <summary>A scrubbed stack, null when empty.</summary>
    public static string? Stack(string? text) => Text(text, MaxStackLength, keepLineBreaks: true) is { Length: > 0 } stack ? stack : null;

    /// <summary>The app version when it is a plain version string (letters, digits, <c>.+-_</c>); null otherwise.</summary>
    public static string? AppVersion(string? text) =>
        text is { Length: > 0 and <= MaxAppVersionLength } && VersionPattern().IsMatch(text) ? text : null;

    /// <summary>Scrubs free text (see the class remarks) and cuts it to <paramref name="maxLength"/>.</summary>
    public static string? Text(string? text, int maxLength, bool keepLineBreaks)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        // Work on a bounded prefix: nothing past four times the limit can survive the cut anyway.
        string value = text.Length > maxLength * 4 ? text[..(maxLength * 4)] : text;
        try
        {
            value = AuthorizationPattern().Replace(value, "$1 <token>");
            value = JwtPattern().Replace(value, "<token>");
            value = UrlQueryPattern().Replace(value, "$1?<query>");
            value = EmailPattern().Replace(value, "<email>");
            value = ProfilePathPattern().Replace(value, "$1<user>");
            value = OpaqueRunPattern().Replace(value, static match => IsOpaque(match.Value) ? "<token>" : match.Value);
        }
        catch (RegexMatchTimeoutException)
        {
            // Text built to make the patterns slow is not kept at all.
            return Unreadable;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (char c in value)
        {
            if (builder.Length >= maxLength)
            {
                break;
            }

            if (!char.IsControl(c) || (keepLineBreaks && c is '\n' or '\t'))
            {
                builder.Append(c);
            }
            else if (c is '\r' or '\n' or '\t')
            {
                builder.Append(keepLineBreaks ? string.Empty : " ");
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The scrubbed context as JSON text: null when absent or JSON null; the caller has refused a context that is not
    /// an object.
    /// </summary>
    public static string? Context(JsonElement? context)
    {
        if (context is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteObject(writer, root, 1);
        }

        return buffer.WrittenCount <= MaxContextBytes ? Encoding.UTF8.GetString(buffer.WrittenSpan) : TruncatedContext;
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonElement element, int depth)
    {
        writer.WriteStartObject();
        int items = 0;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (items >= MaxContextItems)
            {
                break;
            }

            if (!KeyPattern().IsMatch(property.Name) || IsDeniedKey(property.Name) || !IsKept(property.Value, depth))
            {
                continue;
            }

            writer.WritePropertyName(property.Name);
            WriteValue(writer, property.Value, depth);
            items++;
        }

        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonElement value, int depth)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(writer, value, depth + 1);
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                int items = 0;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (items >= MaxContextItems)
                    {
                        break;
                    }

                    if (IsKept(item, depth))
                    {
                        WriteValue(writer, item, depth + 1);
                        items++;
                    }
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Text(value.GetString(), MaxContextString, keepLineBreaks: false));
                break;
            default:
                value.WriteTo(writer); // number, true, false, null
                break;
        }
    }

    private static bool IsKept(JsonElement value, int depth) =>
        value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) || depth < MaxContextDepth;

    private static bool IsDeniedKey(string key)
    {
        foreach (string part in DeniedKeyParts)
        {
            if (key.Contains(part, StringComparison.OrdinalIgnoreCase))
            {
                // Ids of conversations and messages are the context's purpose; "conversationId" contains no denied part.
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A long run that mixes letters and digits and is not a canonical UUID: a token, a cookie, a key. Long identifiers
    /// of code (letters only) and UUIDs stay.
    /// </summary>
    private static bool IsOpaque(string run)
    {
        if (run.Length == 36 && Guid.TryParseExact(run, "D", out _))
        {
            return false;
        }

        bool letter = false;
        bool digit = false;
        foreach (char c in run)
        {
            letter |= char.IsAsciiLetter(c);
            digit |= char.IsAsciiDigit(c);
        }

        return letter && digit;
    }

    [GeneratedRegex(@"\b(Bearer|Basic|Negotiate|NTLM|Token)\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex AuthorizationPattern();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]*)?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex JwtPattern();

    [GeneratedRegex(@"((?:https?|wss?)://[^\s?#""'<>]*)[?#][^\s""'<>]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex UrlQueryPattern();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"([A-Za-z]:[\\/]+(?:Users|Documents and Settings)[\\/]+|/home/|/Users/)[^\\/\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex ProfilePathPattern();

    [GeneratedRegex(@"[A-Za-z0-9+/_=-]{32,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex OpaqueRunPattern();

    [GeneratedRegex(@"^[0-9A-Za-z.+_-]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex KeyPattern();
}
