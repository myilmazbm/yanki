using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Yanki.Seed;

/// <summary>
/// Backup and restore of a seeded database (plan §6: the seeded database is backed up so a re-seed is never
/// needed). Paths are on the SQL Server host. Restore replaces only a database this tool marked (or a missing one)
/// and checks the marker of what it restored.
/// </summary>
internal static class SeedBackup
{
    public static async Task BackupAsync(SeedDatabase database, string path, bool compression, CancellationToken cancellationToken)
    {
        await using SqlConnection master = await database.OpenMasterAsync(cancellationToken);
        string with = "INIT, FORMAT, CHECKSUM, COPY_ONLY" + (compression ? ", COMPRESSION" : string.Empty);
        await using var command = new SqlCommand($"BACKUP DATABASE @db TO DISK = @path WITH {with};", master) { CommandTimeout = 0 };
        command.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = database.DatabaseName;
        command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = path;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task RestoreAsync(SeedDatabase database, string path, string? dataDirectory, CancellationToken cancellationToken)
    {
        bool exists = await database.ExistsAsync(cancellationToken);
        if (exists)
        {
            // Throws when the database to be replaced is not a seed database.
            await database.RequireMarkedAsync(cancellationToken);
        }

        SqlConnection.ClearAllPools();
        await using SqlConnection master = await database.OpenMasterAsync(cancellationToken);
        var moves = new List<(string Logical, string Physical)>();
        if (dataDirectory is not null)
        {
            await using var list = new SqlCommand("RESTORE FILELISTONLY FROM DISK = @path;", master) { CommandTimeout = 0 };
            list.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = path;
            await using SqlDataReader reader = await list.ExecuteReaderAsync(cancellationToken);
            int index = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                string logical = reader.GetString(reader.GetOrdinal("LogicalName"));
                string type = reader.GetString(reader.GetOrdinal("Type"));
                string extension = type == "L" ? ".ldf" : index == 0 ? ".mdf" : ".ndf";
                moves.Add((logical, Path.Combine(dataDirectory, $"{database.DatabaseName}_{index}{extension}")));
                index++;
            }
        }

        var sql = new StringBuilder();
        if (exists)
        {
            sql.Append("DECLARE @single nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE;'; EXEC sp_executesql @single;\n");
        }

        sql.Append("RESTORE DATABASE @db FROM DISK = @path WITH REPLACE, CHECKSUM");
        for (int i = 0; i < moves.Count; i++)
        {
            sql.Append(System.Globalization.CultureInfo.InvariantCulture, $", MOVE @logical{i} TO @physical{i}");
        }

        sql.Append(";\nDECLARE @multi nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@db) + N' SET MULTI_USER;'; EXEC sp_executesql @multi;");
        await using var command = new SqlCommand(sql.ToString(), master) { CommandTimeout = 0 };
        command.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = database.DatabaseName;
        command.Parameters.Add("@path", SqlDbType.NVarChar, 4000).Value = path;
        for (int i = 0; i < moves.Count; i++)
        {
            command.Parameters.Add($"@logical{i}", SqlDbType.NVarChar, 128).Value = moves[i].Logical;
            command.Parameters.Add($"@physical{i}", SqlDbType.NVarChar, 4000).Value = moves[i].Physical;
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
        SqlConnection.ClearAllPools();
        if (await database.ReadStateAsync(cancellationToken) is null)
        {
            throw new SeedRefusedException(
                $"The restored database '{database.DatabaseName}' carries no seed marker; yanki-seed will not write to it.");
        }
    }
}
