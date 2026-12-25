using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Data;
using Yanki.Data.Lineage;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// The lineage's row on LocalDB. A restore is played by the row: a restored database holds the fork of the backup's time
/// while SQL Server reports another one (measured with real backups in m5-fix-restore-lineage). Own database.
/// </summary>
public sealed class HistoryLineageStoreTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private const string StoredText = "SELECT public_part FROM cluster_secrets WHERE name = 'chat-lineage';";

    [RequiresSqlServerFact]
    public async Task Nodes_agree_on_one_value_and_a_restore_or_the_command_replaces_it()
    {
        CancellationToken ct = CancellationToken.None;
        IHistoryLineageStore[] nodes = [.. Enumerable.Range(0, 8).Select(_ => new SqlHistoryLineageStore(fixture.Resolve<SqlConnectionSource>(), TimeProvider.System))];

        Assert.Contains("not recorded", await DetectionAsync(ct), StringComparison.Ordinal);

        HistoryLineageRead first = await AgreeAsync(nodes, ct);
        Assert.False(first.RestoreNoticed);
        Assert.Equal(first, await nodes[0].ReadAsync(ct));
        Assert.Equal(32, first.Value.Length);
        Assert.Equal("automatic", await DetectionAsync(ct));

        // The backup's row under another fork.
        await ExecuteAsync($"UPDATE cluster_secrets SET public_part = '{first.Value}/{Guid.NewGuid():N}' WHERE name = 'chat-lineage';", ct);
        Assert.Equal("restore pending", await DetectionAsync(ct));
        HistoryLineageRead restored = await AgreeAsync(nodes, ct);
        Assert.NotEqual(first.Value, restored.Value);

        // The command: another value, which the nodes keep and complete with the fork.
        string renewed = await nodes[0].RenewAsync(ct);
        Assert.NotEqual(restored.Value, renewed);
        Assert.Equal("manual", await DetectionAsync(ct));
        Assert.Equal(new HistoryLineageRead(renewed, false), await nodes[1].ReadAsync(ct));
        Assert.Equal("automatic", await DetectionAsync(ct));
        Assert.StartsWith(renewed + "/", await fixture.ScalarAsync<string>(StoredText, ct), StringComparison.Ordinal);
    }

    private static async Task<HistoryLineageRead> AgreeAsync(IHistoryLineageStore[] nodes, CancellationToken ct)
    {
        HistoryLineageRead[] reads = await Task.WhenAll(nodes.Select(n => Task.Run(() => n.ReadAsync(ct), ct)));
        return reads[0] with { RestoreNoticed = reads.Any(r => r.RestoreNoticed), Value = Assert.Single(reads.Select(r => r.Value).Distinct()) };
    }

    private async Task<string> DetectionAsync(CancellationToken ct)
    {
        DoctorResult result = await fixture.Resolve<IEnumerable<IDoctorCheck>>().Single(c => c.Name == "sql").RunAsync(ct);
        return result.Details!["restoreDetection"];
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using SqlConnection connection = await fixture.Resolve<SqlConnectionSource>().OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(ct);
    }
}
