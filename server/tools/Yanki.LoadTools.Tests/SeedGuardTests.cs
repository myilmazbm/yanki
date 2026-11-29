#pragma warning disable CS0436 // LoadSessionTokens is compiled into this project and into both tools on purpose.
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Yanki.IntegrationTests.Data;
using Yanki.Seed;
using Yanki.Tools.Shared;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The seed writes only to a database it marked while it was empty, and stops when it finds an identity that did
/// not come from itself (plan T12). These are the regressions that would otherwise reach a real database.
/// </summary>
public sealed class SeedGuardTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task A_database_the_seed_did_not_mark_is_refused_by_every_command()
    {
        // The fixture's database: migrated by the product, holding data, never marked by the seed.
        string[][] commands =
        [
            ["run", "--users", "10", "--messages", "10"],
            ["sessions"],
            ["report"],
            ["backup", "--to", "unused.bak"],
        ];
        Environment.SetEnvironmentVariable(LoadSessionTokens.SecretVariable, new string('s', LoadSessionTokens.MinimumSecretLength));
        foreach (string[] command in commands)
        {
            SeedArguments arguments = SeedArguments.Parse([command[0], "--connection", fixture.ConnectionString, .. command[1..]], TextWriter.Null)!;
            await Assert.ThrowsAsync<SeedRefusedException>(() => SeedProgram.RunAsync(arguments, TextWriter.Null, TextWriter.Null, CancellationToken.None));
        }

        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM sys.schemas WHERE name = N'yanki_seed';", CancellationToken.None));
    }

    [RequiresSqlServerFact]
    public async Task A_marked_database_is_seeded_resumably_and_refused_once_a_foreign_identity_appears()
    {
        var builder = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            InitialCatalog = "yanki_seedtest_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant(),
        };
        string connectionString = builder.ConnectionString;
        Environment.SetEnvironmentVariable(LoadSessionTokens.SecretVariable, new string('s', LoadSessionTokens.MinimumSecretLength));
        string[] run = ["run", "--connection", connectionString, "--users", "40", "--messages", "3000", "--groups", "5", "--channels", "1", "--dm-max", "10"];
        try
        {
            Assert.Equal(0, await SeedProgram.RunAsync(SeedArguments.Parse(run, TextWriter.Null)!, TextWriter.Null, TextWriter.Null, CancellationToken.None));
            Assert.Equal(3000, await ScalarAsync(connectionString, "SELECT COUNT_BIG(*) FROM dbo.messages;"));
            Assert.Equal(SeedPhase.Done, await ScalarAsync(connectionString, "SELECT phase FROM yanki_seed.state;"));

            // A resume of a finished seed writes nothing.
            Assert.Equal(0, await SeedProgram.RunAsync(SeedArguments.Parse(run, TextWriter.Null)!, TextWriter.Null, TextWriter.Null, CancellationToken.None));
            Assert.Equal(3000, await ScalarAsync(connectionString, "SELECT COUNT_BIG(*) FROM dbo.messages;"));

            // A directory source appears (a copied or reused database): the seed stops.
            await ScalarAsync(
                connectionString,
                "INSERT INTO dbo.identity_sources (id, kind, name, home_domain, enabled, created_at, updated_at) VALUES (NEWID(), 1, N'corp.example', N'corp.example', 1, SYSUTCDATETIME(), SYSUTCDATETIME()); SELECT 0;");
            await Assert.ThrowsAsync<SeedRefusedException>(() =>
                SeedProgram.RunAsync(SeedArguments.Parse(["sessions", "--connection", connectionString], TextWriter.Null)!, TextWriter.Null, TextWriter.Null, CancellationToken.None));
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString);
            await master.OpenAsync();
            await using var drop = new SqlCommand(
                """
                DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name) + N';';
                IF DB_ID(@name) IS NOT NULL EXEC sp_executesql @sql;
                """,
                master);
            drop.Parameters.AddWithValue("@name", builder.InitialCatalog);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
