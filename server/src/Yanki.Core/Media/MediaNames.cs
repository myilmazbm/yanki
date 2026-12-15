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
    /// P50: what a participant's metadata says after their role changed: the role's name as the HTTP API spells it
    /// (<c>host</c>, <c>cohost</c>, <c>participant</c>, <c>viewer</c>) and nothing else. Never empty (LiveKit leaves the
    /// metadata as it is for an empty value). The page treats a change of it only as "read the call".
    /// </summary>
    public static string RoleSignal(CallParticipantRole role) => role switch
    {
        CallParticipantRole.Host => "host",
        CallParticipantRole.Cohost => "cohost",
        CallParticipantRole.Viewer => "viewer",
        _ => "participant",
    };
}
