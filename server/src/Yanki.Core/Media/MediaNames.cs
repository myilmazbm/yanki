namespace Yanki.Core.Media;

/// <summary>
/// M5 (m5-schema): the names and bounds of media placement (T5, T6; the shared vocabulary). The schema's columns, the
/// settings' validation and the stores take their sizes from here.
/// </summary>
public static class MediaNames
{
    /// <summary>A media node's name: 1 to this many characters of <c>a-z</c>, <c>0-9</c> and <c>-</c>.</summary>
    public const int NodeNameMaxLength = 32;

    /// <summary>LiveKit's room id and a participant's LiveKit session id: opaque ASCII, at most this many characters.</summary>
    public const int OpaqueIdMaxLength = 64;

    /// <summary>
    /// True when <paramref name="name"/> is a valid media node name: 1 to <see cref="NodeNameMaxLength"/> characters of
    /// <c>a-z</c>, <c>0-9</c> and <c>-</c>. The name is also a path segment of the signalling address, so nothing else
    /// is allowed (no upper case, no dot).
    /// </summary>
    public static bool IsValidNodeName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > NodeNameMaxLength)
        {
            return false;
        }

        foreach (char c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="id"/> is a valid opaque id (LiveKit's room id or participant session id): 1 to
    /// <see cref="OpaqueIdMaxLength"/> printable ASCII characters (0x21 to 0x7E).
    /// </summary>
    public static bool IsValidOpaqueId([NotNullWhen(true)] string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > OpaqueIdMaxLength)
        {
            return false;
        }

        foreach (char c in id)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The LiveKit room name of a call: its id in canonical text form (lower case, <c>D</c> format; T5).</summary>
    public static string RoomName(Guid callId) => callId.ToString("D");
}
