namespace Yanki.Core.Domain;

/// <summary>
/// A message. Clustered on <c>(conversation_id, seq)</c> so a conversation's history is physically
/// contiguous and keyset paging is a range scan. Table <c>messages</c>.
/// </summary>
public sealed class Message
{
    /// <summary>First half of the clustered primary key.</summary>
    public Guid ConversationId { get; set; }

    /// <summary>
    /// Per-conversation, gapless, 1-based sequence. Second half of the clustered primary key and
    /// the only ordering clients ever use.
    /// </summary>
    public long Seq { get; set; }

    /// <summary>
    /// Globally unique message id, a UUIDv7 from the process's monotonic source (<see cref="Ids.UuidV7"/>; its time is
    /// what server-side catch-up windows read). Stored as <c>binary(16)</c> in RFC 9562 byte order, so SQL Server
    /// sorts it by time (plan T13); every column that refers to a message id uses the same representation.
    /// Nonclustered unique index; used by reactions, threads, catch-up and federation, never for ordering inside a
    /// conversation.
    /// </summary>
    public Guid Id { get; set; }

    public Guid SenderId { get; set; }

    public MessageKind Kind { get; set; }

    /// <summary>Root message of the thread this message replies to (<see cref="Id"/> of that message).</summary>
    public Guid? ParentId { get; set; }

    /// <summary>
    /// Rendered body, at most 4,000 UTF-16 units (K10; <c>nvarchar(4000)</c>, which page compression stores with
    /// Unicode compression). Null once deleted, or for messages whose payload is entirely in <see cref="Metadata"/>.
    /// </summary>
    public string? Body { get; set; }

    /// <summary>Kind specific payload as JSON (mentions, system event, call summary, attachment ids).</summary>
    public string? Metadata { get; set; }

    /// <summary>Client generated id; <c>(sender_id, client_msg_id)</c> is unique, which makes sends idempotent.</summary>
    public Guid ClientMsgId { get; set; }

    /// <summary>
    /// Rev of the latest change to this message (plan T1; M2: the deletion), from <c>conversations.last_rev</c>.
    /// Null while the message never changed, so the filtered <c>(conversation_id, rev)</c> index costs the
    /// ordinary insert nothing.
    /// </summary>
    public long? Rev { get; set; }

    public DateTime? EditedAt { get; set; }

    /// <summary>Soft delete marker. The row stays so <c>seq</c> stays gapless.</summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// Who deleted the message (M3, K5): the sender, or a moderator when it differs from <see cref="SenderId"/>
    /// ("removed by a moderator"). Null while the message is not deleted, and on rows deleted before M3.
    /// </summary>
    public Guid? DeletedBy { get; set; }

    /// <summary>
    /// The mention list (M3, T4), as the sender wrote it; null when the message mentions nobody. Stored form
    /// (<c>varbinary(321)</c>, docs/data-model.md "Mention listesi"): one flag byte (bit 0 = everyone, other bits
    /// zero), then at most 20 user ids of 16 bytes each in SQL Server's <c>uniqueidentifier</c> byte layout
    /// (<see cref="Guid.ToByteArray()"/>), so T-SQL reads one with <c>CAST(SUBSTRING(...) AS uniqueidentifier)</c>.
    /// </summary>
    public byte[]? Mentions { get; set; }

    /// <summary>
    /// The bounded reaction summary (M3, T3, P7); null when the message has no reaction or is deleted. Stored form
    /// (<c>varchar(2000)</c>, UTF-8, docs/data-model.md "Reaksiyon özeti"): a JSON array of
    /// <c>[emoji, count, userId...]</c> entries, at most 20 entries and 20 user ids in all, strings unescaped. Written
    /// only by T-SQL over nvarchar inputs or through an nvarchar parameter, never through a varchar parameter or EF
    /// change tracking, which would store every emoji as <c>??</c>.
    /// </summary>
    public string? ReactionSummary { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// One edit or deletion of a message (M3, T9), written in the transaction of the change; append only. The search
/// nodes follow it to update their indexes; rows are swept after the retention period. Table
/// <c>message_changes</c>.
/// </summary>
public sealed class MessageChange
{
    /// <summary>
    /// Clustered primary key, an identity: increasing in insert order, which is not commit order. A reader never moves
    /// its cursor past the first missing id until that gap is older than a margin on SQL Server's clock (the next
    /// row's <see cref="ChangedAt"/> against <c>SYSUTCDATETIME()</c>); only then is the gap taken as a rollback.
    /// <c>READCOMMITTEDLOCK</c> alone does not close it: the id is allocated before the row exists and is locked
    /// (docs/data-model.md).
    /// </summary>
    public long Id { get; set; }

    public Guid ConversationId { get; set; }

    /// <summary>The changed message's <see cref="Message.Seq"/>.</summary>
    public long Seq { get; set; }

    /// <summary>The changed message's <see cref="Message.Id"/>, in the message id representation.</summary>
    public Guid MessageId { get; set; }

    /// <summary>The rev the change took (<see cref="Message.Rev"/> after it).</summary>
    public long Rev { get; set; }

    public MessageChangeKind Kind { get; set; }

    /// <summary>SQL Server's clock at the change (<c>SYSUTCDATETIME()</c>); drives retention.</summary>
    public DateTime ChangedAt { get; set; }
}

/// <summary>
/// Denormalised thread counters keyed by the thread root message id. Table <c>thread_meta</c>.
/// </summary>
public sealed class ThreadMeta
{
    /// <summary>Clustered primary key: <see cref="Message.Id"/> of the thread root.</summary>
    public Guid RootMessageId { get; set; }

    public Guid ConversationId { get; set; }

    public int ReplyCount { get; set; }

    public long? LastReplySeq { get; set; }

    public DateTime? LastReplyAt { get; set; }

    public int ParticipantCount { get; set; }
}

/// <summary>
/// One emoji reaction by one user on one message. Composite key <c>(message_id, user_id, emoji)</c>.
/// Table <c>reactions</c>.
/// </summary>
public sealed class Reaction
{
    public Guid MessageId { get; set; }

    public Guid UserId { get; set; }

    /// <summary>
    /// A fully qualified standard Unicode emoji (K8, P11). Compared with a binary collation: SQL Server's default
    /// collation treats different emoji (and skin tone variants) as equal.
    /// </summary>
    public string Emoji { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// A file uploaded into a conversation. The blob itself lives in the file store under
/// <see cref="ObjectKey"/>. Table <c>attachments</c>.
/// </summary>
public sealed class Attachment
{
    /// <summary>Clustered primary key, sequential GUID.</summary>
    public Guid Id { get; set; }

    /// <summary>Null while the upload is still in flight (the message row is created last).</summary>
    public Guid? MessageId { get; set; }

    public Guid ConversationId { get; set; }

    public Guid UploaderId { get; set; }

    /// <summary>Path inside the file store; unique.</summary>
    public string ObjectKey { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string MimeType { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    /// <summary>Lower-case hex SHA-256 of the content; indexed for de-duplication.</summary>
    public string Sha256 { get; set; } = string.Empty;

    public ScanStatus ScanStatus { get; set; }

    public DateTime? ScannedAt { get; set; }

    /// <summary>Object key of the generated thumbnail / preview, when one exists.</summary>
    public string? PreviewKey { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public DateTime CreatedAt { get; set; }
}
