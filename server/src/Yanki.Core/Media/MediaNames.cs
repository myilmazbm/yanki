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
}
