using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

namespace Yanki.ContractTests.Flows.Runner;

/// <summary>
/// The name of a throw-away database on the test server (<c>YANKI_TEST_DB_SERVER</c>, LocalDB by default)
/// for a <see cref="ServerFlowHostBuilder"/>: the host creates and migrates it on startup; disposing drops it.
/// </summary>
internal sealed class FlowTestDatabase : IAsyncDisposable
{
    private readonly string _master;

    private FlowTestDatabase(string connectionString, string master, string name)
    {
        ConnectionString = connectionString;
        _master = master;
        Name = name;
    }

    public string ConnectionString { get; }

    public string Name { get; }

    public static Task<FlowTestDatabase> CreateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string server = Environment.GetEnvironmentVariable("YANKI_TEST_DB_SERVER") is { Length: > 0 } s ? s : @"(localdb)\MSSQLLocalDB";
        string name = "yanki_flow_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = server,
            InitialCatalog = name,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Encrypt = false,
            ConnectTimeout = 60,
        };
        string connectionString = builder.ConnectionString;
        builder.InitialCatalog = "master";
        return Task.FromResult(new FlowTestDatabase(connectionString, builder.ConnectionString, name));
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(_master);
        await connection.OpenAsync(CancellationToken.None);
        await using SqlCommand drop = connection.CreateCommand();

        // The name is generated hex; QUOTENAME escapes it anyway.
        drop.CommandText = """
            DECLARE @sql nvarchar(max) =
                N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;' +
                N'DROP DATABASE ' + QUOTENAME(@name) + N';';
            IF DB_ID(@name) IS NOT NULL EXEC sp_executesql @sql;
            """;
        drop.Parameters.AddWithValue("@name", Name);
        await drop.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
