using Yanki.Core.Configuration;
using Yanki.Core.Files;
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
/// <para><b>M4 (T10), a file message.</b> Its attachments take <see cref="AttachmentUnits"/> of the same bound: the write
/// batch adds <c>AttachmentUnits(n)</c> for the message's <c>n</c> attachments to the units it measures, and the send's
/// step 2 adds <see cref="AttachmentListBytes"/> of its <c>n</c> ids to the bytes it bounds. Send, edit, reaction and the
/// scan result's write measure with this one formula; a message without attachments measures exactly as in M3 (no
/// attachment term), so a node with a small <c>MaxFrameBytes</c> keeps its text edits.</para>
/// <para><b>M4, the attachment term.</b> <c>64 + n·(256 + 6·name + type + placeholder)</c> with the bounds of
/// <see cref="FileContract"/>: the name may hold any character (6 bytes per unit escaped), the media type and the
/// placeholder only ASCII characters counted at 1 byte (<see cref="AttachmentBytes"/>); 256 bytes hold the id, the size, the dimensions, the state, the flag and
/// every key. Ten attachments: 10,264 bytes (docs/m4-plan.md T10: the worst message is 65,168 ≤ 65,536 bytes). The term
/// holds only while the alphabets hold; the unit test builds the largest record with each alphabet's costliest
/// character.</para>
/// <para><b>What the SQL side measures.</b> <c>units = body units + metadata units</c> in UTF-16 code units of the state
/// after the write: for an edit the new body's <c>string.Length</c> (a parameter) plus
/// <c>ISNULL(DATALENGTH(metadata), 0) / 2</c> of the stored <c>nvarchar</c>; for a reaction
/// <c>ISNULL(DATALENGTH(body), 0) / 2 + ISNULL(DATALENGTH(metadata), 0) / 2</c>. The write is refused
/// (<c>TooLarge</c>, no rev spent) when <c>units &gt; MaxTextUnits</c>. Nothing else is measured in SQL.</para>
/// <para><b>M5 (T10), a call message.</b> Its card takes <see cref="CallCardUnits"/> of the same bound, a constant term
/// (<see cref="CallCardBytes"/>); on the wire the message has no body, metadata or attachments, so a reaction on it always
/// fits at the defaults. The card is stored in the message's <c>metadata</c> column (<see cref="Calls.CallCardForm"/>),
/// whose shortest text is at least <see cref="CallCardUnits"/> units: the SQL side's "body units + metadata units"
/// therefore already counts the card's term, with no change to the batches.</para>
/// <para>The bound is an upper bound, not an exact encoding: a state it refuses could in a rare case have fit. With the
/// defaults (body 4,000 units, metadata 4,096 bytes, 20 mentions, 20 emojis, 64 KiB frames) no state reaches it; only a
/// raised metadata limit or a lowered frame limit can (M4: with ten attachments at their worst the bound still holds
/// body plus metadata at their limits at 64 KiB). A wire mapping that grows the encoded message (m3-hub's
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
    /// M4 (T10): one attachment at its worst: 256 bytes of id, size, width, height, state, preview flag and keys, the
    /// name at <see cref="FileContract.MaxNameLength"/> units of 6 bytes, the media type at
    /// <see cref="FileContract.MaxMediaTypeLength"/> and the placeholder at <see cref="FileContract.MaxPlaceholderLength"/>
    /// characters of 1 byte (the files study measured the wire's encoder on both alphabets; the unit test builds the record
    /// with each alphabet's costliest character as the encoder writes it and holds it to this bound).
    /// </summary>
    public const int AttachmentBytes =
        256 + (FileContract.MaxNameLength * MaxEscapedBytesPerUnit) + FileContract.MaxMediaTypeLength + FileContract.MaxPlaceholderLength;

    /// <summary>M4 (T10): the attachment list of <paramref name="count"/> attachments at its worst; 0 when there is none (the field is absent).</summary>
    public static long AttachmentListBytes(int count) =>
        count <= 0 ? 0 : 64L + ((long)count * AttachmentBytes);

    /// <summary>
    /// M4 (T10): what <paramref name="count"/> attachments take from <see cref="MaxTextUnits"/>, in units
    /// (<see cref="AttachmentListBytes"/> over <see cref="MaxEscapedBytesPerUnit"/>, rounded up). A file message fits when
    /// its body plus metadata units plus this stay at or below the bound; 0 for a message without attachments.
    /// </summary>
    public static int AttachmentUnits(int count) =>
        (int)((AttachmentListBytes(count) + MaxEscapedBytesPerUnit - 1) / MaxEscapedBytesPerUnit);

    /// <summary>
    /// M5 (T10): the call card of a <c>MESSAGE_KIND_CALL</c> message at its worst: 256 bytes hold the key <c>call</c>, the
    /// call's id, the longest kind and outcome names, the latest start instant with nine fractional digits, the largest
    /// duration and every inner key (the unit test encodes the worst card with the wire's encoder and holds it to this
    /// bound). A call message has no body, no metadata and no attachments, so this is its only term beside M3's.
    /// </summary>
    public const int CallCardBytes = 256;

    /// <summary>
    /// M5 (T10): what a call card takes from <see cref="MaxTextUnits"/>, in units (<see cref="CallCardBytes"/> over
    /// <see cref="MaxEscapedBytesPerUnit"/>, rounded up); 0 for any other message. This is the floor the card's stored
    /// form (<see cref="Calls.CallCardForm.MinLength"/>, in the message's <c>metadata</c>) must meet, not a term to add:
    /// the SQL side's "body units + metadata units" already counts the card through its stored form, and the edit and
    /// reaction batches add nothing for a card.
    /// </summary>
    public static int CallCardUnits(bool hasCard) =>
        hasCard ? (CallCardBytes + MaxEscapedBytesPerUnit - 1) / MaxEscapedBytesPerUnit : 0;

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
