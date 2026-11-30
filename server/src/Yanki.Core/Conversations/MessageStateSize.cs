using Yanki.Core.Configuration;
using Yanki.Core.Text;

namespace Yanki.Core.Conversations;

/// <summary>
/// M3 (docs/protocol.md "Düzenleme" step 11, "Reaksiyon" step 8): the one formula that turns <c>MaxFrameBytes</c> into
/// the bound the write batch checks under the lock, so that m3-chat (which computes the bound) and m3-message-data
/// (which compares the stored state with it) cannot convert differently. Pure; no I/O.
/// </summary>
/// <remarks>
/// <para><b>The formula.</b> An encoded <c>MessageChanged</c> (JSON or binary, any recipient) is at most
/// <see cref="EnvelopeBytes"/> (every id, number, time, flag and key of the message and the frame, the thread summary
/// included) plus <see cref="MaxEscapedBytesPerUnit"/> bytes per UTF-16 unit of body and metadata, plus the worst case
/// of the mention list (<see cref="MentionListBytes"/>) and of the reaction summary (<see cref="ReactionSummaryBytes"/>)
/// at the configured limits. The mention list and the summary are bounded by their limits, so only body and metadata
/// are left to measure: <see cref="MaxTextUnits"/> is the largest number of body plus metadata units whose event still
/// fits <c>MaxFrameBytes</c> whatever the list and the summary hold.</para>
/// <para><b>What the SQL side measures.</b> <c>units = body units + metadata units</c> in UTF-16 code units of the state
/// after the write: for an edit the new body's <c>string.Length</c> (a parameter) plus
/// <c>ISNULL(DATALENGTH(metadata), 0) / 2</c> of the stored <c>nvarchar</c>; for a reaction
/// <c>ISNULL(DATALENGTH(body), 0) / 2 + ISNULL(DATALENGTH(metadata), 0) / 2</c>. The write is refused
/// (<c>TooLarge</c>, no rev spent) when <c>units &gt; MaxTextUnits</c>. Nothing else is measured in SQL.</para>
/// <para>The bound is an upper bound, not an exact encoding: a state it refuses could in a rare case have fit. With the
/// defaults (body 4,000 units, metadata 4,096 bytes, 20 mentions, 20 emojis, 64 KiB frames) no state reaches it; only a
/// raised metadata limit or a lowered frame limit can. A wire mapping that grows the encoded message (m3-hub's
/// <c>ChatFrames</c>) must stay inside <see cref="EnvelopeBytes"/>; m3-hub pins that with the largest record.</para>
/// </remarks>
public static class MessageStateSize
{
    /// <summary>
    /// Upper bound of everything in an encoded <c>MessageChanged</c> except body, metadata, mention ids and reaction
    /// entries: M2's 1,024 bytes (<c>RequestRules</c>) plus the M3 scalars (parent id, kind, edit time, moderator flag,
    /// the thread summary, the keys of the mention list and the summary).
    /// </summary>
    public const int EnvelopeBytes = 1_536;

    /// <summary>Most bytes one UTF-16 unit takes inside a JSON string (<c>\uXXXX</c>).</summary>
    public const int MaxEscapedBytesPerUnit = 6;

    /// <summary>One id in a JSON array: 36 characters, two quotes, a comma, and room for a binary tag.</summary>
    public const int IdBytes = 42;

    /// <summary>One reaction entry without its emoji text and ids: braces, keys, the count with 20 digits.</summary>
    public const int ReactionEntryOverheadBytes = 64;

    /// <summary>The mention list at its worst: <paramref name="maxMentionsPerMessage"/> ids and the everyone flag.</summary>
    public static long MentionListBytes(int maxMentionsPerMessage) =>
        32L + ((long)IdBytes * Math.Max(0, maxMentionsPerMessage));

    /// <summary>
    /// The reaction summary at its worst: <paramref name="maxReactionsPerMessage"/> entries with the longest emoji of
    /// <see cref="EmojiSet"/>, escaped, and <see cref="ChatOptions.MaxReactionUsersPerSummary"/> ids over the summary.
    /// </summary>
    public static long ReactionSummaryBytes(int maxReactionsPerMessage) =>
        ((long)Math.Max(0, maxReactionsPerMessage) * (ReactionEntryOverheadBytes + ((long)EmojiSet.MaxLength * MaxEscapedBytesPerUnit)))
        + ((long)ChatOptions.MaxReactionUsersPerSummary * IdBytes);

    /// <summary>
    /// The bound the write batch checks (<c>MessageEditRequest.MaxTextUnits</c>, <c>ReactionWriteRequest.MaxTextUnits</c>):
    /// the most body plus metadata UTF-16 units whose <c>MessageChanged</c> fits <paramref name="maxFrameBytes"/>; 0
    /// when nothing fits.
    /// </summary>
    /// <param name="maxFrameBytes"><c>Yanki:Realtime:MaxFrameBytes</c>, carried in by the hub (<see cref="EditCommand.MaxFrameBytes"/>).</param>
    /// <param name="maxMentionsPerMessage"><see cref="ChatOptions.MaxMentionsPerMessage"/>.</param>
    /// <param name="maxReactionsPerMessage"><see cref="ChatOptions.MaxReactionsPerMessage"/>.</param>
    public static int MaxTextUnits(int maxFrameBytes, int maxMentionsPerMessage, int maxReactionsPerMessage)
    {
        long fixedBytes = EnvelopeBytes + MentionListBytes(maxMentionsPerMessage) + ReactionSummaryBytes(maxReactionsPerMessage);
        long units = (maxFrameBytes - fixedBytes) / MaxEscapedBytesPerUnit;
        return units <= 0 ? 0 : (int)Math.Min(units, int.MaxValue);
    }
}
