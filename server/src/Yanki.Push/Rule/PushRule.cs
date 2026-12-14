using Yanki.Core.Domain;

namespace Yanki.Push.Rule;

/// <summary>
/// M5 (T15 a): who a new message reaches, as docs/protocol.md "Push kuralı (T15 a)" tabulates it. Pure. The sender is
/// never a recipient (the read leaves them out); a call card, a system notice and a deleted message reach nobody (the
/// read leaves them out too). A ringing call and a missed call have rules of their own (<see cref="PushRuleEngine"/>).
/// </summary>
internal static class PushRule
{
    /// <summary>
    /// Whether a member is told of a new message: never when muted or at <see cref="NotifyLevel.None"/>; in a DM or a
    /// group at <see cref="NotifyLevel.All"/>, or at <see cref="NotifyLevel.Mentions"/> when mentioned or everyone is
    /// called; in a channel when mentioned, or when everyone is called and the level is <see cref="NotifyLevel.All"/>.
    /// </summary>
    public static bool MessageReaches(ConversationType type, NotifyLevel level, bool muted, bool mentioned, bool everyone)
    {
        if (muted || level == NotifyLevel.None)
        {
            return false;
        }

        return type == ConversationType.Channel
            ? mentioned || (everyone && level == NotifyLevel.All)
            : level == NotifyLevel.All || mentioned || everyone;
    }

    /// <summary>
    /// Whether a missed call is told to the person (docs/protocol.md: muted no, <c>notifyLevel</c> <c>none</c> no). A ring
    /// is told whatever these say (P16).
    /// </summary>
    public static bool MissedCallReaches(NotifyLevel level, bool muted) => !muted && level != NotifyLevel.None;

    /// <summary>
    /// The stored mention list (docs/data-model.md "Mention listesi"): a flag byte (bit 0 = everyone) and up to 20 user
    /// ids in SQL Server's <c>uniqueidentifier</c> byte layout (<see cref="Guid.ToByteArray()"/>).
    /// </summary>
    public static bool Mentions(byte[]? stored, Guid userId, out bool everyone)
    {
        everyone = false;
        if (stored is not { Length: > 0 })
        {
            return false;
        }

        everyone = (stored[0] & 1) != 0;
        for (int offset = 1; offset + 16 <= stored.Length; offset += 16)
        {
            if (new Guid(stored.AsSpan(offset, 16)) == userId)
            {
                return true;
            }
        }

        return false;
    }
}
