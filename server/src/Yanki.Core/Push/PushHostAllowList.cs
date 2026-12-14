namespace Yanki.Core.Push;

/// <summary>
/// M5 (T15 c): the allow-list of push hosts, checked on both sides: by the inner node before it sends and by the relay
/// before it forwards (<c>Yanki:Push:AllowedHosts</c>). An entry is a host suffix matched on whole labels:
/// <c>notify.windows.com</c> allows <c>notify.windows.com</c> and <c>db5p.notify.windows.com</c>, never
/// <c>evilnotify.windows.com</c>. A target is allowed only as <c>https</c> on port 443. Pure; one instance per settings
/// value. Neither the target nor the list is logged by this type.
/// </summary>
public sealed class PushHostAllowList
{
    private readonly string[] _suffixes;

    /// <summary>Builds the list. Every entry must pass <see cref="IsValidSuffix"/> (the settings' validation ensures it).</summary>
    /// <exception cref="ArgumentException">An entry is not a valid host suffix.</exception>
    public PushHostAllowList(IEnumerable<string> suffixes)
    {
        ArgumentNullException.ThrowIfNull(suffixes);
        var list = new List<string>();
        foreach (string suffix in suffixes)
        {
            if (!IsValidSuffix(suffix))
            {
                throw new ArgumentException("An allow-list entry is not a host suffix of whole labels.", nameof(suffixes));
            }

            list.Add(suffix.ToLowerInvariant());
        }

        _suffixes = [.. list];
    }

    /// <summary>The number of entries.</summary>
    public int Count => _suffixes.Length;

    /// <summary>
    /// The relay's refusal reasons that this check decides, or <see cref="PushRefusal.None"/> when
    /// <paramref name="target"/> may be sent to: <see cref="PushRefusal.NotHttps443"/> unless it is <c>https</c> on port
    /// 443 without user information; <see cref="PushRefusal.NotAllowed"/> unless its host matches an entry.
    /// </summary>
    public PushRefusal Check(Uri target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsAbsoluteUri || target.Scheme != Uri.UriSchemeHttps || target.Port != 443 || target.UserInfo.Length > 0)
        {
            return PushRefusal.NotHttps443;
        }

        return Matches(target.IdnHost) ? PushRefusal.None : PushRefusal.NotAllowed;
    }

    /// <summary>True when <paramref name="host"/> equals an entry or ends with <c>.</c> followed by one (whole labels, case-insensitive).</summary>
    public bool Matches(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        string name = host.TrimEnd('.').ToLowerInvariant();
        foreach (string suffix in _suffixes)
        {
            if (name.Length == suffix.Length
                ? string.Equals(name, suffix, StringComparison.Ordinal)
                : name.Length > suffix.Length &&
                  name[name.Length - suffix.Length - 1] == '.' &&
                  name.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="suffix"/> is a host suffix of whole labels: at least two labels separated by single
    /// dots, each 1 to 63 characters of letters, digits and <c>-</c>, not starting or ending with <c>-</c>; at most 253
    /// characters; no scheme, port, path, wildcard, leading or trailing dot. An IP address is not a suffix.
    /// </summary>
    public static bool IsValidSuffix([NotNullWhen(true)] string? suffix)
    {
        if (string.IsNullOrEmpty(suffix) || suffix.Length > 253)
        {
            return false;
        }

        string[] labels = suffix.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }

        foreach (string label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            foreach (char c in label)
            {
                if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'))
                {
                    return false;
                }
            }
        }

        // The last label of a host name is never all digits (that would be an IPv4 address).
        return !labels[^1].All(char.IsAsciiDigit);
    }
}
