using Google.Protobuf;
using Yanki.Core.Configuration;
using Yanki.Core.Conversations;
using ScanStatus = Yanki.Core.Domain.ScanStatus;
using Yanki.Core.Files;
using Yanki.Core.Text;
using Yanki.Protocol.V1;
using Yanki.Realtime.Contracts;
using Yanki.Realtime.Protocol;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// M4 (T10): the attachment bounds keep the largest file message inside one frame. The worst message is the M3 worst
/// state (every field at its longest, the lists full, body plus metadata at the most units the formula allows) plus ten
/// attachments whose name, media type and placeholder are filled with the character of their alphabet that the wire's
/// encoder writes longest (measured here, not assumed). Also the three text rules and the part arithmetic of
/// <see cref="FileContract"/>.
/// </summary>
public sealed class FileContractTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>The 83 characters of blurhash's base83 alphabet.</summary>
    private const string Base83Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz#$%*+,-.:;=?@[]^_{|}~";

    private static readonly DateTime Latest = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_999);

    [Theory]
    [InlineData(65_536, 20, 20)]
    [InlineData(65_536, 50, 30)]
    [InlineData(32_768, 20, 20)]
    public void The_worst_file_message_fits_the_frame_through_the_one_formula(int maxFrameBytes, int maxMentions, int maxReactions)
    {
        AttachmentRecord[] attachments = [.. Enumerable.Range(0, FileContract.MaxAttachmentsPerMessage).Select(static _ => WorstAttachment())];

        // The attachment list alone stays inside its term.
        int listBytes = JsonLength(ChatFrames.Message(Message(string.Empty, 0, 0, attachments)))
            - JsonLength(ChatFrames.Message(Message(string.Empty, 0, 0, null)));
        long term = MessageStateSize.AttachmentListBytes(FileContract.MaxAttachmentsPerMessage);
        Assert.True(listBytes <= term, $"ten attachments took {listBytes} bytes, the term is {term}");

        // The whole worst message at the bound the write batches check: body plus metadata plus the attachments' units.
        int units = MessageStateSize.MaxTextUnits(maxFrameBytes, maxMentions, maxReactions)
            - MessageStateSize.AttachmentUnits(FileContract.MaxAttachmentsPerMessage);
        Assert.True(units > 0);
        int encoded = Encoded(Message(new string('\u0001', units), maxMentions, maxReactions, attachments));
        Assert.True(encoded <= maxFrameBytes, $"{encoded} > {maxFrameBytes}");
        output.WriteLine($"ten attachments {listBytes} B (term {term}); worst message {encoded} B of {maxFrameBytes}");
    }

    [Fact]
    public void The_defaults_leave_room_for_a_full_body_and_metadata_next_to_ten_attachments()
    {
        var chat = new ChatOptions();
        int units = MessageStateSize.MaxTextUnits(65_536, chat.MaxMentionsPerMessage, chat.MaxReactionsPerMessage)
            - MessageStateSize.AttachmentUnits(FileContract.MaxAttachmentsPerMessage);

        // docs/m4-plan.md T10: 10,264 bytes for ten attachments; none for a message without.
        Assert.Equal(10_264, MessageStateSize.AttachmentListBytes(FileContract.MaxAttachmentsPerMessage));
        Assert.Equal(0, MessageStateSize.AttachmentUnits(0));
        Assert.True(units >= chat.MaxBodyLength + chat.MaxMetadataBytes, $"bound {units}");
    }

    [Theory]
    [InlineData("rapor.pdf", true)]
    [InlineData("Çalışma planı – 2026 (son).xlsx", true)]
    [InlineData("<script>.txt", true)]
    [InlineData("pair \uD83D\uDE00.png", true)]
    [InlineData("", false)]
    [InlineData("a\u0000b", false)]
    [InlineData("tab\there", false)]
    [InlineData("del\u007F", false)]
    [InlineData("c1\u0085", false)]
    public void The_name_rule_allows_any_character_but_a_control_character_or_a_lone_surrogate(string name, bool valid)
    {
        Assert.Equal(valid, FileContract.IsValidName(name));
        Assert.False(FileContract.IsValidName("lone \uD83D.png"));
        Assert.False(FileContract.IsValidName("lone \uDE00.png"));
        Assert.False(FileContract.IsValidName("end \uD83D"));
        Assert.True(FileContract.IsValidName(new string('\u015F', FileContract.MaxNameLength)));
        Assert.False(FileContract.IsValidName(new string('a', FileContract.MaxNameLength + 1)));
    }

    [Theory]
    [InlineData("application/pdf", true)]
    [InlineData("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", true)]
    [InlineData("image/svg+xml", true)]
    [InlineData("a/b!#$&-^_.+", true)]
    [InlineData("Image/png", false)]
    [InlineData("image/png; charset=x", false)]
    [InlineData("image", false)]
    [InlineData("/png", false)]
    [InlineData("image/", false)]
    [InlineData("image/-png", false)]
    [InlineData("image/p<g", false)]
    [InlineData("image/png/x", false)]
    public void The_media_type_rule_is_rfc_6838_restricted_names_in_lower_case(string mediaType, bool valid)
    {
        Assert.Equal(valid, FileContract.IsValidMediaType(mediaType));
    }

    [Fact]
    public void The_placeholder_rule_is_the_blurhash_alphabet()
    {
        Assert.True(FileContract.IsValidPlaceholder("LEHV6nWB2yk8pyo0adR*.7kCMdnj"));
        Assert.True(FileContract.IsValidPlaceholder(Base83Alphabet[..FileContract.MaxPlaceholderLength]));
        Assert.True(FileContract.IsValidPlaceholder(Base83Alphabet[^FileContract.MaxPlaceholderLength..]));
        Assert.False(FileContract.IsValidPlaceholder(new string('A', FileContract.MaxPlaceholderLength + 1)));
        Assert.False(FileContract.IsValidPlaceholder(string.Empty));
        Assert.False(FileContract.IsValidPlaceholder("ab\"c"));
        Assert.False(FileContract.IsValidPlaceholder("ab<c"));
        Assert.False(FileContract.IsValidPlaceholder("ab\\c"));
    }

    [Theory]
    [InlineData("a.EXE", "exe")]
    [InlineData("a.exe. ", "exe")]
    [InlineData("arsiv.tar.gz", "gz")]
    [InlineData("README", "")]
    [InlineData(".bashrc", "bashrc")]
    public void The_extension_the_block_list_sees(string name, string extension)
    {
        Assert.Equal(extension, FileContract.Extension(name));
    }

    [Fact]
    public void Block_list_entries_allow_hyphen_and_underscore_after_the_first_character()
    {
        Assert.All(FileContract.DefaultBlockedExtensions, e => Assert.True(FileContract.IsValidBlockedExtension(e), e));
        Assert.True(FileContract.IsValidBlockedExtension(new string('a', FileContract.MaxBlockedExtensionLength)));
        Assert.False(FileContract.IsValidBlockedExtension(new string('a', FileContract.MaxBlockedExtensionLength + 1)));
        Assert.False(FileContract.IsValidBlockedExtension("-ms"));
        Assert.False(FileContract.IsValidBlockedExtension("tar.gz"));
        Assert.False(FileContract.IsValidBlockedExtension("EXE"));
        Assert.False(FileContract.IsValidBlockedExtension(string.Empty));
    }

    [Fact]
    public void Parts_are_8_mib_but_the_last()
    {
        Assert.Equal(1, FileContract.PartCount(1));
        Assert.Equal(1, FileContract.PartCount(FileContract.PartBytes));
        Assert.Equal(2, FileContract.PartCount(FileContract.PartBytes + 1L));
        Assert.Equal(13, FileContract.PartCount(FileContract.DefaultMaxFileBytes));
        Assert.Equal(256, FileContract.PartCount(FileContract.MaxConfigurableFileBytes));
        Assert.Equal(1, FileContract.PartLength(FileContract.PartBytes + 1L, 2));
        Assert.Equal(FileContract.PartBytes, FileContract.PartLength(FileContract.DefaultMaxFileBytes, 1));
        Assert.Equal(4 * 1024 * 1024, FileContract.PartLength(FileContract.DefaultMaxFileBytes, 13));
    }

    /// <summary>
    /// Every field at its worst: the largest numbers, both dimensions, a preview, a non-default state, and the three
    /// texts at their length bounds made of the costliest character of their alphabet as the encoder writes it.
    /// </summary>
    private static AttachmentRecord WorstAttachment()
    {
        // Names may hold anything but a control character or an unpaired surrogate: the costliest of a few escape classes
        // (HTML-sensitive ASCII, quote and backslash, the line and paragraph separators, a byte order mark, a soft hyphen,
        // a letter outside ASCII).
        char name = Costliest(['<', '>', '&', '\'', '"', '\\', '\u2028', '\u2029', '\uFEFF', '\u00AD', '\u015F']);
        char type = Costliest("!#$&-^_.+abcdefghijklmnopqrstuvwxyz0123456789".ToCharArray());
        char placeholder = Costliest(Base83Alphabet.ToCharArray());

        int half = (FileContract.MaxMediaTypeLength - 1) / 2;
        string mediaType = "a" + new string(type, half - 1) + "/a" + new string(type, FileContract.MaxMediaTypeLength - half - 2);
        var record = new AttachmentRecord(
            Guid.AllBitsSet,
            new string(name, FileContract.MaxNameLength),
            mediaType,
            long.MaxValue,
            FileContract.MaxImageDimension,
            FileContract.MaxImageDimension,
            new string(placeholder, FileContract.MaxPlaceholderLength),
            ScanStatus.Skipped,
            HasPreview: true);

        Assert.True(FileContract.IsValidName(record.Name));
        Assert.True(FileContract.IsValidMediaType(record.MediaType), record.MediaType);
        Assert.Equal(FileContract.MaxMediaTypeLength, record.MediaType.Length);
        Assert.True(FileContract.IsValidPlaceholder(record.Placeholder));
        return record;
    }

    /// <summary>The candidate whose run of 10 the wire's encoder writes longest.</summary>
    private static char Costliest(char[] candidates) =>
        candidates.MaxBy(static c => System.Text.Encoding.UTF8.GetByteCount(JsonFormatter.Default.Format(new Attachment { Name = new string(c, 10) })));

    private static ChatMessageRecord Message(string body, int maxMentions, int maxReactions, IReadOnlyList<AttachmentRecord>? attachments)
    {
        string emoji = new('\u0001', EmojiSet.MaxLength);
        int idsLeft = ChatOptions.MaxReactionUsersPerSummary;
        var reactions = new List<ReactionGroupRecord>(maxReactions);
        for (int i = 0; i < maxReactions; i++)
        {
            int take = Math.Min(ChatOptions.MaxReactionUsersPerEmoji, idsLeft);
            idsLeft -= take;
            reactions.Add(new ReactionGroupRecord(emoji, int.MaxValue, [.. Enumerable.Repeat(Guid.AllBitsSet, take)]));
        }

        return new ChatMessageRecord(
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            long.MaxValue,
            long.MaxValue,
            Guid.AllBitsSet,
            Guid.AllBitsSet,
            body.Length == 0 ? null : body,
            null,
            Latest,
            null,
            ParentId: Guid.AllBitsSet,
            Kind: Yanki.Core.Domain.MessageKind.File,
            EditedAt: Latest,
            Mentions: maxMentions == 0 ? null : new MessageMentions([.. Enumerable.Repeat(Guid.AllBitsSet, maxMentions)], Everyone: true),
            Reactions: reactions,
            Thread: new ThreadSummaryRecord(int.MaxValue, long.MaxValue, Latest),
            DeletedByModerator: true,
            Attachments: attachments);
    }

    private static int JsonLength(ChatMessage message) => System.Text.Encoding.UTF8.GetByteCount(JsonFormatter.Default.Format(message));

    private static int Encoded(ChatMessageRecord record)
    {
        using PooledUtf8Payload payload = FrameCodec.FormatServerFrame(ChatFrames.MessageChanged(record, DeliveryPath.Rebroadcast));
        return payload.Span.Length;
    }
}
