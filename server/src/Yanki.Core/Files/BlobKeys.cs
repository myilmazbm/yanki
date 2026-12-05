using System.Globalization;
using Yanki.Core.Ids;

namespace Yanki.Core.Files;

/// <summary>
/// The only way keys are made (M4 plan T8: a key never carries a name a user gave). A key is a relative path of
/// lower-case ASCII segments separated by <c>/</c>, under one of three areas:
/// <list type="bullet">
/// <item><c>tmp/{id:N}</c>: the temporary object of an upload session.</item>
/// <item><c>files/{yyyy}/{MM}/{id:N}</c>: a completed attachment; the month is the UUIDv7's own time, so a sweeper can
/// list one month at a time and no folder grows without bound.</item>
/// <item><c>probe/{name}</c>: the share check's throw-away objects.</item>
/// </list>
/// </summary>
public static class BlobKeys
{
    /// <summary>Prefix of every temporary object.</summary>
    public const string TemporaryPrefix = "tmp/";

    /// <summary>Prefix of every completed attachment.</summary>
    public const string FinalPrefix = "files/";

    /// <summary>Prefix of the share check's objects.</summary>
    public const string ProbePrefix = "probe/";

    /// <summary>Longest valid key.</summary>
    public const int MaxLength = 200;

    /// <summary>The temporary object of upload session <paramref name="sessionId"/>.</summary>
    public static string Temporary(Guid sessionId) => TemporaryPrefix + sessionId.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>
    /// The final key of attachment <paramref name="attachmentId"/> (a UUIDv7: its time picks the month folder).
    /// </summary>
    /// <exception cref="ArgumentException">The id is not a UUIDv7.</exception>
    public static string Final(Guid attachmentId)
    {
        if (attachmentId.Version != 7)
        {
            throw new ArgumentException("An attachment id is a UUIDv7.", nameof(attachmentId));
        }

        DateTimeOffset time = UuidV7.TimeOf(attachmentId);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{FinalPrefix}{time.Year:D4}/{time.Month:D2}/{attachmentId:N}");
    }

    /// <summary>The prefix of the final keys of one month (for a sweeper's listing).</summary>
    public static string FinalMonthPrefix(int year, int month)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(year, 2000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(year, 9999);
        ArgumentOutOfRangeException.ThrowIfLessThan(month, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(month, 12);
        return string.Create(CultureInfo.InvariantCulture, $"{FinalPrefix}{year:D4}/{month:D2}/");
    }

    /// <summary>A fresh probe key.</summary>
    public static string Probe() => ProbePrefix + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    /// <summary>
    /// True when <paramref name="key"/> is a key this class could have made: an area prefix, then segments of
    /// <c>[a-z0-9_-]</c> (a <c>.</c> only inside a segment), no empty, <c>.</c> or <c>..</c> segment, at most
    /// <see cref="MaxLength"/> characters.
    /// </summary>
    public static bool IsValid(string? key) => IsValidPath(key, allowTrailingSlash: false);

    /// <summary>True when <paramref name="prefix"/> is a valid listing prefix: an area prefix and whole segments, ending in <c>/</c>.</summary>
    public static bool IsValidPrefix(string? prefix) => IsValidPath(prefix, allowTrailingSlash: true);

    private static bool IsValidPath(string? value, bool allowTrailingSlash)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        if (!value.StartsWith(TemporaryPrefix, StringComparison.Ordinal)
            && !value.StartsWith(FinalPrefix, StringComparison.Ordinal)
            && !value.StartsWith(ProbePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (allowTrailingSlash != value.EndsWith('/'))
        {
            return false;
        }

        string trimmed = allowTrailingSlash ? value[..^1] : value;
        foreach (string segment in trimmed.Split('/'))
        {
            if (segment.Length == 0 || segment[0] == '.' || segment[^1] == '.')
            {
                return false;
            }

            foreach (char c in segment)
            {
                if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.'))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
