using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Google.Protobuf.Reflection;
using Yanki.Core.Data;
using Yanki.Core.Operations;
using Yanki.Core.Text;
using Yanki.Protocol.V1;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// The HTTP message object is the proto3 JSON of <c>yanki.v1.ChatMessage</c> (docs/protocol.md "HTTP API"): a field added
/// to the proto or to <see cref="ChatMessageDto"/> alone fails here (m3-contracts-seams). The nested M3 objects and the
/// kind's enum names are held to the proto the same way. Also the two pure contract helpers that have one home in Core:
/// the loss-audit digest against the shared vectors, the name folding against the protocol's examples, and the emoji set.
/// </summary>
public sealed class ChatMessageParityTests
{
    private static readonly JsonSerializerOptions KindOptions = new() { Converters = { new ChatMessageKindConverter() } };

    [Fact]
    public void The_message_dto_has_exactly_the_proto_fields()
    {
        AssertSameFields(ChatMessage.Descriptor, typeof(ChatMessageDto));
    }

    [Fact]
    public void The_nested_m3_objects_have_exactly_the_proto_fields()
    {
        AssertSameFields(Mentions.Descriptor, typeof(MentionsDto));
        AssertSameFields(ReactionGroup.Descriptor, typeof(ReactionGroupDto));
        AssertSameFields(ThreadSummary.Descriptor, typeof(ThreadSummaryDto));
    }

    [Fact]
    public void The_m4_attachment_has_exactly_the_proto_fields_and_state_names()
    {
        AssertSameFields(Attachment.Descriptor, typeof(Yanki.Server.Endpoints.Files.AttachmentDto));

        var options = new JsonSerializerOptions { Converters = { new Yanki.Server.Endpoints.Files.AttachmentStateConverter() } };
        string[] proto = [.. FramesReflection.Descriptor.EnumTypes.Single(static e => e.Name == "AttachmentState").Values.Select(static v => v.Name)];
        string[] dto = [.. Enum.GetValues<Yanki.Server.Endpoints.Files.AttachmentState>().Select(s => JsonSerializer.Serialize(s, options).Trim('"'))];
        Assert.Equal(proto, dto);

        // The wire state, the DTO and the stored scan status share their numbers (attachments.scan_status).
        Assert.Equal(
            Enum.GetValues<Yanki.Core.Domain.ScanStatus>().Select(static s => (int)s),
            Enum.GetValues<Yanki.Server.Endpoints.Files.AttachmentState>().Select(static s => (int)s));
    }

    [Fact]
    public void The_kind_is_written_with_the_proto_enum_names()
    {
        string[] proto = [.. FramesReflection.Descriptor.EnumTypes.Single(static e => e.Name == "MessageKind").Values.Select(static v => v.Name)];
        string[] dto = [.. Enum.GetValues<ChatMessageKind>().Select(static kind => JsonSerializer.Serialize(kind, KindOptions).Trim('"'))];

        Assert.Equal(proto, dto);
        Assert.Equal(Enum.GetValues<Yanki.Core.Domain.MessageKind>().Select(static k => (int)k), Enum.GetValues<ChatMessageKind>().Select(static k => (int)k));
    }

    [Fact]
    public void The_digest_matches_every_shared_vector()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(RepositoryFile("api", "fixtures", "audit", "digest_vectors.json")));
        JsonElement[] cases = [.. document.RootElement.GetProperty("cases").EnumerateArray()];
        Assert.NotEmpty(cases);

        foreach (JsonElement vector in cases)
        {
            AuditRow[] rows =
            [
                .. vector.GetProperty("rows").EnumerateArray().Select(static r => new AuditRow(
                    long.Parse(r.GetProperty("seq").GetString()!, CultureInfo.InvariantCulture),
                    Guid.Parse(r.GetProperty("id").GetString()!),
                    long.Parse(r.GetProperty("rev").GetString()!, CultureInfo.InvariantCulture))),
            ];

            string name = vector.GetProperty("name").GetString()!;
            Assert.True(vector.GetProperty("text").GetString() == LossAuditDigest.Text(rows), $"{name}: text");
            Assert.True(vector.GetProperty("digest").GetString() == LossAuditDigest.Compute(rows), $"{name}: digest");
        }

        Assert.Equal(LossAuditDigest.Empty, LossAuditDigest.Compute([]));
    }

    [Fact]
    public void The_emoji_set_holds_fully_qualified_sequences_only()
    {
        Assert.Equal(3773, EmojiSet.Count);
        Assert.True(EmojiSet.Contains("👍"));
        Assert.True(EmojiSet.Contains("❤️"));
        Assert.False(EmojiSet.Contains("❤"));
        Assert.False(EmojiSet.Contains("#"));
        Assert.False(EmojiSet.Contains(string.Empty));
    }

    [Theory]
    [InlineData("Çağla", "cagla")]
    [InlineData("ÇAĞL", "cagl")]
    [InlineData("İstanbul", "istanbul")]
    [InlineData("ISPARTA", "isparta")]
    [InlineData("ılık şüphe ÖĞÜŞ", "ilik suphe ogus")]
    [InlineData("i̇", "i")]
    [InlineData("C\u0327ag\u0306la", "cagla")] // decomposed: NFC first (the client's folding test has the same cases)
    [InlineData("c\u0327", "c")]
    [InlineData("S\u0327EN", "sen")]
    [InlineData("I\u0307stanbul", "istanbul")]
    [InlineData("O\u0308zgu\u0308r", "ozgur")]
    [InlineData("e\u0301", "\u00e9")]
    [InlineData("\u212b", "\u00e5")]
    public void Name_folding_follows_the_protocol(string text, string folded)
    {
        Assert.Equal(folded, NameFolding.Fold(text));
    }

    [Fact]
    public void Name_folding_keeps_a_lone_surrogate_and_normalises_the_text_around_it()
    {
        Assert.Equal("\ud800c", NameFolding.Fold("\ud800c\u0327"));
        Assert.Equal("s\udc00i", NameFolding.Fold("S\u0327\udc00I\u0307"));
    }

    private static void AssertSameFields(MessageDescriptor proto, Type dto)
    {
        string[] protoNames = [.. proto.Fields.InDeclarationOrder().Select(static f => f.JsonName).Order(StringComparer.Ordinal)];
        JsonTypeInfo info = JsonSerializerOptions.Web.GetTypeInfo(dto);
        string[] dtoNames = [.. info.Properties.Select(static p => p.Name).Order(StringComparer.Ordinal)];
        Assert.Equal(protoNames, dtoNames);
    }

    private static string RepositoryFile(params string[] parts)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "api", "proto")) && Directory.Exists(Path.Combine(directory.FullName, "server")))
            {
                return Path.Combine([directory.FullName, .. parts]);
            }
        }

        throw new InvalidOperationException("The repository root (with api/proto and server) was not found above the test binaries.");
    }
}
