using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Core.Ids;
using Yanki.Data.Modeling;
using Yanki.Tools.Shared;

namespace Yanki.Seed;

/// <summary>How seeded sessions are timed (plan T12: short absolute lifetime).</summary>
/// <param name="Lifetime">How long a seeded session stays usable from now.</param>
/// <param name="ServerAbsoluteLifetime">
/// The server's <c>Yanki:Identity:Sessions:AbsoluteLifetimeDays</c>. The server extends a used session to
/// <c>issued_at + absolute</c> at most, so <c>issued_at</c> is set to <c>now + lifetime − absolute</c>: the server's
/// own cap then ends the session at <c>now + lifetime</c>, whatever its sliding lifetime.
/// </param>
internal sealed record SessionTiming(TimeSpan Lifetime, TimeSpan ServerAbsoluteLifetime);

/// <summary>
/// Writes the plan into a marked database, phase by phase, each phase resumable. Rows go in with
/// <see cref="SqlBulkCopy"/> in clustered key order (ordinal order of the seeded ids, then <c>seq</c>); the
/// constraints stay trusted (<see cref="SqlBulkCopyOptions.CheckConstraints"/>). The last days of history are then
/// inserted in time order across conversations, which splits pages the way production inserts do.
/// </summary>
internal sealed class SeedWriter(SeedDatabase database, SeedPlan plan, SeedIds ids, DateTime anchor, TextWriter output)
{
    private const string SenderIndex = "IX_messages_sender_id_client_msg_id";

    private readonly SeedParameters _p = plan.Parameters;

    // M3 shape: the id of each conversation's latest root (written in seq order), and the reactions rows of the
    // messages of the current transaction, in message id order.
    private byte[]?[]? _lastRoot;
    private readonly List<(byte[] MessageId, Guid UserId, DateTime At)> _reactions = [];

    /// <summary>Rows per bulk transaction of the message phase (whole conversations; a big one may exceed it).</summary>
    public int BatchRows { get; init; } = 200_000;

    /// <summary>Rows per transaction of the interleaved tail.</summary>
    public int TailBatchRows { get; init; } = 2_000;

    /// <summary>Leave the sender index enabled during the bulk load (slower; no rebuild afterwards).</summary>
    public bool KeepIndexes { get; init; }

    private DateTime HistoryStart => anchor - TimeSpan.FromDays(_p.Days);

    private DateTime TailStart => anchor - TimeSpan.FromDays(_p.TailDays);

    public async Task RunAsync(SeedState state, SessionTiming timing, byte[] secret, CancellationToken cancellationToken)
    {
        int phase = state.Phase;
        long progress = state.Progress;
        if (_p.M3Shape)
        {
            // A reply needs its root's id, which only the process that wrote the root holds.
            if (phase > SeedPhase.BulkMessages || (phase == SeedPhase.BulkMessages && progress > 0))
            {
                throw new InvalidOperationException("The M3 shape cannot resume inside or after the message phase; seed a new database.");
            }

            _lastRoot = new byte[]?[plan.ConversationCount];
        }

        if (phase <= SeedPhase.Identity)
        {
            await WriteIdentityAsync(cancellationToken);
            phase = SeedPhase.Sessions;
            progress = 0;
        }

        if (phase <= SeedPhase.Sessions)
        {
            await database.AssertOnlySeededIdentitiesAsync(ids, cancellationToken);
            await WriteSessionsAsync(timing, secret, SeedPhase.Conversations, cancellationToken);
            phase = SeedPhase.Conversations;
            progress = 0;
        }

        if (phase <= SeedPhase.Conversations)
        {
            await WriteConversationsAsync(cancellationToken);
            phase = SeedPhase.BulkMessages;
            progress = 0;
        }

        if (_p.IndexOnly)
        {
            // The messages go only into the search index ('yanki-seed index').
            await using SqlConnection connection = await database.OpenAsync(cancellationToken);
            await SeedDatabase.SetProgressAsync(connection, null, SeedPhase.Done, 0, cancellationToken);
            return;
        }

        if (phase <= SeedPhase.BulkMessages)
        {
            await WriteBulkMessagesAsync((int)progress, cancellationToken);
            phase = SeedPhase.RebuildIndexes;
            progress = 0;
        }

        if (phase <= SeedPhase.RebuildIndexes)
        {
            await RebuildSenderIndexAsync(cancellationToken);
            phase = SeedPhase.Tail;
            progress = 0;
        }

        if (phase <= SeedPhase.Tail)
        {
            await WriteTailAsync(progress, cancellationToken);
            if (_p.M3Shape)
            {
                await WriteThreadMetaAsync(cancellationToken);
            }
        }
    }

    /// <summary>The M3 shape's thread summaries, from the replies as written (one set-based statement).</summary>
    private async Task WriteThreadMetaAsync(CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.thread_meta WITH (TABLOCK)
                (root_message_id, conversation_id, reply_count, last_reply_seq, last_reply_at, participant_count)
            SELECT m.parent_id, MIN(m.conversation_id), COUNT(*), MAX(m.seq), MAX(m.created_at), 0
            FROM dbo.messages AS m
            WHERE m.parent_id IS NOT NULL
            GROUP BY m.parent_id;
            """,
            connection)
        { CommandTimeout = 0 };
        int rows = await command.ExecuteNonQueryAsync(cancellationToken);
        await output.WriteLineAsync(
            $"thread_meta: {rows.ToString(CultureInfo.InvariantCulture)} roots in {clock.Elapsed.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)} s");
    }

    /// <summary>
    /// Replaces every seeded session (the <see cref="LoadSessionTokens.SessionSourceTag"/> rows) with fresh ones;
    /// used after a restore, when the seeded sessions have expired. Touches no other row.
    /// </summary>
    public async Task RegenerateSessionsAsync(SessionTiming timing, byte[] secret, CancellationToken cancellationToken, int devices = 1)
    {
        await using (SqlConnection connection = await database.OpenAsync(cancellationToken))
        {
            while (true)
            {
                await using var delete = new SqlCommand(
                    "DELETE TOP (5000) FROM dbo.sessions WHERE user_agent = @tag;",
                    connection)
                { CommandTimeout = 600 };
                delete.Parameters.Add("@tag", SqlDbType.NVarChar, 512).Value = LoadSessionTokens.SessionSourceTag;
                if (await delete.ExecuteNonQueryAsync(cancellationToken) < 5000)
                {
                    break;
                }
            }
        }

        await WriteSessionsAsync(timing, secret, nextPhase: null, cancellationToken, devices);
    }

    private async Task WriteIdentityAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        DateTime start = HistoryStart;

        await using (var command = new SqlCommand(
            """
            INSERT INTO dbo.identity_sources (id, kind, name, home_domain, config, enabled, created_at, updated_at)
            VALUES (@source, 0, @name, @domain, NULL, 1, @at, @at);
            INSERT INTO dbo.teams (id, home_domain, slug, name, is_private, archived, created_at, updated_at)
            VALUES (@team, @domain, N'load', N'load', 0, 0, @at, @at);
            """,
            connection,
            transaction))
        {
            command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = ids.Other(0);
            command.Parameters.Add("@team", SqlDbType.UniqueIdentifier).Value = ids.Other(1);
            command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = SeedDatabase.IdentitySourceName;
            command.Parameters.Add("@domain", SqlDbType.NVarChar, 255).Value = SeedDatabase.HomeDomain;
            SeedDatabase.AddTime(command, "@at", start);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        int user = 0;
        Guid source = ids.Other(0);
        var rows = new RowSource(
            ["id", "identity_source_id", "home_domain", "user_name", "display_name", "state", "is_org_admin", "is_org_admin_granted", "is_bot", "created_at", "updated_at"],
            [typeof(Guid), typeof(Guid), typeof(string), typeof(string), typeof(string), typeof(byte), typeof(bool), typeof(bool), typeof(bool), typeof(DateTime), typeof(DateTime)],
            row =>
            {
                if (user >= _p.Users)
                {
                    return false;
                }

                string ordinal = user.ToString("D6", CultureInfo.InvariantCulture);
                row[0] = ids.User(user);
                row[1] = source;
                row[2] = SeedDatabase.HomeDomain;
                row[3] = "load-" + ordinal;
                row[4] = "Load User " + ordinal;
                row[5] = (byte)UserState.Active;
                row[6] = false;
                row[7] = false;
                row[8] = false;
                row[9] = start;
                row[10] = start;
                user++;
                return true;
            });
        await BulkAsync(connection, transaction, "dbo.users", rows, "id", tableLock: true, cancellationToken);
        await SeedDatabase.SetProgressAsync(connection, transaction, SeedPhase.Sessions, 0, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await output.WriteLineAsync($"identity: {_p.Users.ToString(CultureInfo.InvariantCulture)} users");
    }

    /// <remarks>
    /// M5 (P39 b): <paramref name="devices"/> sessions per user, one per device; device 0's session is the one a single
    /// device has always had (its id and token), device <c>d</c>'s id is the session sequence <c>d * users + user</c>
    /// and its token <see cref="LoadSessionTokens.DeriveToken(ReadOnlySpan{byte}, long, int)"/>.
    /// </remarks>
    private async Task WriteSessionsAsync(SessionTiming timing, byte[] secret, int? nextPhase, CancellationToken cancellationToken, int devices = 1)
    {
        DateTime now = DateTime.UtcNow;
        DateTime expires = now + timing.Lifetime;
        DateTime issued = expires - timing.ServerAbsoluteLifetime;

        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        int user = 0;
        var rows = new RowSource(
            ["id", "user_id", "token_hash", "issued_at", "expires_at", "last_seen_at", "user_agent", "auth_method"],
            [typeof(Guid), typeof(Guid), typeof(string), typeof(DateTime), typeof(DateTime), typeof(DateTime), typeof(string), typeof(byte)],
            row =>
            {
                if (user >= _p.Users * (long)devices)
                {
                    return false;
                }

                // The token exists only inside this expression; only its storage hash leaves it.
                int device = user / _p.Users;
                int ordinal = user % _p.Users;
                row[0] = ids.Session(user);
                row[1] = ids.User(ordinal);
                row[2] = LoadSessionTokens.StorageHash(LoadSessionTokens.DeriveToken(secret, ordinal, device));
                row[3] = issued;
                row[4] = expires;
                row[5] = now;
                row[6] = LoadSessionTokens.SessionSourceTag;
                row[7] = (byte)SessionAuthMethod.Unknown;
                user++;
                return true;
            });
        await BulkAsync(connection, transaction, "dbo.sessions", rows, "id", tableLock: false, cancellationToken);
        if (nextPhase is { } phase)
        {
            await SeedDatabase.SetProgressAsync(connection, transaction, phase, 0, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        await output.WriteLineAsync(
            $"sessions: {(_p.Users * (long)devices).ToString(CultureInfo.InvariantCulture)} seeded sessions ({devices.ToString(CultureInfo.InvariantCulture)} per user), usable until {expires.ToString("u", CultureInfo.InvariantCulture)}");
    }

    private async Task WriteConversationsAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        DateTime start = HistoryStart;
        Guid team = ids.Other(1);

        int c = 0;
        var conversations = new RowSource(
            ["id", "type", "home_domain", "team_id", "slug", "title", "last_seq", "last_rev", "members_rev", "last_message_at", "archived", "created_by", "created_at", "updated_at"],
            [typeof(Guid), typeof(byte), typeof(string), typeof(Guid), typeof(string), typeof(string), typeof(long), typeof(long), typeof(long), typeof(DateTime), typeof(bool), typeof(Guid), typeof(DateTime), typeof(DateTime)],
            row =>
            {
                if (c >= plan.ConversationCount)
                {
                    return false;
                }

                ConversationType type = plan.Types[c];
                DateTime? last = LastMessageAt(c);
                row[0] = ids.Conversation(c);
                row[1] = (byte)type;
                row[2] = SeedDatabase.HomeDomain;
                row[3] = type == ConversationType.Channel ? team : null;
                row[4] = type == ConversationType.Channel ? plan.Titles[c] : null;
                row[5] = plan.Titles[c];
                row[6] = plan.MessageCount(c);
                row[7] = 0L;
                row[8] = 1L;
                row[9] = last;
                row[10] = false;
                row[11] = ids.User(plan.MembersOf(c)[0]);
                row[12] = start;
                row[13] = last ?? start;
                c++;
                return true;
            });
        await BulkAsync(connection, transaction, "dbo.conversations", conversations, "id", tableLock: true, cancellationToken);

        int d = 0;
        var pairs = new RowSource(
            ["conversation_id", "user_a", "user_b", "created_at"],
            [typeof(Guid), typeof(Guid), typeof(Guid), typeof(DateTime)],
            row =>
            {
                while (d < plan.ConversationCount && plan.Types[d] != ConversationType.Dm)
                {
                    d++;
                }

                if (d >= plan.ConversationCount)
                {
                    return false;
                }

                ReadOnlySpan<int> members = plan.MembersOf(d);
                (Guid a, Guid b) = DmPair.Order(ids.User(members[0]), ids.User(members[1]));
                row[0] = ids.Conversation(d);
                row[1] = a;
                row[2] = b;
                row[3] = start;
                d++;
                return true;
            });
        await BulkAsync(connection, transaction, "dbo.dm_pairs", pairs, "conversation_id", tableLock: true, cancellationToken);

        int mc = 0;
        int mi = 0;
        long memberships = 0;
        var members = new RowSource(
            ["conversation_id", "user_id", "role", "last_read_seq", "visible_from_seq", "mention_count", "muted", "notify_level", "joined_at"],
            [typeof(Guid), typeof(Guid), typeof(byte), typeof(long), typeof(long), typeof(int), typeof(bool), typeof(byte), typeof(DateTime)],
            row =>
            {
                while (mc < plan.ConversationCount && mi >= plan.MembersOf(mc).Length)
                {
                    mc++;
                    mi = 0;
                }

                if (mc >= plan.ConversationCount)
                {
                    return false;
                }

                int user = plan.MembersOf(mc)[mi];
                long lastSeq = plan.MessageCount(mc);
                SplitMix rng = SplitMix.For(_p.Seed, 8, mc, user);
                long unread = rng.NextDouble() < _p.UnreadFraction ? 1 + (long)(-Math.Log(rng.NextOpenDouble()) * 5) : 0;
                bool owner = plan.Types[mc] == ConversationType.Group && mi == 0;
                row[0] = ids.Conversation(mc);
                row[1] = ids.User(user);
                row[2] = (byte)(owner ? ConversationRole.Owner : ConversationRole.Member);
                row[3] = Math.Max(0, lastSeq - unread);
                row[4] = 1L;
                row[5] = 0;
                row[6] = false;
                row[7] = (byte)NotifyLevel.All;
                row[8] = start;
                mi++;
                memberships++;
                return true;
            });
        await BulkAsync(connection, transaction, "dbo.conversation_members", members, "conversation_id", tableLock: true, cancellationToken, "user_id");

        await SeedDatabase.SetProgressAsync(connection, transaction, SeedPhase.BulkMessages, 0, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await output.WriteLineAsync(
            $"conversations: {plan.ConversationCount.ToString(CultureInfo.InvariantCulture)}, memberships: {memberships.ToString(CultureInfo.InvariantCulture)}");
    }

    private async Task WriteBulkMessagesAsync(int fromConversation, CancellationToken cancellationToken)
    {
        if (!KeepIndexes)
        {
            await AlterSenderIndexAsync("DISABLE", cancellationToken);
        }

        long total = 0;
        for (int c = 0; c < fromConversation; c++)
        {
            total += plan.BulkCounts[c];
        }

        long all = plan.BulkCounts.Sum(value => (long)value);
        var clock = Stopwatch.StartNew();
        long written = 0;
        int next = fromConversation;
        while (next < plan.ConversationCount)
        {
            int first = next;
            long rows = 0;
            while (next < plan.ConversationCount && (rows == 0 || rows + plan.BulkCounts[next] <= BatchRows))
            {
                rows += plan.BulkCounts[next];
                next++;
            }

            await using SqlConnection connection = await database.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            if (rows > 0)
            {
                RowSource source = MessageRows(first, next);
                await BulkAsync(connection, transaction, "dbo.messages", source, "conversation_id", tableLock: true, cancellationToken, "seq");
                await WriteReactionsAsync(connection, transaction, tableLock: true, cancellationToken);
            }

            await SeedDatabase.SetProgressAsync(connection, transaction, SeedPhase.BulkMessages, next, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            total += rows;
            written += rows;
            double rate = written / Math.Max(clock.Elapsed.TotalSeconds, 0.001);
            await output.WriteLineAsync(
                $"messages (bulk): {total.ToString(CultureInfo.InvariantCulture)} / {all.ToString(CultureInfo.InvariantCulture)} " +
                $"({rate.ToString("F0", CultureInfo.InvariantCulture)} rows/s)");
        }

        await using (SqlConnection connection = await database.OpenAsync(cancellationToken))
        {
            await SeedDatabase.SetProgressAsync(connection, null, SeedPhase.RebuildIndexes, 0, cancellationToken);
        }
    }

    private async Task RebuildSenderIndexAsync(CancellationToken cancellationToken)
    {
        if (!KeepIndexes)
        {
            var clock = Stopwatch.StartNew();
            // The sort runs in the seed database, not in tempdb: at 500M rows the sort is ~15 GB, and tempdb belongs
            // to the whole instance (it stays grown until the service restarts).
            await AlterSenderIndexAsync("REBUILD WITH (DATA_COMPRESSION = PAGE, SORT_IN_TEMPDB = OFF)", cancellationToken);
            await output.WriteLineAsync($"index {SenderIndex} rebuilt in {clock.Elapsed.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture)} s");
        }

        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await SeedDatabase.SetProgressAsync(connection, null, SeedPhase.Tail, 0, cancellationToken);
    }

    /// <summary>
    /// The tail: every message of the last <see cref="SeedParameters.TailDays"/> days, in time order across all
    /// conversations, a few thousand rows per transaction. Each row lands at the end of its conversation's range,
    /// so consecutive rows touch different pages: the page splits of production inserts, not a bulk load.
    /// </summary>
    private async Task WriteTailAsync(long fromRow, CancellationToken cancellationToken)
    {
        var events = new List<TailRow>();
        DateTime from = TailStart;
        long span = (anchor - from).Ticks;
        long[] buffer = [];
        for (int c = 0; c < plan.ConversationCount; c++)
        {
            int n = plan.TailCounts[c];
            if (n == 0)
            {
                continue;
            }

            if (buffer.Length < n)
            {
                buffer = new long[n];
            }

            PartTimes(c, part: 1, n, from.Ticks, span, buffer);
            for (int i = 0; i < n; i++)
            {
                events.Add(new TailRow(buffer[i], c, plan.BulkCounts[c] + i + 1));
            }
        }

        events.Sort();
        var clock = Stopwatch.StartNew();
        long done = fromRow;
        while (done < events.Count)
        {
            int count = (int)Math.Min(TailBatchRows, events.Count - done);
            int index = (int)done;
            int end = index + count;
            var rows = new RowSource(MessageColumns, MessageTypes, row =>
            {
                if (index >= end)
                {
                    return false;
                }

                TailRow e = events[index++];
                FillMessage(row, e.Conversation, e.Seq, new DateTime(e.Ticks, DateTimeKind.Utc));
                return true;
            });

            await using SqlConnection connection = await database.OpenAsync(cancellationToken);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
            await BulkAsync(connection, transaction, "dbo.messages", rows, orderColumn: null, tableLock: false, cancellationToken);
            await WriteReactionsAsync(connection, transaction, tableLock: false, cancellationToken);
            done += count;
            await SeedDatabase.SetProgressAsync(connection, transaction, done >= events.Count ? SeedPhase.Done : SeedPhase.Tail, done, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (done % (TailBatchRows * 50L) < count || done >= events.Count)
            {
                await output.WriteLineAsync(
                    $"messages (tail, interleaved): {done.ToString(CultureInfo.InvariantCulture)} / {events.Count.ToString(CultureInfo.InvariantCulture)} " +
                    $"({((done - fromRow) / Math.Max(clock.Elapsed.TotalSeconds, 0.001)).ToString("F0", CultureInfo.InvariantCulture)} rows/s)");
            }
        }

        if (events.Count == 0)
        {
            await using SqlConnection connection = await database.OpenAsync(cancellationToken);
            await SeedDatabase.SetProgressAsync(connection, null, SeedPhase.Done, 0, cancellationToken);
        }
    }

    private static readonly string[] M2Columns =
        ["conversation_id", "seq", "id", "sender_id", "kind", "body", "metadata", "client_msg_id", "created_at"];

    private static readonly Type[] M2Types =
        [typeof(Guid), typeof(long), typeof(byte[]), typeof(Guid), typeof(byte), typeof(string), typeof(string), typeof(Guid), typeof(DateTime)];

    private static readonly string[] M3Columns = [.. M2Columns, "parent_id", "reaction_summary"];

    private static readonly Type[] M3Types = [.. M2Types, typeof(byte[]), typeof(string)];

    private static readonly string[] ReactionColumns = ["message_id", "user_id", "emoji", "created_at"];

    private static readonly Type[] ReactionTypes = [typeof(byte[]), typeof(Guid), typeof(string), typeof(DateTime)];

    // The one emoji of the M3 shape (U+1F44D).
    private const string Emoji = "\U0001F44D";

    private string[] MessageColumns => _p.M3Shape ? M3Columns : M2Columns;

    private Type[] MessageTypes => _p.M3Shape ? M3Types : M2Types;

    /// <summary>Bulk-copies (then forgets) the reactions rows of the messages written in this transaction.</summary>
    private async Task WriteReactionsAsync(SqlConnection connection, SqlTransaction transaction, bool tableLock, CancellationToken cancellationToken)
    {
        if (_reactions.Count == 0)
        {
            return;
        }

        int index = 0;
        var rows = new RowSource(ReactionColumns, ReactionTypes, row =>
        {
            if (index >= _reactions.Count)
            {
                return false;
            }

            (byte[] message, Guid user, DateTime at) = _reactions[index++];
            row[0] = message;
            row[1] = user;
            row[2] = Emoji;
            row[3] = at;
            return true;
        });
        await BulkAsync(connection, transaction, "dbo.reactions", rows, "message_id", tableLock, cancellationToken, "user_id");
        _reactions.Clear();
    }

    /// <summary>The bulk rows of conversations [<paramref name="first"/>, <paramref name="end"/>), clustered order.</summary>
    private RowSource MessageRows(int first, int end)
    {
        int c = first;
        int i = 0;
        long[] buffer = [];
        DateTime from = HistoryStart;
        long span = (TailStart - from).Ticks;
        bool timed = false;
        return new RowSource(MessageColumns, MessageTypes, row =>
        {
            while (c < end && i >= plan.BulkCounts[c])
            {
                c++;
                i = 0;
                timed = false;
            }

            if (c >= end)
            {
                return false;
            }

            if (!timed)
            {
                int n = plan.BulkCounts[c];
                if (buffer.Length < n)
                {
                    buffer = new long[n];
                }

                PartTimes(c, part: 0, n, from.Ticks, span, buffer);
                timed = true;
            }

            FillMessage(row, c, i + 1, new DateTime(buffer[i], DateTimeKind.Utc));
            i++;
            return true;
        });
    }

    private void FillMessage(object?[] row, int conversation, long seq, DateTime createdAt)
    {
        SplitMix rng = SplitMix.For(_p.Seed, 9, conversation, seq);
        ReadOnlySpan<int> members = plan.MembersOf(conversation);
        int sender = members[rng.NextInt(members.Length)];
        row[0] = ids.Conversation(conversation);
        row[1] = seq;

        // The message id comes from the process's single monotonic UUIDv7 source (rows are written in time order
        // within each phase, so the id index appends; the id's time is the seeding time, not created_at).
        row[2] = MessageIdStorage.ToBytes(UuidV7.Shared.Next());
        row[3] = ids.User(sender);
        row[4] = (byte)MessageKind.Text;
        row[5] = TextGenerator.Body(ref rng, _p.BodyMedian, _p.BodySigma);
        row[6] = rng.NextDouble() < _p.MetadataFraction
            ? "{\"seed\":{\"k\":" + rng.NextInt(1000).ToString(CultureInfo.InvariantCulture) + "}}"
            : null;
        row[7] = rng.NextGuid();
        row[8] = createdAt;
        if (_lastRoot is not null)
        {
            FillM3(row, conversation, seq, createdAt, members);
        }
    }

    /// <summary>
    /// The M3 shape's columns of a row FillMessage just filled: seq 1 mod 3 is a root, the others reply to the latest
    /// root (at most two rows back in seq order); two distinct reactors, the first listed in an incomplete summary.
    /// </summary>
    private void FillM3(object?[] row, int conversation, long seq, DateTime createdAt, ReadOnlySpan<int> members)
    {
        var id = (byte[])row[2]!;
        if ((seq - 1) % 3 == 0)
        {
            row[9] = null;
            _lastRoot![conversation] = id;
        }
        else
        {
            row[9] = _lastRoot![conversation] ?? throw new InvalidOperationException("A reply was written before its root.");
        }

        SplitMix rng = SplitMix.For(_p.Seed, 12, conversation, seq);
        Guid first = ids.User(members[rng.NextInt(members.Length)]);
        Guid? second = null;
        if (members.Length > 1)
        {
            Guid other;
            do
            {
                other = ids.User(members[rng.NextInt(members.Length)]);
            }
            while (other == first);
            second = other;
        }

        int count = second is null ? 1 : 2;
        row[10] = "[[\"" + Emoji + "\"," + count.ToString(CultureInfo.InvariantCulture) + ",\"" + first.ToString("D") + "\"]]";
        if (second is { } s && new System.Data.SqlTypes.SqlGuid(s).CompareTo(new System.Data.SqlTypes.SqlGuid(first)) < 0)
        {
            _reactions.Add((id, s, createdAt));
            _reactions.Add((id, first, createdAt));
        }
        else
        {
            _reactions.Add((id, first, createdAt));
            if (second is { } t)
            {
                _reactions.Add((id, t, createdAt));
            }
        }
    }

    /// <summary>
    /// The creation times of one part (0 bulk, 1 tail) of a conversation, ascending: sorted uniform order statistics
    /// generated from the largest down, so no sort is needed and the first draw is the newest message.
    /// </summary>
    private void PartTimes(int conversation, int part, int n, long fromTicks, long spanTicks, long[] buffer)
    {
        SplitMix rng = SplitMix.For(_p.Seed, 10 + part, conversation);
        double current = 1.0;
        for (int k = n; k >= 1; k--)
        {
            current *= Math.Pow(rng.NextOpenDouble(), 1.0 / k);
            long ticks = fromTicks + (long)(current * spanTicks);
            buffer[k - 1] = ticks - (ticks % TimeSpan.TicksPerMillisecond);
        }
    }

    private DateTime? LastMessageAt(int conversation)
    {
        int tail = plan.TailCounts[conversation];
        int bulk = plan.BulkCounts[conversation];
        if (tail == 0 && bulk == 0)
        {
            return null;
        }

        int part = tail > 0 ? 1 : 0;
        int n = tail > 0 ? tail : bulk;
        DateTime from = part == 1 ? TailStart : HistoryStart;
        DateTime to = part == 1 ? anchor : TailStart;
        SplitMix rng = SplitMix.For(_p.Seed, 10 + part, conversation);
        double newest = Math.Pow(rng.NextOpenDouble(), 1.0 / n);
        long ticks = from.Ticks + (long)(newest * (to - from).Ticks);
        return new DateTime(ticks - (ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private async Task AlterSenderIndexAsync(string action, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);

        // The index name is a constant of the product's model; the action is one of two constants above.
        await using var command = new SqlCommand(
            $"""
            IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.messages') AND name = N'{SenderIndex}')
                ALTER INDEX [{SenderIndex}] ON dbo.messages {action};
            """,
            connection)
        { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task BulkAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string table,
        RowSource rows,
        string? orderColumn,
        bool tableLock,
        CancellationToken cancellationToken,
        string? secondOrderColumn = null)
    {
        SqlBulkCopyOptions options = SqlBulkCopyOptions.CheckConstraints;
        if (tableLock)
        {
            options |= SqlBulkCopyOptions.TableLock;
        }

        using var bulk = new SqlBulkCopy(connection, options, transaction)
        {
            DestinationTableName = table,
            BulkCopyTimeout = 0,
            EnableStreaming = true,
            BatchSize = 0,
        };
        for (int i = 0; i < rows.FieldCount; i++)
        {
            bulk.ColumnMappings.Add(rows.GetName(i), rows.GetName(i));
        }

        if (orderColumn is not null)
        {
            bulk.ColumnOrderHints.Add(orderColumn, SortOrder.Ascending);
            if (secondOrderColumn is not null)
            {
                bulk.ColumnOrderHints.Add(secondOrderColumn, SortOrder.Ascending);
            }
        }

        await bulk.WriteToServerAsync(rows, cancellationToken);
    }

    private readonly record struct TailRow(long Ticks, int Conversation, long Seq) : IComparable<TailRow>
    {
        public int CompareTo(TailRow other)
        {
            int byTime = Ticks.CompareTo(other.Ticks);
            if (byTime != 0)
            {
                return byTime;
            }

            int byConversation = Conversation.CompareTo(other.Conversation);
            return byConversation != 0 ? byConversation : Seq.CompareTo(other.Seq);
        }
    }
}
