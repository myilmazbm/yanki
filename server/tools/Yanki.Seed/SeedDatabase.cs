using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Core.Data;
using Yanki.Data;

namespace Yanki.Seed;

/// <summary>The seed state row: the marker the tool wrote while the database was empty, and the progress.</summary>
internal sealed record SeedState(Guid MarkerId, DateTime MarkedAt, string? Parameters, int Phase, long Progress, DateTime? Anchor);

/// <summary>Seed phases, in order. A resumed run continues at the stored phase.</summary>
internal static class SeedPhase
{
    public const int Marked = 0;
    public const int Identity = 1;
    public const int Sessions = 2;
    public const int Conversations = 3;
    public const int BulkMessages = 4;
    public const int RebuildIndexes = 5;
    public const int Tail = 6;
    public const int Done = 7;
}

/// <summary>A refusal: the database is not one this tool may write to. Exit code 3.</summary>
internal sealed class SeedRefusedException(string message) : Exception(message);

/// <summary>
/// The seed tool's access to its database: the marker, the guard and the state. The tool writes only to a
/// database it marked itself while it was empty (plan T12): the marker is the row of <c>yanki_seed.state</c>,
/// created in the same transaction that found no user object in the database. Every command reads it first.
/// </summary>
/// <remarks>
/// Nothing here assumes LocalDB: the instance is whatever the connection string names (the 500M run uses a full
/// SQL Server 2022 instance). The connection string is never printed; output names the database only.
/// </remarks>
internal sealed class SeedDatabase
{
    /// <summary>Name of the seed's own identity source; every seeded user belongs to it.</summary>
    public const string IdentitySourceName = "yanki-seed";

    /// <summary>Home domain of seeded users and conversations (a reserved example domain).</summary>
    public const string HomeDomain = "load.corp.example";

    /// <summary>Format of the state row; a different format is refused.</summary>
    public const int StateFormat = 1;

    private static readonly string[] SystemDatabases = ["master", "model", "msdb", "tempdb"];

    private SeedDatabase(string connectionString, string databaseName)
    {
        ConnectionString = connectionString;
        DatabaseName = databaseName;
    }

    public string ConnectionString { get; }

    public string DatabaseName { get; }

    /// <summary>Parses the connection string; null and the reason when it cannot name a seed database.</summary>
    public static SeedDatabase? Create(string connectionString, out string? error)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            error = "The connection string cannot be parsed.";
            return null;
        }

        string database = builder.InitialCatalog;
        if (string.IsNullOrWhiteSpace(database))
        {
            error = "The connection string must name a database (Initial Catalog / Database).";
            return null;
        }

        if (SystemDatabases.Contains(database, StringComparer.OrdinalIgnoreCase))
        {
            error = "A system database is never a seed database.";
            return null;
        }

        // Bulk loads and index rebuilds run for minutes; the per-command timeout is set where they run.
        builder.ConnectTimeout = Math.Max(builder.ConnectTimeout, 30);
        error = null;
        return new SeedDatabase(builder.ConnectionString, database);
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task<SqlConnection> OpenMasterAsync(CancellationToken cancellationToken)
    {
        var builder = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task<bool> ExistsAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection master = await OpenMasterAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT DB_ID(@name);", master);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = DatabaseName;
        return await command.ExecuteScalarAsync(cancellationToken) is not (null or DBNull);
    }

    /// <summary>The state row, or null when the database carries no seed marker.</summary>
    public async Task<SeedState?> ReadStateAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'yanki_seed.state', N'U') IS NULL
                SELECT CAST(NULL AS uniqueidentifier), NULL, NULL, NULL, NULL, NULL, NULL;
            ELSE
                SELECT marker_id, marked_at, parameters, phase, progress, anchor, format FROM yanki_seed.state WHERE id = 1;
            """,
            connection);
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || await reader.IsDBNullAsync(0, cancellationToken))
        {
            return null;
        }

        if (reader.GetInt32(6) != StateFormat)
        {
            throw new SeedRefusedException("The seed marker has an unknown format; this database was marked by another tool version.");
        }

        return new SeedState(
            reader.GetGuid(0),
            Utc(reader.GetDateTime(1)),
            await reader.IsDBNullAsync(2, cancellationToken) ? null : reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt64(4),
            await reader.IsDBNullAsync(5, cancellationToken) ? null : Utc(reader.GetDateTime(5)));
    }

    /// <summary>
    /// The marker of a database this tool may write to: the existing one, or a new one when the database is missing
    /// or holds no user object. Anything else is refused.
    /// </summary>
    public async Task<SeedState> MarkOrResumeAsync(CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(cancellationToken))
        {
            await using SqlConnection master = await OpenMasterAsync(cancellationToken);

            // DDL takes no parameter for an identifier; QUOTENAME escapes the name read from the connection string.
            await using var create = new SqlCommand(
                "DECLARE @sql nvarchar(max) = N'CREATE DATABASE ' + QUOTENAME(@name) + N';'; EXEC sp_executesql @sql;",
                master)
            { CommandTimeout = 600 };
            create.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = DatabaseName;
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        SeedState? existing = await ReadStateAsync(cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        await using SqlConnection connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        await using (var count = new SqlCommand("SELECT COUNT(*) FROM sys.objects WITH (TABLOCK, HOLDLOCK) WHERE is_ms_shipped = 0;", connection, transaction))
        {
            if ((int)(await count.ExecuteScalarAsync(cancellationToken))! != 0)
            {
                throw new SeedRefusedException(
                    $"Database '{DatabaseName}' is not empty and carries no seed marker; yanki-seed writes only to a database it marked while it was empty.");
            }
        }

        foreach (string sql in MarkerDdl)
        {
            await using var ddl = new SqlCommand(sql, connection, transaction);
            await ddl.ExecuteNonQueryAsync(cancellationToken);
        }

        Guid markerId = Guid.NewGuid();
        await using (var insert = new SqlCommand(
            """
            INSERT INTO yanki_seed.state (id, format, marker_id, marked_at, parameters, phase, progress, anchor, updated_at)
            VALUES (1, @format, @marker, SYSUTCDATETIME(), NULL, 0, 0, NULL, SYSUTCDATETIME());
            """,
            connection,
            transaction))
        {
            insert.Parameters.Add("@format", SqlDbType.Int).Value = StateFormat;
            insert.Parameters.Add("@marker", SqlDbType.UniqueIdentifier).Value = markerId;
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return (await ReadStateAsync(cancellationToken))!;
    }

    /// <summary>The marker, or a refusal when the database is missing or unmarked.</summary>
    public async Task<SeedState> RequireMarkedAsync(CancellationToken cancellationToken)
    {
        if (!await ExistsAsync(cancellationToken))
        {
            throw new SeedRefusedException($"Database '{DatabaseName}' does not exist.");
        }

        return await ReadStateAsync(cancellationToken)
            ?? throw new SeedRefusedException(
                $"Database '{DatabaseName}' carries no seed marker; yanki-seed works only on a database it marked while it was empty.");
    }

    /// <summary>
    /// Stops when the database holds an identity source or a user that the seed did not write (plan T12): a real
    /// directory, a real sign-in or a copied production database. Runs before every write.
    /// </summary>
    public async Task AssertOnlySeededIdentitiesAsync(SeedIds ids, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.users', N'U') IS NULL
                SELECT 0, 0;
            ELSE
                SELECT
                    (SELECT COUNT(*) FROM dbo.identity_sources
                      WHERE id <> @source OR name <> @name OR kind <> 0 OR config IS NOT NULL),
                    (SELECT COUNT(*) FROM dbo.users
                      WHERE identity_source_id <> @source OR external_id IS NOT NULL OR sid IS NOT NULL
                         OR upn IS NOT NULL OR email IS NOT NULL);
            """,
            connection)
        { CommandTimeout = 600 };
        command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = ids.Other(0);
        command.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = IdentitySourceName;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        int sources = reader.GetInt32(0);
        int users = reader.GetInt32(1);
        if (sources != 0 || users != 0)
        {
            throw new SeedRefusedException(
                $"Database '{DatabaseName}' holds {sources} identity source(s) and {users} user(s) that yanki-seed did not write " +
                "(a directory or a real sign-in); the seed stops.");
        }
    }

    /// <summary>
    /// Applies the product's migrations through its own runner (<c>IMigrationRunner</c>); with <paramref name="target"/>,
    /// only up to that migration, through EF Core's migrator (a database at an older schema, to measure the next migration).
    /// </summary>
    public async Task MigrateAsync(CancellationToken cancellationToken, string? target = null)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Yanki:Database:ConnectionString"] = ConnectionString,
                ["Yanki:Database:CommandTimeoutSeconds"] = "600",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddYankiData(configuration);
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        IMigrationRunner runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();

        // The first migration turns on RCSI, which wants to be the only connection in the database.
        SqlConnection.ClearAllPools();
        if (target is not null)
        {
            YankiDbContext context = scope.ServiceProvider.GetRequiredService<YankiDbContext>();
            context.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
            await context.GetService<IMigrator>().MigrateAsync(target, cancellationToken);
            List<string> applied = [.. await context.Database.GetAppliedMigrationsAsync(cancellationToken)];
            if (applied.Count == 0 || applied[^1] != target)
            {
                throw new InvalidOperationException($"The schema is not at {target} after the migration run.");
            }

            return;
        }

        await runner.MigrateAsync(cancellationToken);
        MigrationStatus status = await runner.GetStatusAsync(cancellationToken);
        if (status.Pending.Count != 0)
        {
            throw new InvalidOperationException("Migrations are still pending after the migration run.");
        }
    }

    public async Task SaveParametersAsync(SeedParameters parameters, DateTime anchor, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "UPDATE yanki_seed.state SET parameters = @p, anchor = @anchor, updated_at = SYSUTCDATETIME() WHERE id = 1 AND parameters IS NULL;",
            connection);
        command.Parameters.Add("@p", SqlDbType.NVarChar, -1).Value = parameters.ToCanonicalJson();
        AddTime(command, "@anchor", anchor);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records progress; inside the caller's transaction when it passes one.</summary>
    public static async Task SetProgressAsync(SqlConnection connection, SqlTransaction? transaction, int phase, long progress, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            "UPDATE yanki_seed.state SET phase = @phase, progress = @progress, updated_at = SYSUTCDATETIME() WHERE id = 1;",
            connection,
            transaction);
        command.Parameters.Add("@phase", SqlDbType.Int).Value = phase;
        command.Parameters.Add("@progress", SqlDbType.BigInt).Value = progress;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static void AddTime(SqlCommand command, string name, DateTime value)
    {
        SqlParameter parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = value;
    }

    public static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static readonly string[] MarkerDdl =
    [
        "EXEC (N'CREATE SCHEMA yanki_seed;');",
        """
        CREATE TABLE yanki_seed.state (
            id int NOT NULL CONSTRAINT pk_yanki_seed_state PRIMARY KEY CONSTRAINT ck_yanki_seed_state_single CHECK (id = 1),
            format int NOT NULL,
            marker_id uniqueidentifier NOT NULL,
            marked_at datetime2(3) NOT NULL,
            parameters nvarchar(max) NULL,
            phase int NOT NULL,
            progress bigint NOT NULL,
            anchor datetime2(3) NULL,
            updated_at datetime2(3) NOT NULL);
        """,
    ];
}
