using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Yanki.Data;
using Yanki.Data.Migrations;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// P20 (at): the migration that widens <c>teams.description</c> and <c>conversations.topic</c> to the protocol's limit is a
/// length increase and nothing else (no row written, no index touched), and the live schema holds 2,000 UTF-16 units.
/// </summary>
public sealed partial class M3TextLengthsMigrationTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    [RequiresSqlServerFact]
    public async Task The_text_migration_only_widens_two_columns()
    {
        await using AsyncServiceScope scope = fixture.CreateScope();
        IMigrator migrator = scope.ServiceProvider.GetRequiredService<YankiDbContext>().GetService<IMigrator>();
        string up = migrator.GenerateScript(fromMigration: M3Messaging.Id, toMigration: M3TextLengths.Id);

        Assert.Equal(
            ["ALTER TABLE [teams] ALTER COLUMN [description] nvarchar(2000) NULL", "ALTER TABLE [conversations] ALTER COLUMN [topic] nvarchar(2000) NULL"],
            AlterColumn().Matches(up).Select(static m => m.Value));
        Assert.DoesNotMatch(DataOrIndex(), up);

        // max_length is in bytes: 4,000 for nvarchar(2000).
        Assert.Equal((short?)4000, await fixture.ScalarAsync<short>(
            "SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID(N'teams') AND name = N'description';", CancellationToken.None));
        Assert.Equal((short?)4000, await fixture.ScalarAsync<short>(
            "SELECT max_length FROM sys.columns WHERE object_id = OBJECT_ID(N'conversations') AND name = N'topic';", CancellationToken.None));
    }

    [GeneratedRegex(@"ALTER TABLE \[\w+\] ALTER COLUMN \[\w+\] nvarchar\(\d+\) NULL")]
    private static partial Regex AlterColumn();

    // Anything but the column changes and the history row: a data statement on a table of the model, or an index.
    [GeneratedRegex(@"\bUPDATE\s+\[(?!__EFMigrationsHistory)|\bINSERT\s+INTO\s+\[(?!__EFMigrationsHistory)|\bDELETE\s+FROM\b|\bINDEX\b", RegexOptions.IgnoreCase)]
    private static partial Regex DataOrIndex();
}
