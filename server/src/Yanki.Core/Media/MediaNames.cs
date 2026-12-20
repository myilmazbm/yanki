using System.Globalization;
using Yanki.Core.Domain;

namespace Yanki.Core.Media;

/// <summary>
/// M5 (T5): the LiveKit room name of a call. The bounds and checks of media placement (a media node's name, LiveKit's
/// room and session ids) are <see cref="Calls.CallContract"/>'s: <see cref="Calls.CallContract.IsMediaNodeName"/>,
/// <see cref="Calls.CallContract.IsLiveKitId"/>, <see cref="Calls.CallContract.MaxMediaNodeNameLength"/> and
/// <see cref="Calls.CallContract.MaxLiveKitIdLength"/> (one place for a bound).
/// </summary>
public static class MediaNames
{
    /// <summary>The LiveKit room name of a call: its id in canonical text form (lower case, <c>D</c> format; T5).</summary>
    public static string RoomName(Guid callId) => callId.ToString("D");

    /// <summary>
    /// P50, P53: what a participant's metadata says after their role changed: the role's name as the HTTP API spells it
    /// (<c>host</c>, <c>cohost</c>, <c>participant</c>, <c>viewer</c>), a colon and the call's version at the change (for
    /// example <c>cohost:41</c>), and nothing else. Every write is a change (the version rises with every write of the
    /// call), so the library reports each one even when LiveKit already holds the same role from a write that arrived out
    /// of order. Never empty (LiveKit leaves the metadata as it is for an empty value). The page never reads the value: a
    /// change of it only means "read the call".
    /// </summary>
    public static string RoleSignal(CallParticipantRole role, long version)
    {
        string name = role switch
        {
            CallParticipantRole.Host => "host",
            CallParticipantRole.Cohost => "cohost",
            CallParticipantRole.Viewer => "viewer",
            _ => "participant",
        };
        return string.Create(CultureInfo.InvariantCulture, $"{name}:{version}");
    }
}
