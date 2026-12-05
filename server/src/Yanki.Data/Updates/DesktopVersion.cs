using System.Globalization;

namespace Yanki.Data.Updates;

/// <summary>
/// A desktop release's version (docs/protocol.md "Güncellemeler (M4; T5, T6)"): <c>MAJOR.MINOR.BUILD</c> in decimal
/// without leading zeros, within the MSI bounds 0-255, 0-255, 0-65,535. Versions compare numerically. Its
/// <see cref="ToString"/> is the canonical text: the key of <c>desktop_releases</c> and the path segment of the package GET.
/// </summary>
public readonly record struct DesktopVersion(int Major, int Minor, int Build) : IComparable<DesktopVersion>
{
    /// <summary>The longest canonical text, <c>255.255.65535</c> (the column is <c>varchar(13)</c>).</summary>
    public const int MaxLength = 13;

    /// <summary>
    /// Parses the canonical text only: three decimal parts separated by dots, no sign, no space, no leading zero (a part
    /// that is zero is the single digit 0), each within its MSI bound.
    /// </summary>
    public static bool TryParse(string? text, out DesktopVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
        {
            return false;
        }

        string[] parts = text.Split('.');
        if (parts.Length != 3
            || !TryPart(parts[0], byte.MaxValue, out int major)
            || !TryPart(parts[1], byte.MaxValue, out int minor)
            || !TryPart(parts[2], ushort.MaxValue, out int build))
        {
            return false;
        }

        version = new DesktopVersion(major, minor, build);
        return true;
    }

    /// <inheritdoc />
    public int CompareTo(DesktopVersion other)
    {
        int byMajor = Major.CompareTo(other.Major);
        if (byMajor != 0)
        {
            return byMajor;
        }

        int byMinor = Minor.CompareTo(other.Minor);
        return byMinor != 0 ? byMinor : Build.CompareTo(other.Build);
    }

    public static bool operator <(DesktopVersion left, DesktopVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(DesktopVersion left, DesktopVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(DesktopVersion left, DesktopVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(DesktopVersion left, DesktopVersion right) => left.CompareTo(right) >= 0;

    /// <summary>The canonical text, e.g. <c>1.4.0</c>.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Build}");

    private static bool TryPart(string part, int max, out int value)
    {
        value = 0;
        if (part.Length == 0 || part.Length > 5 || (part.Length > 1 && part[0] == '0'))
        {
            return false;
        }

        foreach (char c in part)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            value = (value * 10) + (c - '0');
        }

        return value <= max;
    }
}
