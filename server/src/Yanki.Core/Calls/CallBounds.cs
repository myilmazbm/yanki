namespace Yanki.Core.Calls;

/// <summary>
/// M5: the bounds of the call schema that the wire does not know. Every bound a client sees, sends or is announced (the
/// ring length, the ring limit, the participant limit, the link secret, a media node's name, LiveKit's ids) is
/// <see cref="CallContract"/>'s and nowhere else (one place for a bound, the lead's decision at the end of wave 0); the
/// settings' validation and the schema refer to those constants.
/// </summary>
public static class CallBounds
{
    /// <summary>
    /// The <c>calls.title</c> column, in UTF-16 units: a meeting's title is bounded like a group conversation's name
    /// (<c>Yanki:Chat:MaxGroupTitleLength</c> code points, a setting of at most 1,000, so at most 2,000 UTF-16 units). The
    /// request's bound is the setting's (the route answers <c>422 limit_exceeded</c>); this is only the column's width.
    /// </summary>
    public const int TitleMaxUnits = 2_000;
}
