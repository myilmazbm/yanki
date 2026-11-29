using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// The SQL side of a local cluster: the default LocalDB instance (created on demand, deleted by <c>down</c> only if
/// <c>up</c> created it), the database (created with its files in the cluster's folder, dropped only if <c>up</c>
/// created it), the SQL process id for its processor mask, and the node registry. The connection string is never
/// printed or stored.
/// </summary>
internal static class SqlSide
{
    /// <summary>Environment variable that names another SQL instance and database (the 500M run's lab SQL, say).</summary>
    public const string ConnectionVariable = "YANKILOAD_CONNECTION";

    public const string DefaultInstance = "YankiE2E";

    /// <summary>The connection string of a cluster: the environment's, or the default LocalDB one.</summary>
    public static string ConnectionString(DatabaseInfo database) =>
        database.ConnectionVariable is { } variable
            ? Environment.GetEnvironmentVariable(variable) ?? throw new InvalidOperationException($"{variable} is not set; the cluster was brought up with it.")
            : LocalDbConnection(database.LocalDbInstance ?? DefaultInstance, database.Name);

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
