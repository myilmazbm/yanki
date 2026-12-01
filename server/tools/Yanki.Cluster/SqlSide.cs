using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// The SQL side of a local cluster: the cluster's own LocalDB instance (<c>YankiE2E-&lt;name&gt;</c>, created on demand,
/// deleted by <c>down</c> only if <c>up</c> created it and no other database lives in it), the database (created with its
/// files in the cluster's folder and tagged with the cluster's owner tag; dropped only if <c>up</c> created it and it still
/// carries that tag), the SQL process id for its processor mask, and the node registry. The connection string is never
/// printed or stored.
/// </summary>
internal static class SqlSide
{
    /// <summary>Environment variable that names another SQL instance and database (the 500M run's lab SQL, say).</summary>
    public const string ConnectionVariable = "YANKILOAD_CONNECTION";

    /// <summary>Database-level extended property that names the cluster which created the database.</summary>
    public const string OwnerProperty = "yanki_cluster";

    /// <summary>The LocalDB instance of cluster <paramref name="clusterName"/>: two clusters never share one.</summary>
    public static string InstanceFor(string clusterName) => "YankiE2E-" + clusterName;

    /// <summary>The default database of cluster <paramref name="clusterName"/> (<c>e2e</c>: <c>yanki_e2e</c>).</summary>
    public static string DatabaseFor(string clusterName) => "yanki_" + clusterName.Replace('-', '_');

    /// <summary>The connection string of a cluster: the environment's, or the default LocalDB one.</summary>
    public static string ConnectionString(DatabaseInfo database) =>
        database.ConnectionVariable is { } variable
            ? Environment.GetEnvironmentVariable(variable) ?? throw new InvalidOperationException($"{variable} is not set; the cluster was brought up with it.")
            : LocalDbConnection(database.LocalDbInstance ?? throw new InvalidOperationException("The cluster names neither a LocalDB instance nor a connection variable."), database.Name);

    /// <summary>
    /// The default LocalDB connection string. It names no timeout or retry: a mesh node fills in its own defaults
    /// (Connect Timeout 4 s, no connect retry) that its catch-up margin rests on (docs/configuration.md).
    /// </summary>
    public static string LocalDbConnection(string instance, string database) => new SqlConnectionStringBuilder
    {
        DataSource = $@"(localdb)\{instance}",
        InitialCatalog = database,
        IntegratedSecurity = true,
        TrustServerCertificate = true,
    }.ConnectionString;

    public static string Master(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;

    public static string DatabaseName(string connectionString) => new SqlConnectionStringBuilder(connectionString).InitialCatalog;

    /// <summary>The data source (server and instance) of a connection string; not a secret.</summary>
    public static string DataSource(string connectionString) => new SqlConnectionStringBuilder(connectionString).DataSource;

    /// <summary>The owner tag of the database (<see cref="OwnerProperty"/>), or null when it has none.</summary>
    public static async Task<string?> OwnerTagAsync(string connectionString, CancellationToken cancellationToken)
    {
        string name = CheckedName(DatabaseName(connectionString));
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"SELECT CAST(value AS nvarchar(200)) FROM [{name}].sys.extended_properties WHERE class = 0 AND name = @property;", master);
        command.Parameters.Add("@property", SqlDbType.NVarChar, 128).Value = OwnerProperty;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>Sets (<paramref name="tag"/>) or removes (null) the database's owner tag.</summary>
    public static async Task SetOwnerTagAsync(string connectionString, string? tag, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            tag is null
                ? "IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = @property) EXEC sys.sp_dropextendedproperty @name = @property;"
                : "EXEC sys.sp_addextendedproperty @name = @property, @value = @tag;",
            connection);
        command.Parameters.Add("@property", SqlDbType.NVarChar, 128).Value = OwnerProperty;
        if (tag is not null)
        {
            command.Parameters.Add("@tag", SqlDbType.NVarChar, 200).Value = tag;
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Why the database that <paramref name="connectionString"/> names is not the one <paramref name="database"/> records
    /// (another name or data source, or a database without the cluster's owner tag), or null when it is that database.
    /// </summary>
    public static async Task<string?> NotOursAsync(string connectionString, DatabaseInfo database, CancellationToken cancellationToken)
    {
        if (!string.Equals(DatabaseName(connectionString), database.Name, StringComparison.OrdinalIgnoreCase))
        {
            return $"the connection names database {DatabaseName(connectionString)}, the cluster created {database.Name}";
        }

        if (database.DataSource is null || !string.Equals(DataSource(connectionString), database.DataSource, StringComparison.OrdinalIgnoreCase))
        {
            return "the connection names another SQL instance than the one the cluster was brought up on";
        }

        if (!await DatabaseExistsAsync(connectionString, cancellationToken))
        {
            return null;
        }

        return database.OwnerTag is { } tag && await OwnerTagAsync(connectionString, cancellationToken) == tag
            ? null
            : $"database {database.Name} does not carry this cluster's owner tag";
    }

    /// <summary>User databases (beyond the four system ones) in the instance of <paramref name="connectionString"/>.</summary>
    public static async Task<int> UserDatabasesAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE database_id > 4;", master);
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    /// <summary>True when the LocalDB instance exists.</summary>
    public static async Task<bool> InstanceExistsAsync(string instance, CancellationToken cancellationToken)
    {
        (int _, string output) = await RunAsync("sqllocaldb", ["info"], cancellationToken);
        return output.Split('\n', StringSplitOptions.TrimEntries).Any(line => string.Equals(line, instance, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task CreateInstanceAsync(string instance, CancellationToken cancellationToken)
    {
        (int code, string output) = await RunAsync("sqllocaldb", ["create", instance, "-s"], cancellationToken);
        if (code != 0 || !await InstanceExistsAsync(instance, cancellationToken))
        {
            throw new InvalidOperationException($"sqllocaldb create {instance} failed: {output.Trim()}");
        }
    }

    public static async Task StartInstanceAsync(string instance, CancellationToken cancellationToken) =>
        await RunAsync("sqllocaldb", ["start", instance], cancellationToken);

    public static async Task DeleteInstanceAsync(string instance, CancellationToken cancellationToken)
    {
        await RunAsync("sqllocaldb", ["stop", instance, "-k"], cancellationToken);
        (int code, string output) = await RunAsync("sqllocaldb", ["delete", instance], cancellationToken);
        if (code != 0 || await InstanceExistsAsync(instance, cancellationToken))
        {
            throw new InvalidOperationException($"sqllocaldb delete {instance} failed: {output.Trim()}");
        }

        // sqllocaldb delete leaves the instance's folder (error logs, traces) behind; the instance was ours.
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Microsoft SQL Server Local DB", "Instances", instance);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    public static async Task<bool> DatabaseExistsAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT DB_ID(@name);", master);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = DatabaseName(connectionString);
        return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
    }

    /// <summary>
    /// The users yanki-seed wrote (its own identity source), or -1 when the database carries no seed marker
    /// (<c>yanki_seed.state</c>) or no schema.
    /// </summary>
    public static async Task<long> SeededUsersAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'yanki_seed.state', N'U') IS NULL OR OBJECT_ID(N'dbo.users', N'U') IS NULL
                SELECT CAST(-1 AS bigint);
            ELSE
                SELECT COUNT_BIG(*) FROM dbo.users;
            """,
            connection);
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? -1L);
    }

    /// <summary>Creates the (empty) database, with its files in <paramref name="filesDirectory"/> when given.</summary>
    public static async Task CreateDatabaseAsync(string connectionString, string? filesDirectory, CancellationToken cancellationToken)
    {
        string name = CheckedName(DatabaseName(connectionString));
        string sql = filesDirectory is null
            ? $"CREATE DATABASE [{name}];"
            : $"CREATE DATABASE [{name}] ON (NAME = N'{name}', FILENAME = N'{Literal(Path.Combine(filesDirectory, name + ".mdf"))}') " +
              $"LOG ON (NAME = N'{name}_log', FILENAME = N'{Literal(Path.Combine(filesDirectory, name + "_log.ldf"))}');";
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, master) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Keeps the database open between runs (P14 (d)): Express creates databases with <c>AUTO_CLOSE ON</c>, which closed
    /// M2's cluster database between runs, so every run started with empty plan and buffer caches.
    /// </summary>
    public static async Task SetAutoCloseOffAsync(string connectionString, CancellationToken cancellationToken)
    {
        string name = CheckedName(DatabaseName(connectionString));
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"ALTER DATABASE [{name}] SET AUTO_CLOSE OFF;", master) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The database's cache state at a moment (P14 (d)): auto close, its pages in the buffer pool, its cached plans.</summary>
    public sealed record CacheState(bool AutoClose, long BufferPages, long CachedPlans, DateTime ReadUtc);

    public static async Task<CacheState> ReadCacheStateAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            DECLARE @db int = DB_ID(@name);
            SELECT CAST(d.is_auto_close_on AS int),
                   (SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = @db),
                   (SELECT COUNT_BIG(*) FROM sys.dm_exec_cached_plans AS p
                    CROSS APPLY sys.dm_exec_plan_attributes(p.plan_handle) AS a
                    WHERE a.attribute = N'dbid' AND CAST(a.value AS int) = @db)
            FROM sys.databases AS d WHERE d.database_id = @db;
            """,
            master)
        { CommandTimeout = 120 };
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = DatabaseName(connectionString);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new CacheState(reader.GetInt32(0) == 1, reader.GetInt64(1), reader.GetInt64(2), DateTime.UtcNow);
    }

    /// <summary>
    /// Binds the instance's schedulers to the logical processors of <paramref name="mask"/>
    /// (<c>ALTER SERVER CONFIGURATION SET PROCESS AFFINITY CPU</c>; only for the cluster's own LocalDB instance, where
    /// its owner is sysadmin). Persists in the instance until changed.
    /// </summary>
    public static async Task BindSchedulersAsync(string connectionString, ulong mask, CancellationToken cancellationToken)
    {
        var ranges = new List<string>();
        int bit = 0;
        while (bit < 64)
        {
            if ((mask & (1UL << bit)) == 0)
            {
                bit++;
                continue;
            }

            int from = bit;
            while (bit < 64 && (mask & (1UL << bit)) != 0)
            {
                bit++;
            }

            ranges.Add(from == bit - 1
                ? from.ToString(CultureInfo.InvariantCulture)
                : string.Create(CultureInfo.InvariantCulture, $"{from} TO {bit - 1}"));
        }

        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"ALTER SERVER CONFIGURATION SET PROCESS AFFINITY CPU = {string.Join(", ", ranges)};", master) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The logical processors of the instance's online, visible schedulers (<c>sys.dm_os_schedulers</c>) as a mask.</summary>
    public static async Task<string> OnlineSchedulerMaskAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT cpu_id FROM sys.dm_os_schedulers WHERE status = N'VISIBLE ONLINE';", master);
        ulong mask = 0;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            mask |= 1UL << reader.GetInt32(0);
        }

        return "0x" + mask.ToString("X", CultureInfo.InvariantCulture);
    }

    public static async Task DropDatabaseAsync(string connectionString, CancellationToken cancellationToken)
    {
        string name = CheckedName(DatabaseName(connectionString));
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END;",
            master)
        { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The SQL Server process id (<c>SERVERPROPERTY('ProcessID')</c>).</summary>
    public static async Task<int> ProcessIdAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProcessID') AS int);", master);
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    /// <summary>The node's last heartbeat in <c>cluster_nodes</c> (database clock), or null without a row.</summary>
    public static async Task<DateTime?> LastSeenAsync(string connectionString, string nodeId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT last_seen_at FROM dbo.cluster_nodes WHERE node_id = @id;", connection);
        command.Parameters.Add("@id", SqlDbType.NVarChar, 128).Value = nodeId;
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is DateTime seen ? DateTime.SpecifyKind(seen, DateTimeKind.Utc) : null;
    }

    /// <summary>
    /// Writes what SQL itself recorded about connections since <paramref name="sinceLocal"/> (server local time) into
    /// <paramref name="path"/>: the connectivity ring buffer (<c>RING_BUFFER_CONNECTIVITY</c>: failed logins, closed
    /// connections, with error numbers) and the error log. Only for the cluster's own LocalDB instance (its owner is
    /// sysadmin there); a raw file of the run folder that may name the local account, never committed (Bulgu 4).
    /// </summary>
    public static async Task WriteConnectivityAsync(string connectionString, DateTime sinceLocal, string path, CancellationToken cancellationToken)
    {
        await using var master = new SqlConnection(Master(connectionString));
        await master.OpenAsync(cancellationToken);
        await using var output = new StreamWriter(path);
        await output.WriteLineAsync("# RING_BUFFER_CONNECTIVITY (at UTC, from the ring buffer's ms_ticks; record XML)");
        await using (var command = new SqlCommand(
            """
            SELECT si.ms_ticks, rb.[timestamp], CAST(rb.record AS nvarchar(max))
            FROM sys.dm_os_ring_buffers AS rb CROSS JOIN sys.dm_os_sys_info AS si
            WHERE rb.ring_buffer_type = N'RING_BUFFER_CONNECTIVITY'
            ORDER BY rb.[timestamp];
            """,
            master))
        {
            DateTime now = DateTime.UtcNow;
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                DateTime at = now.AddMilliseconds(reader.GetInt64(1) - reader.GetInt64(0));
                if (at.ToLocalTime() >= sinceLocal)
                {
                    await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{at:yyyy-MM-ddTHH:mm:ss.fffZ}\t{reader.GetString(2)}"));
                }
            }
        }

        // LocalDB refuses xp_readerrorlog ("Failed to open loopback connection"), so the error log is read as the file it
        // is: the instance runs on this machine and SERVERPROPERTY('ErrorLogFileName') names it.
        await output.WriteLineAsync("# Error log (server local time)");
        string? errorLog;
        await using (var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('ErrorLogFileName') AS nvarchar(4000));", master))
        {
            errorLog = await command.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (errorLog is null || !File.Exists(errorLog))
        {
            await output.WriteLineAsync("# (the instance names no error log file on this machine)");
            return;
        }

        await using var log = new FileStream(errorLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var lines = new StreamReader(log, detectEncodingFromByteOrderMarks: true);
        bool inWindow = false;
        while (await lines.ReadLineAsync(cancellationToken) is { } line)
        {
            // An entry starts with "yyyy-MM-dd HH:mm:ss.ff"; a line without it continues the entry before it.
            if (line.Length >= 22 && DateTime.TryParseExact(line[..22], "yyyy-MM-dd HH:mm:ss.ff", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime at))
            {
                inWindow = at >= sinceLocal;
            }

            if (inWindow)
            {
                await output.WriteLineAsync(line);
            }
        }
    }

    private static string CheckedName(string name) =>
        name.Length is > 0 and <= 100 && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? name
            : throw new InvalidOperationException("The database name must be 1-100 ASCII letters, digits or underscores.");

    private static string Literal(string text) => text.Replace("'", "''", StringComparison.Ordinal);

    private static async Task<(int Code, string Output)> RunAsync(string file, string[] arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{file} did not start.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output + await error);
    }
}
