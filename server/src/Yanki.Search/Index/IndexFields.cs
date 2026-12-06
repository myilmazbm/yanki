using System.Buffers.Binary;
using System.Globalization;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Util;
using Yanki.Core.Search;

namespace Yanki.Search.Index;

/// <summary>
/// The fields of one indexed message (docs/m3-measurements.md §1.9 item 2) and their conversions. Doc ids follow
/// the order of addition, which the feed and the rebuild keep close to time order (P18 (e)); nothing relies on it
/// being exact (<see cref="LeafTimeInfo"/>).
/// </summary>
/// <remarks>
/// Index format 4 (P20 (dz), (eg), (er), (es); m3-search-speed: the <see cref="Sender"/> term): every seq of a conversation the index was fed has exactly one live
/// document. A deleted message is a <see cref="CreatePlaceholder">placeholder</see>: the key, the conversation (term and
/// halves), the seq, the time, the id halves and <see cref="Placeholder"/> = 1; no text field, no stored body, no parent,
/// no sender (neither term nor values). A seq the repair found no row for is a <see cref="SeqPlaceholder">seq placeholder</see>: the same
/// fields under a key derived from the conversation and the seq, <see cref="Placeholder"/> = 2. Neither matches text or
/// is ever a result; they are there to be counted. Text fields carry no norms (nothing scores).
/// Index format 5 (m4-search-files): a file message's attachment names are further values of <see cref="Exact"/> and
/// <see cref="Stem"/> after the body, each twice: cut into words by <see cref="Analysis.TextAnalysis.NameWords"/>, then
/// uncut (left out when the cut changed nothing), every value <see cref="Analysis.TextAnalysis.ValueGap"/> positions from
/// the next; its attachments are stored (<see cref="Files"/>), and it holds the term <see cref="FileTerm"/> in
/// <see cref="HasFile"/>.
/// </remarks>
internal static class IndexFields
{
    /// <summary>The message id, 32 lower-case hex digits: the update and delete key. Indexed, not stored.</summary>
    public const string Id = "id";

    /// <summary>The exact (lower-cased, folded) body tokens, with positions. Indexed, not stored.</summary>
    public const string Exact = "x";

    /// <summary>The stemmed body tokens, with positions (same positions as <see cref="Exact"/>). Indexed, not stored.</summary>
    public const string Stem = "s";

    /// <summary>The conversation id as a term (32 hex digits), walked by the filter-driven and conversation-driven forms.</summary>
    public const string Conversation = "c";

    /// <summary>
    /// The sender id as a term (32 hex digits; index format 4, m3-search-speed): <c>from</c>'s postings, so a sender filter
    /// can lead a walk instead of being checked document by document. Documents only (no frequencies, no positions), not
    /// stored; absent on placeholders.
    /// </summary>
    public const string Sender = "u";

    /// <summary>The raw body, stored: snippets come from it (T10).</summary>
    public const string Body = "body";

    /// <summary>
    /// M4 (index format 5): <see cref="FileTerm"/> on a message with attachments, absent elsewhere: <c>has=file</c>'s
    /// postings, so the filter can lead a walk like <c>from</c> (<see cref="Sender"/>). Documents only, not stored.
    /// </summary>
    public const string HasFile = "k";

    /// <summary>The one term of <see cref="HasFile"/>.</summary>
    public const string FileTerm = "file";

    /// <summary>
    /// M4 (index format 5): one stored value per attachment, in position order: size, media type and name separated by
    /// a line feed (the name last, so it is read whole). The hit carries them.
    /// </summary>
    public const string Files = "f";

    /// <summary>The thread root of a reply, stored as 16 bytes; absent on a root.</summary>
    public const string Parent = "p";

    /// <summary>Doc values: the conversation id's two halves (the authorization check's key).</summary>
    public const string ConversationHigh = "c_hi";

    /// <inheritdoc cref="ConversationHigh"/>
    public const string ConversationLow = "c_lo";

    /// <summary>Doc values: the message seq (the visibility frontier's key).</summary>
    public const string Seq = "seq";

    /// <summary>Doc values: the creation time in UTC ticks (order, <c>after</c>/<c>before</c>, the early stop).</summary>
    public const string Ticks = "t";

    /// <summary>Doc values: the sender id's two halves (<c>from</c>).</summary>
    public const string SenderHigh = "u_hi";

    /// <inheritdoc cref="SenderHigh"/>
    public const string SenderLow = "u_lo";

    /// <summary>Doc values: the message id's two halves (result order's last key, the cursor, the hit).</summary>
    public const string IdHigh = "i_hi";

    /// <inheritdoc cref="IdHigh"/>
    public const string IdLow = "i_lo";

    /// <summary>
    /// Doc values: 1 on a deleted message's placeholder, 2 on a seq placeholder; absent (read as 0) on a message. A segment
    /// with no placeholder has no such field: read it with <see cref="PlaceholderMarks"/>.
    /// </summary>
    public const string Placeholder = "ph";

    /// <summary><see cref="Placeholder"/>'s value on a seq placeholder.</summary>
    public const long SeqPlaceholderMark = 2;

    /// <summary>The stored fields a hit reads.</summary>
    public static readonly ISet<string> HitStoredFields = new HashSet<string>(StringComparer.Ordinal) { Body, Parent, Files };

    /// <summary>The text fields' type: tokenized with positions (phrases, K9), not stored, no norms (P20 (eg)).</summary>
    private static readonly FieldType TextType = CreateTextType();

    /// <summary>A segment's <see cref="Placeholder"/> values: not 0 marks a placeholder, 0 a message (also when the segment has none).</summary>
    public static NumericDocValues PlaceholderMarks(AtomicReader leaf)
    {
        ArgumentNullException.ThrowIfNull(leaf);
        return leaf.GetNumericDocValues(Placeholder) ?? DocValues.EMPTY_NUMERIC;
    }

    /// <summary>The index term of an id (<see cref="Id"/>, <see cref="Conversation"/>).</summary>
    public static string Hex(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>The update key of a message.</summary>
    public static Term IdTerm(Guid messageId) => new(Id, Hex(messageId));

    /// <summary>A conversation's term bytes.</summary>
    public static BytesRef ConversationTerm(Guid conversationId) => new(Hex(conversationId));

    /// <summary>The two 64-bit halves of an id (its 16 bytes as two little-endian numbers).</summary>
    public static (long High, long Low) Split(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return (BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]));
    }

    /// <summary>The id <see cref="Split"/> made.</summary>
    public static Guid Join(long high, long low)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, high);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], low);
        return new Guid(bytes);
    }

    /// <summary>UTC ticks of a stored time: a local time is converted, an unspecified one is taken as UTC.</summary>
    public static long UtcTicks(DateTime time) => time.Kind == DateTimeKind.Local ? time.ToUniversalTime().Ticks : time.Ticks;

    /// <summary>The Lucene document of a message.</summary>
    public static Document Create(SearchDocument message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string body = message.Body ?? string.Empty;
        (long convHigh, long convLow) = Split(message.ConversationId);
        (long senderHigh, long senderLow) = Split(message.SenderId);
        (long idHigh, long idLow) = Split(message.MessageId);
        var document = new Document
        {
            new StringField(Id, Hex(message.MessageId), Field.Store.NO),
            new StringField(Conversation, Hex(message.ConversationId), Field.Store.NO),
            new StringField(Sender, Hex(message.SenderId), Field.Store.NO),
            new Field(Exact, body, TextType),
            new Field(Stem, body, TextType),
            new StoredField(Body, body),
            new NumericDocValuesField(ConversationHigh, convHigh),
            new NumericDocValuesField(ConversationLow, convLow),
            new NumericDocValuesField(Seq, message.Seq),
            new NumericDocValuesField(Ticks, UtcTicks(message.CreatedAt)),
            new NumericDocValuesField(SenderHigh, senderHigh),
            new NumericDocValuesField(SenderLow, senderLow),
            new NumericDocValuesField(IdHigh, idHigh),
            new NumericDocValuesField(IdLow, idLow),
        };
        if (message.ParentId is Guid parent)
        {
            document.Add(new StoredField(Parent, parent.ToByteArray()));
        }

        if (message.Attachments is { Count: > 0 } attachments)
        {
            document.Add(new StringField(HasFile, FileTerm, Field.Store.NO));
            foreach (SearchAttachment attachment in attachments)
            {
                string name = attachment.Name ?? string.Empty;
                string words = Analysis.TextAnalysis.NameWords(name);
                document.Add(new Field(Exact, words, TextType));
                document.Add(new Field(Stem, words, TextType));
                if (!string.Equals(words, name, StringComparison.Ordinal))
                {
                    // The name uncut, as one more value: a query is not cut, so "rapor.pdf" or the whole name is one of
                    // its tokens (or their phrase) here; when the cut changed nothing, the cut value already is it.
                    document.Add(new Field(Exact, name, TextType));
                    document.Add(new Field(Stem, name, TextType));
                }

                document.Add(new StoredField(Files, EncodeFile(attachment)));
            }
        }

        return document;
    }

    /// <summary>A <see cref="Files"/> value.</summary>
    public static string EncodeFile(SearchAttachment attachment) =>
        string.Create(CultureInfo.InvariantCulture, $"{attachment.Size}\n{attachment.MediaType}\n{attachment.Name}");

    /// <summary>The attachment of a <see cref="Files"/> value; null when it does not parse (never written so).</summary>
    public static SearchAttachment? DecodeFile(string value)
    {
        string[] parts = value.Split('\n', 3);
        return parts.Length == 3 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long size)
            ? new SearchAttachment(parts[2], parts[1], size)
            : null;
    }

    /// <summary>
    /// The placeholder of a deleted message (P20 (dz)): it replaces the message's document by its key, so the old text
    /// leaves the live index at once (and the files by the deleted-text purge), while the seq keeps one document.
    /// </summary>
    public static Document CreatePlaceholder(SearchDeletion deletion)
    {
        (long convHigh, long convLow) = Split(deletion.ConversationId);
        (long idHigh, long idLow) = Split(deletion.MessageId);
        return new Document
        {
            new StringField(Id, Hex(deletion.MessageId), Field.Store.NO),
            new StringField(Conversation, Hex(deletion.ConversationId), Field.Store.NO),
            new NumericDocValuesField(ConversationHigh, convHigh),
            new NumericDocValuesField(ConversationLow, convLow),
            new NumericDocValuesField(Seq, deletion.Seq),
            new NumericDocValuesField(Ticks, UtcTicks(deletion.CreatedAt)),
            new NumericDocValuesField(IdHigh, idHigh),
            new NumericDocValuesField(IdLow, idLow),
            new NumericDocValuesField(Placeholder, IsSeqKey(deletion.MessageId) ? SeqPlaceholderMark : 1),
        };
    }

    /// <summary>
    /// The key of the seq placeholder of <paramref name="seq"/> in <paramref name="conversationId"/>: 16 bytes of
    /// SHA-256 over the pair, with the version nibble 8 (RFC 9562's custom version), so it never equals a message id (a
    /// UUIDv7) and the same pair always gives the same key (a repair that writes it again replaces it).
    /// </summary>
    public static Guid SeqKey(Guid conversationId, long seq)
    {
        Span<byte> input = stackalloc byte[24];
        conversationId.TryWriteBytes(input, bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(input[16..], seq);
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(input, hash);
        hash[6] = (byte)(0x80 | (hash[6] & 0x0F));
        hash[8] = (byte)(0x80 | (hash[8] & 0x3F));
        return new Guid(hash[..16], bigEndian: true);
    }

    /// <summary>Whether <paramref name="key"/> is a <see cref="SeqKey"/> (version 8), not a message id.</summary>
    public static bool IsSeqKey(Guid key)
    {
        Span<byte> bytes = stackalloc byte[16];
        key.TryWriteBytes(bytes, bigEndian: true, out _);
        return (bytes[6] >> 4) == 8;
    }

    /// <summary>
    /// The seq placeholder of <paramref name="seq"/> in <paramref name="conversationId"/> (P20 (es)), as the deletion
    /// that writes it: the repair writes one when it finds no row for a seq the feed knows was committed, so the
    /// one-document-per-seq invariant holds without a message id and the conversation's count can complete. Keyed by
    /// <see cref="SeqKey"/>; it stands at <paramref name="at"/> (when its gap was found) in the time order.
    /// </summary>
    public static SearchDeletion SeqPlaceholder(Guid conversationId, long seq, DateTime at) =>
        new(SeqKey(conversationId, seq), conversationId, seq, at);

    private static FieldType CreateTextType()
    {
        var type = new FieldType(TextField.TYPE_NOT_STORED) { OmitNorms = true };
        type.Freeze();
        return type;
    }
}
