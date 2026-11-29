using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// One throw-away spike database named <c>yanki_spike_&lt;suffix&gt;</c> with its files in
/// <see cref="SpikeEnvironment.DataFolder"/>. Dropped, and its files deleted, on dispose.
/// </summary>
/// <remarks>
/// The LocalDB instance is shared with other work on the machine, so this class only ever touches
/// databases whose name it built itself. Cold cache is produced per database (OFFLINE, then ONLINE),
/// never with the instance-wide DBCC DROPCLEANBUFFERS, so another database's buffer pages are left
/// alone. OFFLINE/ONLINE does clear the plan cache of the whole instance (documented for ALTER
/// DATABASE SET options), so concurrent work on the shared instance recompiles after each eviction.
/// </remarks>
internal sealed class SpikeDatabase : IAsyncDisposable
{
    private readonly string _master;
    private readonly string _dataFile;
    private readonly string _logFile;

    private SpikeDatabase(string name)
    {
        Name = name;
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = SpikeEnvironment.Server,
            InitialCatalog = name,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Encrypt = false,
            MaxPoolSize = 400,
            ConnectTimeout = 60,
            ApplicationName = "yanki-schema-spike",
        };
        ConnectionString = builder.ConnectionString;
        builder.InitialCatalog = "master";
        _master = builder.ConnectionString;
        _dataFile = Path.Combine(SpikeEnvironment.DataFolder, name + ".mdf");
        _logFile = Path.Combine(SpikeEnvironment.DataFolder, name + "_log.ldf");
    }

    public string Name { get; }

    public string ConnectionString { get; }

    public static async Task<SpikeDatabase> CreateAsync(string suffix, int dataMb, int logMb, CancellationToken ct)
    {
        Directory.CreateDirectory(SpikeEnvironment.DataFolder);
        var db = new SpikeDatabase("yanki_spike_" + suffix);

        // A leftover of an earlier, aborted spike run has the same name and is ours: drop it first.
        await db.DropAsync(ct);

        await using var connection = new SqlConnection(db._master);
        await connection.OpenAsync(ct);
        var sql = string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE DATABASE {Quote(db.Name)}
                ON (NAME = N'{db.Name}', FILENAME = N'{db._dataFile}', SIZE = {dataMb}MB, FILEGROWTH = 1024MB)
                LOG ON (NAME = N'{db.Name}_log', FILENAME = N'{db._logFile}', SIZE = {logMb}MB, FILEGROWTH = 1024MB);
            ALTER DATABASE {Quote(db.Name)} SET RECOVERY SIMPLE;
            ALTER DATABASE {Quote(db.Name)} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
            """);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        await command.ExecuteNonQueryAsync(ct);
        return db;
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    public async Task ExecAsync(string sql, CancellationToken ct, int timeoutSeconds = 7200)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 7200 };
        command.Parameters.AddRange(parameters);
        var value = await command.ExecuteScalarAsync(ct);
        return (T)Convert.ChangeType(value!, typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>Runs a query and returns every row as an object array (small result sets only).</summary>
    public async Task<List<object[]>> RowsAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 7200 };
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<object[]>();
        while (await reader.ReadAsync(ct))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// Evicts this database's pages from the buffer pool: OFFLINE checkpoints and invalidates every
    /// buffer of the database, ONLINE brings it back with an empty cache. Returns the number of
    /// buffer pages of this database still cached afterwards (expected: a few dozen system pages).
    /// </summary>
    public async Task<long> EvictCacheAsync(CancellationToken ct)
    {
        SqlConnection.ClearPool(new SqlConnection(ConnectionString));
        await using (var connection = new SqlConnection(_master))
        {
            await connection.OpenAsync(ct);
            var sql = $"""
                ALTER DATABASE {Quote(Name)} SET OFFLINE WITH ROLLBACK IMMEDIATE;
                ALTER DATABASE {Quote(Name)} SET ONLINE;
                """;
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
            await command.ExecuteNonQueryAsync(ct);
        }

        return await CachedPagesAsync(ct);
    }

    public Task<long> CachedPagesAsync(CancellationToken ct) =>
        ScalarAsync<long>("SELECT COUNT_BIG(*) FROM sys.dm_os_buffer_descriptors WHERE database_id = DB_ID();", ct);

    public async ValueTask DisposeAsync()
    {
        await DropAsync(CancellationToken.None);
    }

    private async Task DropAsync(CancellationToken ct)
    {
        SqlConnection.ClearPool(new SqlConnection(ConnectionString));
        await using (var connection = new SqlConnection(_master))
        {
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand(
                """
                DECLARE @sql nvarchar(max) =
                    N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;' +
                    N'DROP DATABASE ' + QUOTENAME(@name) + N';';
                IF DB_ID(@name) IS NOT NULL EXEC sp_executesql @sql;
                """,
                connection) { CommandTimeout = 600 };
            command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = Name;
            await command.ExecuteNonQueryAsync(ct);
        }

        foreach (var file in new[] { _dataFile, _logFile })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
}
