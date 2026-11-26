using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Yanki.Core.Domain;
using Yanki.Core.Identity;
using Yanki.Data;

namespace Yanki.Identity.Directory;

/// <summary>An identity source row.</summary>
internal sealed record DirectorySource(Guid Id, IdentitySourceKind Kind, string Name, string HomeDomain, bool Enabled, string? Config)
{
    /// <summary>Never prints the configuration.</summary>
    public override string ToString() => $"DirectorySource {{ Id = {Id}, Kind = {Kind}, Enabled = {Enabled} }}";
}

/// <summary>A <c>users</c> row as a sign-in path needs it.</summary>
internal sealed record UserRow(
    Guid Id,
    Guid IdentitySourceId,
    string? ExternalId,
    string HomeDomain,
    string UserName,
    string DisplayName,
    UserState State,
    bool IsOrgAdmin,
    bool IsOrgAdminGranted)
{
    public DirectoryUser ToDirectoryUser() =>
        new(Id, IdentitySourceId, HomeDomain, UserName, DisplayName, State, IsOrgAdmin || IsOrgAdminGranted);

    public override string ToString() => $"UserRow {{ Id = {Id}, State = {State} }}";
}

/// <summary>What <see cref="DirectoryStore.ApplyAsync"/> did.</summary>
internal sealed record ApplyResult(SyncPlan Plan, IReadOnlyDictionary<Guid, UserRow> Users);

/// <summary>
/// SQL of the directory area: identity sources, users of directory sources, the sync report in
/// <c>audit_logs</c>, and the sessions that still need revoking. Plain ADO.NET like the job queue: the
/// writes need an application lock, a temp table and one set-based statement each.
/// </summary>
/// <remarks>
/// Every write of directory users of one home domain (a full sync of any source and a single-user
/// refresh at sign-in that has something to write) runs in a transaction that holds the application lock
/// <c>yanki-directory-write:&lt;home domain&gt;</c>, so the planner sees the names and SIDs of every source
/// exactly as they are when it writes, and compares names with the column's collation (K8: a collision is
/// found, never hit as a unique-index error).
/// </remarks>
internal sealed class DirectoryStore(SqlConnectionSource connections, TimeProvider timeProvider, IOptions<DirectoryOptions> options)
{
    /// <summary><c>audit_logs.action</c> of a sync report.</summary>
    public const string SyncReportAction = "directory.sync";

    /// <summary><c>audit_logs.target_type</c> of a sync report.</summary>
    public const string SourceTargetType = "identity_source";

    private const string UserColumns =
        "u.id, u.identity_source_id, u.external_id, u.home_domain, u.user_name, u.display_name, u.state, u.is_org_admin, u.is_org_admin_granted";

    private const string StoredUserColumns =
        "id, external_id, user_name, sid, upn, display_name, email, title, department, state, is_org_admin, is_org_admin_granted, updated_at";

    private readonly DirectoryOptions _options = options.Value;

    /// <summary>Opens a connection to the Yanki database.</summary>
    public Task<SqlConnection> OpenAsync(CancellationToken cancellationToken) => connections.OpenAsync(cancellationToken);

    /// <summary>Opens an unpooled connection without connect retries, for the doctor.</summary>
    public Task<SqlConnection> OpenProbeAsync(CancellationToken cancellationToken) => connections.OpenProbeAsync(cancellationToken);

    /// <summary>Active Directory sources, optionally only the enabled ones, ordered by name.</summary>
    public async Task<IReadOnlyList<DirectorySource>> ListActiveDirectorySourcesAsync(bool enabledOnly, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            "SELECT id, kind, name, home_domain, enabled, config FROM identity_sources WHERE kind = @kind AND (@all = 1 OR enabled = 1) ORDER BY name;",
            connection);
        command.Parameters.Add("@kind", SqlDbType.TinyInt).Value = (byte)IdentitySourceKind.ActiveDirectory;
        command.Parameters.Add("@all", SqlDbType.Bit).Value = !enabledOnly;
        return await ReadSourcesAsync(command, cancellationToken);
    }

    /// <summary>One source of any kind, or null.</summary>
    public async Task<DirectorySource?> GetSourceAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            "SELECT id, kind, name, home_domain, enabled, config FROM identity_sources WHERE id = @id;", connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = sourceId;
        IReadOnlyList<DirectorySource> sources = await ReadSourcesAsync(command, cancellationToken);
        return sources.Count == 1 ? sources[0] : null;
    }

    /// <summary>The user whose primary SID is <paramref name="sid"/>.</summary>
    public async Task<UserRow?> FindBySidAsync(string sid, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command($"SELECT {UserColumns} FROM users AS u WHERE u.sid = @sid;", connection);
        command.Parameters.Add("@sid", SqlDbType.NVarChar, 184).Value = sid;
        return await ReadUserAsync(command, cancellationToken);
    }

    /// <summary>The user of <paramref name="sourceId"/> whose external id is <paramref name="externalId"/>.</summary>
    public async Task<UserRow?> FindByExternalIdAsync(Guid sourceId, string externalId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            $"SELECT {UserColumns} FROM users AS u WHERE u.identity_source_id = @src AND u.external_id = @ext;", connection);
        command.Parameters.Add("@src", SqlDbType.UniqueIdentifier).Value = sourceId;
        command.Parameters.Add("@ext", SqlDbType.NVarChar, 256).Value = externalId;
        return await ReadUserAsync(command, cancellationToken);
    }

    /// <summary>
    /// Plans and applies <paramref name="accounts"/> to the users of <paramref name="source"/> under the
    /// home domain's write lock, in one transaction. A full sync also writes its report in that
    /// transaction (built by <paramref name="report"/> from the plan).
    /// </summary>
    /// <remarks>
    /// For a full sync, <c>readStartedAt</c> is when the directory read began: rows written after it (a sign-in
    /// refresh during the read) are newer than the read and left alone (<see cref="SyncPlanner.Plan"/>).
    /// </remarks>
    /// <exception cref="TimeoutException">The write lock was not granted in time.</exception>
    public async Task<ApplyResult> ApplyAsync(
        DirectorySource source,
        IReadOnlyCollection<DirectoryAccount> accounts,
        IReadOnlySet<Guid> admins,
        bool fullSync,
        Func<SyncPlan, string>? report,
        DateTime? readStartedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(accounts);
        if (!fullSync && accounts.Count != 1)
        {
            throw new ArgumentException("A refresh applies exactly one account.", nameof(accounts));
        }

        DirectoryAccount? single = fullSync ? null : accounts.First();
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);

        if (single is not null)
        {
            // A refresh runs on every sign-in and almost always changes nothing: plan from plain reads first
            // and take the home domain's write lock only when there is something to write.
            (List<StoredUser> readUsers, SyncPlan readPlan) =
                await LoadAndPlanAsync(connection, null, source, accounts, admins, fullSync, single, readStartedAt, cancellationToken);
            if (readPlan.Inserts.Count + readPlan.Updates.Count == 0)
            {
                return Result(source, readPlan, readUsers, fullSync);
            }
        }

        DateTime now = Now();
        await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        // A sign-in waits no longer than its own limit (the caller's token bounds it too).
        TimeSpan lockTimeout = fullSync || _options.SignInTimeout >= _options.WriteLockTimeout ? _options.WriteLockTimeout : _options.SignInTimeout;
        if (!await SqlAppLock.TryAcquireTransactionLockAsync(connection, transaction, WriteLockResource(source.HomeDomain), lockTimeout, cancellationToken))
        {
            throw new TimeoutException("The directory write lock was not granted in time.");
        }

        (List<StoredUser> sourceUsers, SyncPlan plan) =
            await LoadAndPlanAsync(connection, transaction, source, accounts, admins, fullSync, single, readStartedAt, cancellationToken);
        if (plan.Inserts.Count + plan.Updates.Count > 0)
        {
            await WritePlanAsync(connection, transaction, source, plan, now, cancellationToken);
        }

        if (report is not null)
        {
            await InsertReportAsync(connection, transaction, source.Id, report(plan), now, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return Result(source, plan, sourceUsers, fullSync);
    }

    /// <summary>Only a refresh needs the resulting rows; a full sync returns the plan.</summary>
    private static ApplyResult Result(DirectorySource source, SyncPlan plan, List<StoredUser> sourceUsers, bool fullSync)
    {
        var users = new Dictionary<Guid, UserRow>();
        if (!fullSync)
        {
            foreach ((Guid objectGuid, UserWrite write) in plan.Final)
            {
                bool granted = sourceUsers.FirstOrDefault(u => u.Id == write.Id)?.IsOrgAdminGranted ?? false;
                users[objectGuid] = new UserRow(write.Id, source.Id, write.ExternalId, source.HomeDomain, write.UserName,
                    write.DisplayName, write.State, write.IsOrgAdmin, granted);
            }
        }

        return new ApplyResult(plan, users);
    }

    private async Task<(List<StoredUser> SourceUsers, SyncPlan Plan)> LoadAndPlanAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        DirectorySource source,
        IReadOnlyCollection<DirectoryAccount> accounts,
        IReadOnlySet<Guid> admins,
        bool fullSync,
        DirectoryAccount? single,
        DateTime? readStartedAt,
        CancellationToken cancellationToken)
    {
        List<StoredUser> sourceUsers = await LoadSourceUsersAsync(connection, transaction, source, single, cancellationToken);
        List<TakenIdentity> elsewhere = await LoadElsewhereAsync(connection, transaction, source, single, cancellationToken);
        IEqualityComparer<string> names = await NameComparerAsync(
            connection,
            transaction,
            accounts.Where(static a => a.Upn is not null).Select(static a => SyncPlanner.LoginName(a.Upn!))
                .Concat(sourceUsers.Select(static u => u.UserName))
                .Concat(elsewhere.Where(static t => t.UserName is not null).Select(static t => t.UserName!)),
            cancellationToken);
        SyncPlan plan = SyncPlanner.Plan(
            sourceUsers, elsewhere, accounts, admins, fullSync, _options, Yanki.Data.ValueGeneration.SequentialGuid.Next, names, readStartedAt);
        return (sourceUsers, plan);
    }

    /// <summary>
    /// Equality of login names as <c>UQ(home_domain, user_name)</c> sees it. The column has the database's default
    /// collation (case- and width-insensitive, trailing spaces ignored, some character pairs equal), which no .NET
    /// comparer reproduces exactly, so SQL itself groups the names: each name maps to the first of its group.
    /// </summary>
    private async Task<IEqualityComparer<string>> NameComparerAsync(
        SqlConnection connection, SqlTransaction? transaction, IEnumerable<string> candidates, CancellationToken cancellationToken)
    {
        List<string> names = [.. candidates.Where(static n => n.Length <= SyncPlanner.UserNameMaxLength).Distinct(StringComparer.Ordinal)];
        if (names.Count <= 1)
        {
            return StringComparer.Ordinal;
        }

        await using (SqlCommand create = Command(
            """
            CREATE TABLE #directory_names (
                id int NOT NULL PRIMARY KEY NONCLUSTERED,
                name nvarchar(128) COLLATE DATABASE_DEFAULT NOT NULL,
                INDEX ix_directory_names_name CLUSTERED (name));
            """,
            connection,
            transaction))
        {
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        using (var table = new DataTable { Locale = CultureInfo.InvariantCulture })
        {
            table.Columns.Add("id", typeof(int));
            table.Columns.Add("name", typeof(string));
            for (int i = 0; i < names.Count; i++)
            {
                table.Rows.Add(i, names[i]);
            }

            using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
            {
                DestinationTableName = "#directory_names",
                BulkCopyTimeout = connections.CommandTimeoutSeconds * 4,
            };
            bulk.ColumnMappings.Add("id", "id");
            bulk.ColumnMappings.Add("name", "name");
            await bulk.WriteToServerAsync(table, cancellationToken);
        }

        var keys = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
        await using (SqlCommand group = Command(
            """
            SELECT a.id, MIN(b.id)
              FROM #directory_names AS a
              JOIN #directory_names AS b ON b.name = a.name
             GROUP BY a.id;
            DROP TABLE #directory_names;
            """,
            connection,
            transaction))
        {
            group.CommandTimeout = connections.CommandTimeoutSeconds * 4;
            await using SqlDataReader reader = await group.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                keys[names[reader.GetInt32(0)]] = names[reader.GetInt32(1)];
            }
        }

        return new CollationNameComparer(keys);
    }

    /// <summary>Writes a report outside a sync transaction (a failed run).</summary>
    public async Task WriteReportAsync(Guid sourceId, string reportJson, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await InsertReportAsync(connection, null, sourceId, reportJson, Now(), cancellationToken);
    }

    /// <summary>Time and data of the latest sync report of a source.</summary>
    public async Task<(DateTime At, string? Data)?> LatestReportAsync(Guid sourceId, CancellationToken cancellationToken, bool probe = false)
    {
        await using SqlConnection connection = probe ? await connections.OpenProbeAsync(cancellationToken) : await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            """
            SELECT TOP (1) at, data FROM audit_logs
            WHERE target_type = @type AND target_id = @target AND action = @action
            ORDER BY at DESC;
            """,
            connection);
        command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = SourceTargetType;
        command.Parameters.Add("@target", SqlDbType.NVarChar, 128).Value = TargetId(sourceId);
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = SyncReportAction;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
            await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1));
    }

    /// <summary>
    /// Users of <paramref name="sourceId"/> that are not active but still hold a live session. The sync
    /// revokes them after every run, so a revocation that failed once is retried by the next run.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> UsersWithLiveSessionsAsync(Guid sourceId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        await using SqlCommand command = Command(
            """
            SELECT DISTINCT s.user_id
            FROM sessions AS s
            JOIN users AS u ON u.id = s.user_id
            WHERE u.identity_source_id = @src AND u.state <> 0 AND s.revoked_at IS NULL AND s.expires_at > @now;
            """,
            connection);
        command.Parameters.Add("@src", SqlDbType.UniqueIdentifier).Value = sourceId;
        AddTimestamp(command, "@now", Now());
        var ids = new List<Guid>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Resource of the leader lock of one source's sync.</summary>
    public static string SyncLockResource(Guid sourceId) => "yanki-directory-sync:" + TargetId(sourceId);

    /// <summary>Resource of the write lock of one home domain.</summary>
    public static string WriteLockResource(string homeDomain) => "yanki-directory-write:" + homeDomain.ToLowerInvariant();

    /// <summary><c>audit_logs.target_id</c> of a source.</summary>
    public static string TargetId(Guid sourceId) => sourceId.ToString("D", CultureInfo.InvariantCulture);

    private async Task<List<StoredUser>> LoadSourceUsersAsync(
        SqlConnection connection, SqlTransaction? transaction, DirectorySource source, DirectoryAccount? single, CancellationToken cancellationToken)
    {
        string sql = single is null
            ? $"SELECT {StoredUserColumns} FROM users WHERE identity_source_id = @src;"
            : $"""
               SELECT {StoredUserColumns} FROM users
               WHERE identity_source_id = @src
                 AND (external_id = @ext OR (home_domain = @hd AND user_name = @name) OR (@sid IS NOT NULL AND sid = @sid));
               """;
        await using SqlCommand command = Command(sql, connection, transaction);
        command.Parameters.Add("@src", SqlDbType.UniqueIdentifier).Value = source.Id;
        if (single is not null)
        {
            AddSingleParameters(command, source, single);
        }

        var users = new List<StoredUser>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(new StoredUser(
                reader.GetGuid(0),
                NullableString(reader, 1),
                reader.GetString(2),
                NullableString(reader, 3),
                NullableString(reader, 4),
                reader.GetString(5),
                NullableString(reader, 6),
                NullableString(reader, 7),
                NullableString(reader, 8),
                (UserState)reader.GetByte(9),
                reader.GetBoolean(10),
                reader.GetBoolean(11),
                DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)));
        }

        return users;
    }

    private async Task<List<TakenIdentity>> LoadElsewhereAsync(
        SqlConnection connection, SqlTransaction? transaction, DirectorySource source, DirectoryAccount? single, CancellationToken cancellationToken)
    {
        string sql = single is null
            ? """
              SELECT id, CASE WHEN home_domain = @hd THEN user_name END, sid FROM users
              WHERE identity_source_id <> @src AND (home_domain = @hd OR sid IS NOT NULL);
              """
            : """
              SELECT id, CASE WHEN home_domain = @hd THEN user_name END, sid FROM users
              WHERE identity_source_id <> @src AND ((home_domain = @hd AND user_name = @name) OR (@sid IS NOT NULL AND sid = @sid));
              """;
        await using SqlCommand command = Command(sql, connection, transaction);
        command.Parameters.Add("@src", SqlDbType.UniqueIdentifier).Value = source.Id;
        if (single is not null)
        {
            AddSingleParameters(command, source, single);
        }
        else
        {
            command.Parameters.Add("@hd", SqlDbType.NVarChar, 255).Value = source.HomeDomain;
        }

        var taken = new List<TakenIdentity>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            taken.Add(new TakenIdentity(reader.GetGuid(0), NullableString(reader, 1), NullableString(reader, 2)));
        }

        return taken;
    }

    private static void AddSingleParameters(SqlCommand command, DirectorySource source, DirectoryAccount account)
    {
        command.Parameters.Add("@ext", SqlDbType.NVarChar, 256).Value = account.ExternalId;
        command.Parameters.Add("@hd", SqlDbType.NVarChar, 255).Value = source.HomeDomain;

        // A name that cannot be a login name (missing or too long) matches nothing; the planner reports it.
        string? name = account.Upn is null ? null : SyncPlanner.LoginName(account.Upn);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value =
            name is { Length: <= SyncPlanner.UserNameMaxLength } ? name : DBNull.Value;
        command.Parameters.Add("@sid", SqlDbType.NVarChar, 184).Value = (object?)account.Sid ?? DBNull.Value;
    }

    private async Task WritePlanAsync(
        SqlConnection connection, SqlTransaction transaction, DirectorySource source, SyncPlan plan, DateTime now, CancellationToken cancellationToken)
    {
        await using (SqlCommand create = Command(
            """
            CREATE TABLE #directory_stage (
                id uniqueidentifier NOT NULL PRIMARY KEY,
                is_new bit NOT NULL,
                external_id nvarchar(256) NOT NULL,
                user_name nvarchar(128) NOT NULL,
                sid nvarchar(184) NULL,
                upn nvarchar(1024) NULL,
                display_name nvarchar(256) NOT NULL,
                email nvarchar(320) NULL,
                title nvarchar(128) NULL,
                department nvarchar(128) NULL,
                state tinyint NOT NULL,
                is_org_admin bit NOT NULL);
            """,
            connection,
            transaction))
        {
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        using (var table = new DataTable { Locale = CultureInfo.InvariantCulture })
        {
            table.Columns.Add("id", typeof(Guid));
            table.Columns.Add("is_new", typeof(bool));
            table.Columns.Add("external_id", typeof(string));
            table.Columns.Add("user_name", typeof(string));
            table.Columns.Add("sid", typeof(string));
            table.Columns.Add("upn", typeof(string));
            table.Columns.Add("display_name", typeof(string));
            table.Columns.Add("email", typeof(string));
            table.Columns.Add("title", typeof(string));
            table.Columns.Add("department", typeof(string));
            table.Columns.Add("state", typeof(byte));
            table.Columns.Add("is_org_admin", typeof(bool));
            foreach ((UserWrite write, bool isNew) in plan.Inserts.Select(static w => (w, true)).Concat(plan.Updates.Select(static w => (w, false))))
            {
                table.Rows.Add(
                    write.Id, isNew, write.ExternalId, write.UserName, (object?)write.Sid ?? DBNull.Value, (object?)write.Upn ?? DBNull.Value,
                    write.DisplayName, (object?)write.Email ?? DBNull.Value, (object?)write.Title ?? DBNull.Value,
                    (object?)write.Department ?? DBNull.Value, (byte)write.State, write.IsOrgAdmin);
            }

            using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
            {
                DestinationTableName = "#directory_stage",
                BulkCopyTimeout = connections.CommandTimeoutSeconds * 4,
            };
            foreach (DataColumn column in table.Columns)
            {
                bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            }

            await bulk.WriteToServerAsync(table, cancellationToken);
        }

        // One UPDATE: a swap of two names (or SIDs) is legal inside one statement.
        await using SqlCommand apply = Command(
            """
            UPDATE u
               SET external_id = s.external_id, user_name = s.user_name, sid = s.sid, upn = s.upn,
                   display_name = s.display_name, email = s.email, title = s.title, department = s.department,
                   state = s.state, is_org_admin = s.is_org_admin, updated_at = @now
              FROM users AS u
              JOIN #directory_stage AS s ON s.id = u.id
             WHERE s.is_new = 0 AND u.identity_source_id = @src;

            INSERT INTO users (id, identity_source_id, external_id, home_domain, user_name, sid, upn, display_name, email,
                               title, department, state, is_org_admin, is_org_admin_granted, is_bot, created_at, updated_at)
            SELECT s.id, @src, s.external_id, @hd, s.user_name, s.sid, s.upn, s.display_name, s.email,
                   s.title, s.department, s.state, s.is_org_admin, 0, 0, @now, @now
              FROM #directory_stage AS s
             WHERE s.is_new = 1;

            DROP TABLE #directory_stage;
            """,
            connection,
            transaction);
        apply.CommandTimeout = connections.CommandTimeoutSeconds * 4;
        apply.Parameters.Add("@src", SqlDbType.UniqueIdentifier).Value = source.Id;
        apply.Parameters.Add("@hd", SqlDbType.NVarChar, 255).Value = source.HomeDomain;
        AddTimestamp(apply, "@now", now);
        await apply.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertReportAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid sourceId, string reportJson, DateTime now, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO audit_logs (id, at, actor_id, actor_name, action, target_type, target_id, ip_address, data)
            VALUES (@id, @at, NULL, NULL, @action, @type, @target, NULL, @data);
            """,
            connection,
            transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = Yanki.Data.ValueGeneration.SequentialGuid.Next();
        AddTimestamp(command, "@at", now);
        command.Parameters.Add("@action", SqlDbType.NVarChar, 64).Value = SyncReportAction;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = SourceTargetType;
        command.Parameters.Add("@target", SqlDbType.NVarChar, 128).Value = TargetId(sourceId);
        command.Parameters.Add("@data", SqlDbType.NVarChar, -1).Value = reportJson;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<DirectorySource>> ReadSourcesAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        var sources = new List<DirectorySource>();
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sources.Add(new DirectorySource(
                reader.GetGuid(0),
                (IdentitySourceKind)reader.GetByte(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetBoolean(4),
                NullableString(reader, 5)));
        }

        return sources;
    }

    private static async Task<UserRow?> ReadUserAsync(SqlCommand command, CancellationToken cancellationToken)
    {
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new UserRow(
            reader.GetGuid(0),
            reader.GetGuid(1),
            NullableString(reader, 2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            (UserState)reader.GetByte(6),
            reader.GetBoolean(7),
            reader.GetBoolean(8));
    }

    private static string? NullableString(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private SqlCommand Command(string sql, SqlConnection connection, SqlTransaction? transaction = null) =>
        new(sql, connection, transaction) { CommandTimeout = connections.CommandTimeoutSeconds };

    private DateTime Now()
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    private static void AddTimestamp(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }
}

/// <summary>
/// Login-name equality computed by SQL Server under the column's collation: each name maps to the representative
/// of its group, and names are equal when their representatives are. Names it was not built with compare ordinally.
/// </summary>
internal sealed class CollationNameComparer(IReadOnlyDictionary<string, string> keys) : IEqualityComparer<string>
{
    public bool Equals(string? x, string? y) =>
        x is null || y is null ? ReferenceEquals(x, y) : string.Equals(Key(x), Key(y), StringComparison.Ordinal);

    public int GetHashCode(string obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return StringComparer.Ordinal.GetHashCode(Key(obj));
    }

    private string Key(string name) => keys.TryGetValue(name, out string? key) ? key : name;
}
