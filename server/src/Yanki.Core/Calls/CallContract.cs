using System.Buffers.Text;

namespace Yanki.Core.Calls;

/// <summary>
/// M5 (docs/protocol.md "M5: aramalar, toplantılar, push"; docs/m5-plan.md T1, T3, T5, T6, T9, T10, K8): the constants of
/// the call contract and the pure checks of its client-made values, one home for the call routes (m5-calls,
/// m5-meetings), the jobs (m5-calls-jobs), the media integration (m5-livekit, m5-media-proxy), the settings' validation
/// (m5-schema) and their tests. Names, sets and bounds follow the shared vocabulary of wave 0; a changed bound is a
/// contract change. Pure; no I/O.
/// </summary>
public static class CallContract
{
    /// <summary>The ring length when the setting is absent (T3): 30 s.</summary>
    public const int DefaultRingSeconds = 30;

    /// <summary>The shortest ring length the setting allows.</summary>
    public const int MinRingSeconds = 10;

    /// <summary>The longest ring length the setting allows.</summary>
    public const int MaxRingSeconds = 120;

    /// <summary>
    /// The ring limit when the setting is absent (K8): a call rings (start mode <see cref="ModeRing"/>) in a 1:1
    /// conversation and in a group of at most this many members.
    /// </summary>
    public const int DefaultRingMaxMembers = 8;

    /// <summary>The smallest ring limit the setting allows (a group of two rings like a 1:1).</summary>
    public const int MinRingMaxMembers = 2;

    /// <summary>The largest ring limit the setting allows.</summary>
    public const int MaxRingMaxMembers = 50;

    /// <summary>The participant limit of a call or meeting when the setting is absent (T9; until Spike A says otherwise).</summary>
    public const int DefaultMaxParticipants = 50;

    /// <summary>The smallest participant limit the setting allows.</summary>
    public const int MinMaxParticipants = 2;

    /// <summary>The largest participant limit the setting allows.</summary>
    public const int MaxMaxParticipants = 500;

    /// <summary>
    /// The longest interval between two announcements of a call to the participants whose rows ring (T1 d): while a row
    /// rings (a ringing call, or an active group call whose other members still ring) the server announces the call again
    /// to them at least this often, so the other side rings even when the node that published the start died after its
    /// write.
    /// </summary>
    public const int MaxReannounceSeconds = 5;

    /// <summary>Most characters of a media node's name (T6): <c>a-z</c>, <c>0-9</c> and <c>-</c>; also a path segment of the signalling address.</summary>
    public const int MaxMediaNodeNameLength = 32;

    /// <summary>Most characters of an id LiveKit gives (a room id, a participant session id): opaque ASCII.</summary>
    public const int MaxLiveKitIdLength = 64;

    /// <summary>Bytes of a link meeting's secret (T9, P4): random, carried in the link in base64url.</summary>
    public const int LinkSecretBytes = 32;

    /// <summary>Characters of the secret's text: base64url of <see cref="LinkSecretBytes"/> bytes, without padding.</summary>
    public const int LinkSecretLength = 43;

    /// <summary>The start mode that rings (K8, P3).</summary>
    public const string ModeRing = "ring";

    /// <summary>The start mode that opens a meeting (K8, P3).</summary>
    public const string ModeMeeting = "meeting";

    /// <summary>
    /// Default rate of the per-user start bucket (T3: starting a call has a bucket of its own): starts per minute. The
    /// setting is <c>Yanki:Media:CallStartsPerMinute</c> (<c>MediaOptions</c>).
    /// </summary>
    public const double DefaultStartsPerMinute = 10;

    /// <summary>Default burst of the per-user start bucket (<c>Yanki:Media:CallStartBurst</c>).</summary>
    public const int DefaultStartBurst = 5;

    /// <summary>
    /// Default rate of the per-user bucket of the other call writes (accept, decline, cancel, leave, end, join, locate, the
    /// host controls): per second. The setting is <c>Yanki:Media:CallRequestsPerSecond</c>.
    /// </summary>
    public const double DefaultCallRequestsPerSecond = 5;

    /// <summary>Default burst of the per-user call request bucket (<c>Yanki:Media:CallRequestBurst</c>).</summary>
    public const int DefaultCallRequestBurst = 20;

    /// <summary>
    /// Whether <paramref name="name"/> is a media node's name (T6): 1 to <see cref="MaxMediaNodeNameLength"/> characters of
    /// <c>a-z</c>, <c>0-9</c> and <c>-</c>.
    /// </summary>
    public static bool IsMediaNodeName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxMediaNodeNameLength)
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

    /// <summary>Whether <paramref name="id"/> is an id LiveKit gives: 1 to <see cref="MaxLiveKitIdLength"/> printable ASCII characters.</summary>
    public static bool IsLiveKitId([NotNullWhen(true)] string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > MaxLiveKitIdLength)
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

    /// <summary>
    /// Decodes a link meeting's secret as a client sent it: exactly <see cref="LinkSecretLength"/> base64url characters
    /// without padding, <see cref="LinkSecretBytes"/> bytes. False for anything else (the route answers as for a wrong
    /// secret: <c>404</c>). The comparison with the stored secret is the caller's, in constant time.
    /// </summary>
    public static bool TryDecodeLinkSecret(string? text, out byte[] secret)
    {
        secret = [];
        if (text is null || text.Length != LinkSecretLength)
        {
            return false;
        }

        byte[] bytes = new byte[LinkSecretBytes];
        if (Base64Url.DecodeFromChars(text, bytes, out int consumed, out int written) != System.Buffers.OperationStatus.Done
            || consumed != LinkSecretLength
            || written != LinkSecretBytes)
        {
            return false;
        }

        secret = bytes;
        return true;
    }
}
