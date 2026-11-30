using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ValueGeneration;
using Yanki.Core.Domain;
using Yanki.Data.Modeling;

namespace Yanki.Data.Configurations;

internal sealed class MessageConfiguration : IEntityTypeConfiguration<Message>
{
    public void Configure(EntityTypeBuilder<Message> builder)
    {
        // The whole read model hangs off this: a conversation's history is one contiguous range of
        // the clustered index, so "give me the 50 messages before seq N" is a backwards range scan.
        builder.HasKey(x => new { x.ConversationId, x.Seq }).IsClustered();
        builder.Property(x => x.ConversationId).ValueGeneratedNever();
        builder.Property(x => x.Seq).ValueGeneratedNever();

        // UUIDv7 from the process's monotonic source, assigned by the writer. Stored as binary(16) in RFC byte order
        // (plan T13), so this unique index is time ordered: inserts append at its end and the catch-up window
        // (T3 i) is a range seek. Nonclustered so it never fights the clustered order.
        builder.Property(x => x.Id).ValueGeneratedNever().IsMessageId();
        builder.HasIndex(x => x.Id).IsUnique().IsClustered(false);
        builder.Property(x => x.ParentId).IsMessageId();

        // Makes sends idempotent: a retried send hits this index instead of inserting a duplicate.
        builder.HasIndex(x => new { x.SenderId, x.ClientMsgId }).IsUnique().IsClustered(false);

        // Thread view. Filtered, because only a small minority of messages are replies.
        builder.HasIndex(x => new { x.ParentId, x.Seq })
            .HasFilter("[parent_id] IS NOT NULL");

        // nvarchar(4000), not max (K10, docs/m2-measurements.md 1.3): page compression applies Unicode compression
        // to nvarchar(n) only, which stores Turkish text in about two thirds of the space and keeps it in row.
        builder.Property(x => x.Body).HasMaxLength(4000);
        builder.Property(x => x.Metadata);

        // Changes (plan T1): only changed messages carry a rev, so the ordinary insert never touches this index.
        // Unique: a rev is handed out once per conversation.
        builder.HasIndex(x => new { x.ConversationId, x.Rev })
            .IsUnique()
            .HasFilter("[rev] IS NOT NULL");

        builder.ToTable(t => t.HasCheckConstraint(
            "ck_messages_metadata_json",
            "[metadata] IS NULL OR ISJSON([metadata]) = 1"));
        builder.ToTable(t => t.HasCheckConstraint("ck_messages_rev", "[rev] IS NULL OR [rev] > 0"));

        // M3 columns (T16): nullable, no default, no constraint and no index, so adding them is a metadata-only change
        // on a table of any size and the ordinary insert writes nothing more. Their bounds are the column types.
        //
        // Mentions (T4): flag byte + at most 20 user ids of 16 bytes (docs/data-model.md "Mention listesi").
        builder.Property(x => x.Mentions).HasColumnType("varbinary(321)").HasMaxLength(321);

        // Reaction summary (T3, P7): JSON in UTF-8, so a worst-case summary (20 emoji of the longest standard sequence,
        // 20 user ids) is 1,801 bytes and the column type itself caps it under 2 KB (docs/data-model.md
        // "Reaksiyon özeti"). Binary collation: emoji compare by code point. Strings are written unescaped (only the
        // escapes JSON requires): an encoder that escapes non-ASCII as \uXXXX breaks the 2 KB bound. Written only by T-SQL
        // over nvarchar inputs or through an nvarchar parameter, never through a VarChar/AnsiString parameter or EF change
        // tracking (IsUnicode(false) makes EF send AnsiString): SqlClient encodes varchar in the database default code
        // page, not in the column's UTF-8, and every emoji silently becomes '??'.
        builder.Property(x => x.ReactionSummary)
            .HasColumnType("varchar(2000)")
            .HasMaxLength(2000)
            .IsUnicode(false)
            .UseCollation(Collations.Utf8Binary);

        // No foreign keys on purpose: conversation_id is already proven by the UPDATE that allocates
        // the sequence, and retention purges messages in batches along the clustered key, where an
        // inbound FK would turn each DELETE into a constraint check. See docs/data-model.md.
    }
}

internal sealed class ThreadMetaConfiguration : IEntityTypeConfiguration<ThreadMeta>
{
    public void Configure(EntityTypeBuilder<ThreadMeta> builder)
    {
        builder.HasKey(x => x.RootMessageId).IsClustered();
        builder.Property(x => x.RootMessageId).ValueGeneratedNever().IsMessageId();

        // "threads in this conversation, most recently active first".
        builder.HasIndex(x => new { x.ConversationId, x.LastReplyAt });
    }
}

internal sealed class ReactionConfiguration : IEntityTypeConfiguration<Reaction>
{
    public void Configure(EntityTypeBuilder<Reaction> builder)
    {
        builder.HasKey(x => new { x.MessageId, x.UserId, x.Emoji }).IsClustered();
        builder.Property(x => x.MessageId).ValueGeneratedNever().IsMessageId();
        builder.Property(x => x.UserId).ValueGeneratedNever();
        // Binary collation (M3): under the database default (SQL_Latin1_General_CP1_CI_AS) different emoji, and an emoji
        // and its skin tone variant, compare equal, so the key would reject a user's second, different reaction.
        builder.Property(x => x.Emoji).HasMaxLength(32).IsRequired().UseCollation(Collations.Binary);
    }
}

internal sealed class MessageChangeConfiguration : IEntityTypeConfiguration<MessageChange>
{
    public void Configure(EntityTypeBuilder<MessageChange> builder)
    {
        builder.ToTable("message_changes");

        // Identity, clustered: rows append at the end and retention deletes from the start. No other index; the
        // search feed reads a range of the key and the sweeper deletes the oldest rows (T9, docs/data-model.md).
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).UseIdentityColumn();
        builder.Property(x => x.MessageId).IsMessageId();

        // No foreign keys, like every message scoped table: retention purges messages along the clustered key.
    }
}

/// <summary>Collations the schema names explicitly.</summary>
internal static class Collations
{
    /// <summary>Code point comparison for <c>nvarchar</c> (emoji, ids as text).</summary>
    public const string Binary = "Latin1_General_100_BIN2";

    /// <summary>Code point comparison with UTF-8 storage for <c>varchar</c> (SQL Server 2019 and later).</summary>
    public const string Utf8Binary = "Latin1_General_100_BIN2_UTF8";
}

internal sealed class AttachmentConfiguration : IEntityTypeConfiguration<Attachment>
{
    public void Configure(EntityTypeBuilder<Attachment> builder)
    {
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedOnAdd().HasValueGenerator<SequentialGuidValueGenerator>();

        builder.Property(x => x.ObjectKey).HasMaxLength(400).IsRequired();
        builder.Property(x => x.FileName).HasMaxLength(256).IsRequired();
        builder.Property(x => x.MimeType).HasMaxLength(128).IsRequired();
        builder.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
        builder.Property(x => x.PreviewKey).HasMaxLength(400);
        builder.Property(x => x.MessageId).IsMessageId();

        builder.HasIndex(x => x.ObjectKey).IsUnique();
        builder.HasIndex(x => x.MessageId).HasFilter("[message_id] IS NOT NULL");

        // Content addressed de-duplication and "find every copy of this file".
        builder.HasIndex(x => x.Sha256);

        // The scanner worker sweeps pending rows oldest first.
        builder.HasIndex(x => new { x.ScanStatus, x.CreatedAt });

        builder.ToTable(t => t.HasCheckConstraint("ck_attachments_size", "[size_bytes] >= 0"));
    }
}
