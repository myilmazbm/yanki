using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Globalization;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data.Modeling;

namespace Yanki.Data.Configurations;

// M4 (m4-files-store): the file schema of the plan's one migration (M4Files). Every index names the query it serves; the
// readers and sweepers are wave 1's (docs/data-model.md "Dosyalar (M4)"). Bounds are FileContract's (docs/protocol.md
// "M4: dosyalar"). No foreign key reaches messages (retention purges messages in batches).

/// <summary>Column sizes and checks of the file tables, from <see cref="FileContract"/> and the updates protocol.</summary>
internal static class FileColumns
{
    /// <summary>File name: <see cref="FileContract.MaxNameLength"/> UTF-16 units.</summary>
    public const int FileName = FileContract.MaxNameLength;

    /// <summary>Media type: <c>type/subtype</c>, <see cref="FileContract.MaxMediaTypeLength"/> ASCII characters.</summary>
    public const int MediaType = FileContract.MaxMediaTypeLength;

    /// <summary>Blurhash placeholder: <see cref="FileContract.MaxPlaceholderLength"/> base83 characters.</summary>
    public const int Placeholder = FileContract.MaxPlaceholderLength;

    /// <summary>
    /// The stored block list: <see cref="FileContract.MaxBlockedExtensions"/> entries of at most
    /// <see cref="FileContract.MaxBlockedExtensionLength"/> characters with a separator each (6,600).
    /// </summary>
    public const int BlockedExtensions = FileContract.MaxBlockedExtensions * (FileContract.MaxBlockedExtensionLength + 1);

    /// <summary>A desktop version, <c>MAJOR.MINOR.BUILD</c>: at most <c>255.255.65535</c>, 13 characters.</summary>
    public const int DesktopVersion = 13;

    /// <summary>An update envelope's <c>keyId</c>: 16 lower-case hexadecimal digits.</summary>
    public const int KeyId = 16;

    /// <summary>An update signature: ECDSA P-256 in IEEE P1363 form, 64 bytes.</summary>
    public const int Signature = 64;

    /// <summary>An image's width and height: both absent, or each 1 to <see cref="FileContract.MaxImageDimension"/>.</summary>
    public static readonly string DimensionsCheck = string.Create(
        CultureInfo.InvariantCulture,
        $"([width] IS NULL AND [height] IS NULL) OR ([width] BETWEEN 1 AND {FileContract.MaxImageDimension} AND [height] BETWEEN 1 AND {FileContract.MaxImageDimension})");

    /// <summary>A blob key (<c>Yanki.Core.Files.BlobKeys.MaxLength</c>).</summary>
    public const int ObjectKey = 200;

    /// <summary>A node id (as <c>cluster_nodes.node_id</c>).</summary>
    public const int NodeId = 128;

    /// <summary>The SQL type of a SHA-256.</summary>
    public const string Sha256Type = "binary(32)";
}

internal sealed class AttachmentConfiguration : IEntityTypeConfiguration<Attachment>
{
    public void Configure(EntityTypeBuilder<Attachment> builder)
    {
        // The id is the upload session's UUIDv7, stored like a message id: the clustered key appends in time order and the
        // download, the preview, the bind (T10) and the scan job all seek it.
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedNever().IsMessageId();
        builder.Property(x => x.ThumbnailOf).IsMessageId();
        builder.Property(x => x.MessageId).IsMessageId();

        builder.Property(x => x.ObjectKey).HasMaxLength(FileColumns.ObjectKey).IsUnicode(false).IsRequired()
            .UseCollation(Collations.Binary);
        builder.Property(x => x.FileName).HasMaxLength(FileColumns.FileName).IsRequired();
        builder.Property(x => x.MediaType).HasMaxLength(FileColumns.MediaType).IsUnicode(false).IsRequired();
        builder.Property(x => x.Placeholder).HasMaxLength(FileColumns.Placeholder).IsUnicode(false)
            .UseCollation(Collations.Binary);
        builder.Property(x => x.Sha256).HasColumnType(FileColumns.Sha256Type).HasMaxLength(32).IsFixedLength();
        builder.Property(x => x.ScannedBy).HasMaxLength(FileColumns.NodeId);

        // A final key belongs to one row; the sweeper's "file moved in without a row" case looks a listed key up here.
        builder.HasIndex(x => x.ObjectKey).IsUnique();

        // The message read paths (send's broadcast, history page, /sync row, catch-up, /changes) read a message's
        // attachments in order with every wire field, without a lookup; the delete path finds them to condemn them.
        builder.HasIndex(x => new { x.MessageId, x.Position })
            .IncludeProperties(x => new
            {
                x.Kind,
                x.FileName,
                x.MediaType,
                x.SizeBytes,
                x.Width,
                x.Height,
                x.Placeholder,
                x.ScanStatus,
                x.HasPreview,
            })
            .HasFilter("[message_id] IS NOT NULL");

        // The preview GET and the scan of a thumbnail find a file's thumbnail; one thumbnail per file.
        builder.HasIndex(x => x.ThumbnailOf).IsUnique().HasFilter("[thumbnail_of] IS NOT NULL");

        // Sweeper: completed files no message bound, oldest first (T8's seven days). Thumbnails follow their file.
        builder.HasIndex(x => x.CreatedAt, "IX_attachments_unbound")
            .HasFilter("[message_id] IS NULL AND [kind] = 0");

        // Scan queue (T13): Pending rows without a live job, and Pending rows past the scan deadline.
        builder.HasIndex(x => x.CreatedAt, "IX_attachments_pending")
            .HasFilter("[scan_status] = 0");

        // Sweeper: rows whose move to object_key is not known to be done (a complete that stopped half way).
        builder.HasIndex(x => x.CreatedAt, "IX_attachments_unstored")
            .HasFilter("[stored_at] IS NULL");

        // Sweeper: rows condemned by a message delete (content first, then the row).
        builder.HasIndex(x => x.DeletedAt).HasFilter("[deleted_at] IS NOT NULL");

        // The admin file list (state harmful, failed or not-scanned; newest first, a cursor on (created_at, id)) reads one
        // range per page with every field of its File object; the sweeper's harmful files whose content is still there.
        builder.HasIndex(x => new { x.ScanStatus, x.CreatedAt }, "IX_attachments_by_state")
            .IncludeProperties(x => new
            {
                x.Kind,
                x.ConversationId,
                x.UploaderId,
                x.MessageId,
                x.MediaType,
                x.SizeBytes,
                x.Sha256,
                x.ScannedAt,
                x.ContentDeletedAt,
            })
            .HasFilter("[scan_status] IN (2, 3, 4)");

        // The per-user unbound upload limit (T8; checked on every upload open): the caller's completed files and
        // thumbnails no message bound, a range on (uploader_id, created_at) that starts where the unbound lifetime (plus
        // the 24 hours a file may complete after its thumbnail) ends. A thumbnail counts until its file is bound: its
        // thumbnail_of leads to the file's row by the key.
        builder.HasIndex(x => new { x.UploaderId, x.CreatedAt }, "IX_attachments_uploader_unbound")
            .IncludeProperties(x => new { x.Kind, x.ThumbnailOf, x.SizeBytes, x.DeletedAt })
            .HasFilter("[message_id] IS NULL");

        builder.ToTable(t =>
        {
            t.HasCheckConstraint("ck_attachments_size", "[size_bytes] >= 0");
            t.HasCheckConstraint(
                "ck_attachments_binding",
                "([message_id] IS NULL AND [position] IS NULL) OR ([message_id] IS NOT NULL AND [position] < 10 AND [kind] = 0)");
            t.HasCheckConstraint(
                "ck_attachments_thumbnail",
                "([kind] = 0 AND [thumbnail_of] IS NULL) OR ([kind] = 1 AND [thumbnail_of] IS NOT NULL)");
            t.HasCheckConstraint("ck_attachments_dimensions", FileColumns.DimensionsCheck);
        });
    }
}

internal sealed class UploadSessionConfiguration : IEntityTypeConfiguration<UploadSession>
{
    public void Configure(EntityTypeBuilder<UploadSession> builder)
    {
        builder.ToTable("upload_sessions");

        // Every call of the upload protocol (part, state, complete, cancel) seeks the session by id.
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedNever().IsMessageId();
        builder.Property(x => x.ThumbnailOf).IsMessageId();

        builder.Property(x => x.FileName).HasMaxLength(FileColumns.FileName).IsRequired();
        builder.Property(x => x.MediaType).HasMaxLength(FileColumns.MediaType).IsUnicode(false).IsRequired();
        builder.Property(x => x.Placeholder).HasMaxLength(FileColumns.Placeholder).IsUnicode(false)
            .UseCollation(Collations.Binary);

        // Sweeper: sessions past their 24 hours (open or cancelled: temporary object, parts, row) and completed sessions
        // left behind by a job that did not delete them.
        builder.HasIndex(x => x.ExpiresAt);

        // The per-user unbound upload limit (T8; checked on every upload open): the caller's open sessions not yet expired,
        // their count and declared sizes, one range on (uploader_id, expires_at). Completed sessions are counted from
        // attachments, cancelled ones not at all.
        builder.HasIndex(x => new { x.UploaderId, x.ExpiresAt }, "IX_upload_sessions_uploader_open")
            .IncludeProperties(x => x.SizeBytes)
            .HasFilter("[state] = 0");

        builder.ToTable(t =>
        {
            t.HasCheckConstraint("ck_upload_sessions_size", "[size_bytes] >= 0 AND [part_size] > 0 AND [part_count] >= 1");
            t.HasCheckConstraint(
                "ck_upload_sessions_thumbnail",
                "([kind] = 0 AND [thumbnail_of] IS NULL) OR ([kind] = 1 AND [thumbnail_of] IS NOT NULL)");
            t.HasCheckConstraint("ck_upload_sessions_dimensions", FileColumns.DimensionsCheck);
        });
    }
}

internal sealed class UploadPartConfiguration : IEntityTypeConfiguration<UploadPart>
{
    public void Configure(EntityTypeBuilder<UploadPart> builder)
    {
        builder.ToTable("upload_parts");

        // A session's parts are one range of the key: the state call, complete's "every part, sizes add up" and the
        // check job's per-part comparison read it; a part sent twice hits the key and is answered from the row.
        builder.HasKey(x => new { x.SessionId, x.PartNumber }).IsClustered();
        builder.Property(x => x.SessionId).ValueGeneratedNever().IsMessageId();
        builder.Property(x => x.PartNumber).ValueGeneratedNever();
        builder.Property(x => x.Sha256).HasColumnType(FileColumns.Sha256Type).HasMaxLength(32).IsFixedLength().IsRequired();

        // Deleting a session deletes its parts.
        builder.HasOne<UploadSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);

        // Parts are numbered from 1 (docs/protocol.md "Yükleme (T8)").
        builder.ToTable(t => t.HasCheckConstraint("ck_upload_parts_part", "[part_number] >= 1 AND [size_bytes] >= 0"));
    }
}

internal sealed class ScannerProofConfiguration : IEntityTypeConfiguration<ScannerProof>
{
    public void Configure(EntityTypeBuilder<ScannerProof> builder)
    {
        builder.ToTable("scanner_proofs");

        // One row per node; the scan job reads its own node's row, yanki doctor reads all of them. No other index.
        builder.HasKey(x => x.NodeId).IsClustered();
        builder.Property(x => x.NodeId).HasMaxLength(FileColumns.NodeId).ValueGeneratedNever();
        builder.Property(x => x.Provider).HasMaxLength(256).IsRequired();
        builder.Property(x => x.ProviderVersion).HasMaxLength(64).IsRequired();

        builder.ToTable(t => t.HasCheckConstraint("ck_scanner_proofs_size", "[proven_size_bytes] >= 0"));
    }
}

internal sealed class FileShareCheckConfiguration : IEntityTypeConfiguration<FileShareCheck>
{
    public void Configure(EntityTypeBuilder<FileShareCheck> builder)
    {
        builder.ToTable("file_share_checks");

        // One row per node; the node upserts its own, yanki doctor reads its node's. No other index.
        builder.HasKey(x => x.NodeId).IsClustered();
        builder.Property(x => x.NodeId).HasMaxLength(FileColumns.NodeId).ValueGeneratedNever();
        builder.Property(x => x.Identity).HasMaxLength(256).IsRequired();
    }
}

internal sealed class FilePolicyConfiguration : IEntityTypeConfiguration<FilePolicy>
{
    public void Configure(EntityTypeBuilder<FilePolicy> builder)
    {
        builder.ToTable("file_policy");

        // At most one row.
        builder.HasKey(x => x.Id).IsClustered();
        builder.Property(x => x.Id).ValueGeneratedNever();

        // The contract's bound (docs/protocol.md "Dosya yönetimi (M4)").
        builder.Property(x => x.BlockedExtensions).HasMaxLength(FileColumns.BlockedExtensions).IsUnicode(false).IsRequired();

        // The file limit is 1 to FileContract.MaxFileBytesCeiling (128 MiB) whether scanning is on or off.
        builder.ToTable(t =>
        {
            t.HasCheckConstraint("ck_file_policy_single_row", "[id] = 1");
            t.HasCheckConstraint(
                "ck_file_policy_size",
                string.Create(CultureInfo.InvariantCulture, $"[max_file_bytes] BETWEEN 1 AND {FileContract.MaxFileBytesCeiling}"));
        });
    }
}

internal sealed class DesktopReleaseConfiguration : IEntityTypeConfiguration<DesktopRelease>
{
    public void Configure(EntityTypeBuilder<DesktopRelease> builder)
    {
        builder.ToTable("desktop_releases");

        // The package GET, publish's "not published yet", withdraw's and an envelope's version all seek the version; the
        // table holds a handful of rows. The package column is read only by the package GET.
        builder.HasKey(x => x.Version).IsClustered();
        builder.Property(x => x.Version).HasMaxLength(FileColumns.DesktopVersion).IsUnicode(false)
            .UseCollation(Collations.Binary).ValueGeneratedNever();
        builder.Property(x => x.Package).IsRequired();
        builder.Property(x => x.PackageSha256).HasColumnType(FileColumns.Sha256Type).HasMaxLength(32).IsFixedLength().IsRequired();

        builder.ToTable(t => t.HasCheckConstraint("ck_desktop_releases_package", "[package_size] >= 1"));
    }
}

internal sealed class DesktopUpdateEnvelopeConfiguration : IEntityTypeConfiguration<DesktopUpdateEnvelope>
{
    public void Configure(EntityTypeBuilder<DesktopUpdateEnvelope> builder)
    {
        builder.ToTable("desktop_update_envelopes");

        // The manifest GET reads the envelope with the highest sequence (TOP (1) ORDER BY sequence DESC: one backward seek
        // on this key); publish and withdraw read the same row for "greater than every stored sequence". No other index.
        builder.HasKey(x => x.Sequence).IsClustered();
        builder.Property(x => x.Sequence).ValueGeneratedNever();
        builder.Property(x => x.KeyId).HasMaxLength(FileColumns.KeyId).IsUnicode(false).IsFixedLength()
            .UseCollation(Collations.Binary).IsRequired();
        builder.Property(x => x.Manifest).IsRequired();
        builder.Property(x => x.Signature).HasMaxLength(FileColumns.Signature).IsFixedLength().IsRequired();
        builder.Property(x => x.Version).HasMaxLength(FileColumns.DesktopVersion).IsUnicode(false)
            .UseCollation(Collations.Binary);

        // The version an envelope offers is a stored package; the foreign key's index (EF's) serves only the key check.
        builder.HasOne<DesktopRelease>().WithMany().HasForeignKey(x => x.Version).OnDelete(DeleteBehavior.Restrict);

        builder.ToTable(t =>
        {
            t.HasCheckConstraint("ck_desktop_update_envelopes_sequence", "[sequence] >= 1");
            t.HasCheckConstraint(
                "ck_desktop_update_envelopes_key_id",
                "LEN([key_id]) = 16 AND [key_id] NOT LIKE '%[^0-9a-f]%'");
        });
    }
}
