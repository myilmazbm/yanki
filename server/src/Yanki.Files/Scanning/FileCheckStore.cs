using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data;
using Yanki.Data.Modeling;
using Yanki.Data.ValueGeneration;

namespace Yanki.Files.Scanning;

/// <summary>One recorded part of an upload, as the check job compares it.</summary>
/// <param name="Number">Part number, from 1.</param>
/// <param name="Size">Recorded size in bytes.</param>
/// <param name="Sha256">Recorded SHA-256 (32 bytes).</param>
public sealed record RecordedPart(int Number, int Size, ReadOnlyMemory<byte> Sha256);

/// <summary>What the check job reads about one attachment before it touches the share.</summary>
/// <param name="Id">The attachment (= upload session) id.</param>
/// <param name="Kind">File or thumbnail.</param>
/// <param name="ThumbnailOf">A thumbnail's file.</param>
/// <param name="UploaderId">Who sent it (the harmful file's audit line only).</param>
/// <param name="SizeBytes">The size the upload declared and complete checked against the parts.</param>
/// <param name="ObjectKey">The final key.</param>
/// <param name="State">The scan state now.</param>
/// <param name="ContentDeleted">True when <c>content_deleted_at</c> is set.</param>
/// <param name="Sha256">The whole SHA-256 when already written; null when the row has none (see <see cref="FileCheckStore.LoadAsync"/>).</param>
/// <param name="CreatedAt">When complete made the row (UTC); the scan deadline counts from here.</param>
/// <param name="PartSize">The session's part size; null when the session row is gone.</param>
/// <param name="PartCount">The session's part count; null when the session row is gone.</param>
/// <param name="Parts">The recorded parts in number order (empty when the session is gone).</param>
/// <param name="MediaType">The declared media type (the harmful file's audit line only).</param>
/// <remarks>
/// Never the conversation, the message or the file's name: an administrator reads the audit line, and an administrator
/// does not see who talked with whom (docs/admin-api.md; K11 (a)).
/// </remarks>
public sealed record CheckSubject(
    Guid Id,
    AttachmentKind Kind,
    Guid? ThumbnailOf,
    Guid UploaderId,
    long SizeBytes,
    string ObjectKey,
    ScanStatus State,
    bool ContentDeleted,
    ReadOnlyMemory<byte>? Sha256,
    DateTime CreatedAt,
    int? PartSize,
    int? PartCount,
    IReadOnlyList<RecordedPart> Parts,
    string MediaType);

/// <summary>A pending attachment that has no live check job (docs/data-model.md "Tarama kuyruğu (T13)" (b)).</summary>
/// <param name="Id">The attachment.</param>
/// <param name="CreatedAt">When it was completed (UTC).</param>
public sealed record OrphanAttachment(Guid Id, DateTime CreatedAt);

/// <summary>
/// The check job's SQL (docs/data-model.md "Dosyalar (M4)"): short statements, each on its own connection, none held
/// across share I/O. The verdict itself is written through <see cref="IAttachmentVerdictWriter"/> (m4-files-message); the
/// statements here touch one attachment row at a time and never lock a conversation, so they cannot invert the lock order
/// (conversations, then attachments).
/// </summary>
public sealed class FileCheckStore(SqlConnectionSource connections)
{
    /// <summary><c>audit_logs.action</c> of a file the scanner found harmful (K7: the row and this line stay).</summary>
    public const string HarmfulAuditAction = "file.harmful";

    private const string LoadColumnsSql = """
        SELECT a.kind, a.thumbnail_of, a.uploader_id, a.size_bytes, a.object_key, a.scan_status,
               CASE WHEN a.content_deleted_at IS NULL THEN 0 ELSE 1 END, a.sha256, a.created_at, s.part_size, s.part_count,
               a.media_type
          FROM attachments AS a
          LEFT JOIN upload_sessions AS s ON s.id = a.id
        """;

    private const string LoadPartsSql = """
        SELECT p.part_number, p.size_bytes, p.sha256
          FROM upload_parts AS p
         WHERE p.session_id = @id
         ORDER BY p.part_number;
        """;

    private const string LoadSql = $"""
        {LoadColumnsSql}
         WHERE a.id = @id AND a.deleted_at IS NULL;
        {LoadPartsSql}
        """;

    // A harmful row's audit line is owed whether or not the row was condemned since (a cancel, a deleted message).
    private const string LoadIncludingCondemnedSql = $"""
        {LoadColumnsSql}
         WHERE a.id = @id;
        {LoadPartsSql}
        """;

    private const string ClaimHeldSql = "SELECT COUNT(*) FROM jobs WHERE id = @job AND state = 1 AND attempts = @attempts;";

    private const string DeleteSessionSql = "DELETE FROM upload_sessions WHERE id = @id;";

    private const string ThumbnailSql = """
        SELECT a.id, a.object_key, CASE WHEN a.content_deleted_at IS NULL THEN 0 ELSE 1 END
          FROM attachments AS a
         WHERE a.thumbnail_of = @id;
        """;

    private const string ParentStateSql = "SELECT scan_status FROM attachments WHERE id = @id;";

    private const string MarkContentDeletedSql = """
        UPDATE attachments SET content_deleted_at = @now WHERE id = @id AND content_deleted_at IS NULL;
        """;

    // Idempotent: a job delivered twice, or the sweeper, never writes a second line (IX (target_type, target_id, at)).
    // One statement whose look holds its key range (UPDLOCK, HOLDLOCK) until the insert, so two writers at the same moment
    // (a finisher and the sweeper, two tidying runs) cannot both find "no line".
    private const string AuditSql = """
        INSERT INTO audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
        SELECT @audit_id, @now, NULL, NULL, @action, N'attachment', @target, NULL, @data
         WHERE NOT EXISTS (SELECT 1 FROM audit_logs WITH (UPDLOCK, HOLDLOCK)
                            WHERE target_type = N'attachment' AND target_id = @target AND action = @action);
        """;

    // The same insert, only for a row decided harmful before @before (scanned_at: the verdict's or the refusal's moment;
    // created_at where a hand-made row has none); then 1 written, 0 a line exists, 2 no line but the row is too young.
    private const string MissedAuditSql = """
        DECLARE @written int;
        INSERT INTO audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
        SELECT @audit_id, @now, NULL, NULL, @action, N'attachment', @target, NULL, @data
         WHERE NOT EXISTS (SELECT 1 FROM audit_logs WITH (UPDLOCK, HOLDLOCK)
                            WHERE target_type = N'attachment' AND target_id = @target AND action = @action)
           AND EXISTS (SELECT 1 FROM attachments
                        WHERE id = @id AND scan_status = 2 AND COALESCE(scanned_at, created_at) < @before);
        SET @written = @@ROWCOUNT;
        SELECT CASE WHEN @written = 1 THEN 1
                    WHEN EXISTS (SELECT 1 FROM audit_logs
                                  WHERE target_type = N'attachment' AND target_id = @target AND action = @action) THEN 0
                    ELSE 2 END;
        """;

    // IX_attachments_pending gives the pending rows oldest first (a condemned one is not an orphan: the job is done with
    // it, LoadSql); the NOT EXISTS is one seek in jobs' filtered
    // UQ (dedupe_key) WHERE state < 2 per row. The key is FileJobs.CheckDedupeKey: the id's "N" text, which is the hex
    // of its stored RFC-order bytes in lower case.
    private const string OrphansSql = """
        SELECT TOP (@limit) a.id, a.created_at
          FROM attachments AS a
         WHERE a.scan_status = 0 AND a.created_at < @young AND a.deleted_at IS NULL
           AND NOT EXISTS (SELECT 1 FROM jobs AS j
                            WHERE j.dedupe_key = N'file-check:' + LOWER(CONVERT(varchar(32), a.id, 2))
                              AND j.state < 2)
         ORDER BY a.created_at;
        """;

    // IX_attachments_pending (created_at) WHERE scan_status = 0: one range from the oldest. The state is a literal so the
    // filtered index matches. A condemned row is left alone (its job is done with it, LoadSql).
    private const string PendingPastSql = """
        SELECT TOP (@limit) a.id
          FROM attachments AS a
         WHERE a.scan_status = 0 AND a.created_at <= @past AND a.deleted_at IS NULL
         ORDER BY a.created_at;
        """;

    // metrics_1m's IX (name, bucket): the node's latest row of the stuck-calls series in the recent window, then, when it
    // is not 0, the first row of the run of non-zero rows that leads to it (bounded by @floor).
    private const string StuckCallsSql = """
        DECLARE @bucket datetime2(3), @value float;
        SELECT TOP (1) @bucket = m.bucket, @value = m.sum
          FROM metrics_1m AS m
         WHERE m.name = @name AND m.node_id = @node AND m.bucket >= @recent
         ORDER BY m.bucket DESC;
        IF @bucket IS NULL
            SELECT CAST(NULL AS float), CAST(NULL AS datetime2(3));
        ELSE IF @value <= 0
            SELECT @value, CAST(NULL AS datetime2(3));
        ELSE
            SELECT @value, MIN(m.bucket)
              FROM metrics_1m AS m
             WHERE m.name = @name AND m.node_id = @node AND m.bucket >= @floor
               AND m.bucket > ISNULL((SELECT MAX(z.bucket) FROM metrics_1m AS z
                                       WHERE z.name = @name AND z.node_id = @node AND z.bucket >= @floor AND z.sum <= 0), '0001-01-01');
        """;

    // IX (completed_at) WHERE completed_at IS NOT NULL: dead and succeeded jobs have completed_at; the range starts at
    // the attachment's completion, so it is short (the scan deadline bounds how long an attachment stays pending).
    private const string LastEndedJobSql = """
        SELECT TOP (1) j.state
          FROM jobs AS j
         WHERE j.completed_at >= @since AND j.dedupe_key = @key AND j.type = @type
         ORDER BY j.completed_at DESC;
        """;

    // IX_attachments_by_state (scan_status, created_at) WHERE scan_status IN (2, 3, 4): one range. The state is a literal
    // on purpose: SQL Server does not match a parameterized predicate to a filtered index, and would scan the table.
    private const string CountFailedSinceSql =
        "SELECT COUNT_BIG(*) FROM attachments WHERE scan_status = 3 AND created_at >= @since;";

    private const string CountSkippedSinceSql =
        "SELECT COUNT_BIG(*) FROM attachments WHERE scan_status = 4 AND created_at >= @since;";

    /// <summary>
    /// The attachment with its session and parts, or null when the row is gone or condemned (<c>deleted_at</c> set: a
    /// cancelled upload, a deleted message's file, an unbound file past its lifetime). A condemned row is never checked: its
    /// content is on its way out (the cancel or the sweeper removes it), so the job is done with it.
    /// </summary>
    public Task<CheckSubject?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        ReadSubjectAsync(LoadSql, id, cancellationToken);

    /// <summary>
    /// As <see cref="LoadAsync"/>, also for a condemned row: only for what a committed final state
    /// still owes whatever happened to the row since (the sweeper's late audit line of a harmful row).
    /// </summary>
    public Task<CheckSubject?> LoadIncludingCondemnedAsync(Guid id, CancellationToken cancellationToken) =>
        ReadSubjectAsync(LoadIncludingCondemnedSql, id, cancellationToken);

    private async Task<CheckSubject?> ReadSubjectAsync(string sql, Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(sql, connection);
        AddId(command, "@id", id);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        AttachmentKind kind = (AttachmentKind)reader.GetByte(0);
        Guid? thumbnailOf = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false) ? null : MessageIdStorage.FromBytes((byte[])reader.GetValue(1));
        Guid uploaderId = reader.GetGuid(2);
        long size = reader.GetInt64(3);
        string key = reader.GetString(4);
        ScanStatus state = (ScanStatus)reader.GetByte(5);
        bool contentDeleted = reader.GetInt32(6) == 1;
        // NULL stays null: a bare "? null : (byte[])" would type the null as byte[] and turn it into an empty, present hash.
        ReadOnlyMemory<byte>? sha = await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false) ? (ReadOnlyMemory<byte>?)null : (byte[])reader.GetValue(7);
        DateTime created = DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc);
        int? partSize = await reader.IsDBNullAsync(9, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt32(9);
        int? partCount = await reader.IsDBNullAsync(10, cancellationToken).ConfigureAwait(false) ? null : reader.GetInt32(10);
        string mediaType = reader.GetString(11);

        var parts = new List<RecordedPart>();
        if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                parts.Add(new RecordedPart(reader.GetInt32(0), reader.GetInt32(1), (byte[])reader.GetValue(2)));
            }
        }

        return new CheckSubject(id, kind, thumbnailOf, uploaderId, size, key, state, contentDeleted, sha, created, partSize, partCount, parts, mediaType);
    }

    /// <summary>
    /// True while <paramref name="claim"/> is still the job's live claim (the queue's fencing token): a worker whose claim
    /// went stale and was taken over writes no verdict.
    /// </summary>
    public async Task<bool> IsClaimHeldAsync(ClaimedJob claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(ClaimHeldSql, connection);
        command.Parameters.Add("@job", SqlDbType.UniqueIdentifier).Value = claim.Id;
        command.Parameters.Add("@attempts", SqlDbType.Int).Value = claim.Attempts;
        object? count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture) == 1;
    }

    /// <summary>Deletes the upload session (its parts go by cascade) once the check is decided. Idempotent.</summary>
    public async Task DeleteSessionAsync(Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(DeleteSessionSql, connection);
        AddId(command, "@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A file's thumbnail: id, key and whether its content is already deleted; null when it has none.</summary>
    public async Task<(Guid Id, string ObjectKey, bool ContentDeleted)?> FindThumbnailAsync(Guid fileId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(ThumbnailSql, connection);
        AddId(command, "@id", fileId);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return (MessageIdStorage.FromBytes((byte[])reader.GetValue(0)), reader.GetString(1), reader.GetInt32(2) == 1);
    }

    /// <summary>The scan state of attachment <paramref name="id"/> now (a thumbnail's file), or null when the row is gone.</summary>
    public async Task<ScanStatus?> ReadStateAsync(Guid id, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(ParentStateSql, connection);
        AddId(command, "@id", id);
        object? state = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return state is null or DBNull ? null : (ScanStatus)Convert.ToByte(state, CultureInfo.InvariantCulture);
    }

    /// <summary>Records that the row's content is gone from the share (K7: the row stays). Idempotent.</summary>
    public async Task MarkContentDeletedAsync(Guid id, DateTime now, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(MarkContentDeletedSql, connection);
        AddId(command, "@id", id);
        AddTime(command, "@now", now);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the audit line of a harmful file once (system action, no actor). <paramref name="data"/> is JSON with the
    /// sender's id, the file's type, size and hash and the scanner's answer only: never the file's name, its conversation
    /// or its message (K11 (a); an administrator reads this line).
    /// </summary>
    public async Task WriteHarmfulAuditAsync(Guid id, string data, DateTime now, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(AuditSql, connection);
        command.Parameters.Add("@audit_id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = HarmfulAuditAction;
        command.Parameters.Add("@target", SqlDbType.NVarChar, 128).Value = id.ToString("D", CultureInfo.InvariantCulture);
        command.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = data;
        AddTime(command, "@now", now);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The audit line of a harmful row whose finisher ended before it wrote one (<see cref="FileCheckProcessor.RecordMissedHarmfulAuditAsync"/>):
    /// written only when the row has none and was decided harmful before <paramref name="decidedBefore"/>.
    /// </summary>
    public async Task<MissedAudit> WriteMissedHarmfulAuditAsync(Guid id, string data, DateTime now, DateTime decidedBefore, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(MissedAuditSql, connection);
        command.Parameters.Add("@audit_id", SqlDbType.UniqueIdentifier).Value = SequentialGuid.Next();
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = HarmfulAuditAction;
        command.Parameters.Add("@target", SqlDbType.NVarChar, 128).Value = id.ToString("D", CultureInfo.InvariantCulture);
        command.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = data;
        AddId(command, "@id", id);
        AddTime(command, "@now", now);
        AddTime(command, "@before", decidedBefore);
        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture) switch
        {
            1 => MissedAudit.Written,
            2 => MissedAudit.TooYoung,
            _ => MissedAudit.NotNeeded,
        };
    }

    /// <summary>Pending attachments completed before <paramref name="youngerThan"/> that have no live check job, oldest first.</summary>
    public async Task<IReadOnlyList<OrphanAttachment>> ListOrphansAsync(DateTime youngerThan, int limit, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(OrphansSql, connection);
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        AddTime(command, "@young", youngerThan);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<OrphanAttachment>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new OrphanAttachment(
                MessageIdStorage.FromBytes((byte[])reader.GetValue(0)),
                DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)));
        }

        return rows;
    }

    /// <summary>
    /// Pending attachments completed at or before <paramref name="completedBy"/> (their scan deadline passed), oldest first,
    /// whatever their check job does: the maintenance ends them "could not be scanned" (timed out).
    /// </summary>
    public async Task<IReadOnlyList<Guid>> ListPendingPastAsync(DateTime completedBy, int limit, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(PendingPastSql, connection);
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        AddTime(command, "@past", completedBy);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(MessageIdStorage.FromBytes((byte[])reader.GetValue(0)));
        }

        return rows;
    }

    /// <summary>
    /// What a node's running service says about its stuck provider calls, from its minute series
    /// <paramref name="seriesName"/> (<c>yanki doctor</c> runs in another process): null when the node wrote no row since
    /// <paramref name="recent"/> (the service is not running, or cannot write to SQL); otherwise the number in its latest
    /// row and, when that is not 0, the minute from which it has not been 0 (not before <paramref name="floor"/>).
    /// </summary>
    public async Task<(int Count, DateTime? Since)?> ReadStuckCallsAsync(
        string nodeId,
        string seriesName,
        DateTime recent,
        DateTime floor,
        CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(StuckCallsSql, connection);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 64).Value = seriesName;
        command.Parameters.Add("@node", SqlDbType.NVarChar, 128).Value = nodeId;
        AddTime(command, "@recent", recent);
        AddTime(command, "@floor", floor);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        int count = (int)Math.Round(reader.GetDouble(0));
        DateTime? since = await reader.IsDBNullAsync(1, cancellationToken).ConfigureAwait(false)
            ? null
            : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
        return (count, since);
    }

    /// <summary>The state of the attachment's most recently ended check job since <paramref name="since"/>; null when none ended.</summary>
    public async Task<JobState?> LastEndedCheckJobAsync(Guid id, DateTime since, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(LastEndedJobSql, connection);
        command.Parameters.Add("@key", SqlDbType.NVarChar, 200).Value = FileJobs.CheckDedupeKey(id);
        command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = FileJobs.CheckJobType;
        AddTime(command, "@since", since);
        object? state = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return state is null or DBNull ? null : (JobState)Convert.ToInt32(state, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// How many attachments completed since <paramref name="since"/> are in <paramref name="state"/> (doctor's signal):
    /// <see cref="ScanStatus.Failed"/> or <see cref="ScanStatus.Skipped"/> only.
    /// </summary>
    public async Task<long> CountSinceAsync(ScanStatus state, DateTime since, CancellationToken cancellationToken)
    {
        string sql = state switch
        {
            ScanStatus.Failed => CountFailedSinceSql,
            ScanStatus.Skipped => CountSkippedSinceSql,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Only the failed and not-scanned states are counted."),
        };

        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqlCommand command = Command(sql, connection);
        AddTime(command, "@since", since);
        object? count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(count, CultureInfo.InvariantCulture);
    }

    private SqlCommand Command(string sql, SqlConnection connection) =>
        new(sql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };

    private static void AddId(SqlCommand command, string name, Guid id) =>
        command.Parameters.Add(name, SqlDbType.Binary, 16).Value = MessageIdStorage.ToBytes(id);

    private static void AddTime(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}
