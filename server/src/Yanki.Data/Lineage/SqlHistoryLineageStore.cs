using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;

namespace Yanki.Data.Lineage;

/// <summary>
/// <see cref="IHistoryLineageStore"/>: the row <see cref="Slot"/> of <c>cluster_secrets</c>. Not a secret: the text is in
/// <c>public_part</c> and <c>protected_value</c> is empty. Every change names the text it replaces, so nodes that notice
/// the same restore at the same moment agree on one new value.
/// </summary>
internal sealed class SqlHistoryLineageStore(SqlConnectionSource connections, TimeProvider timeProvider) : IHistoryLineageStore
{
    /// <summary>The row's name.</summary>
    public const string Slot = "chat-lineage";

    private const int MaxAttempts = 5;

    private const string ReadSql =
        """
        SELECT
            (SELECT public_part FROM dbo.cluster_secrets WHERE name = @name),
            (SELECT recovery_fork_guid FROM sys.database_recovery_status WHERE database_id = DB_ID()),
            (SELECT replica_id FROM sys.databases WHERE database_id = DB_ID());
        """;

    private const string InsertSql =
        """
        INSERT INTO dbo.cluster_secrets (name, public_part, protected_value, updated_at)
        SELECT @name, @text, '', @now
        WHERE NOT EXISTS (SELECT 1 FROM dbo.cluster_secrets WITH (UPDLOCK, HOLDLOCK) WHERE name = @name);
        """;

    private const string ReplaceSql =
        "UPDATE dbo.cluster_secrets SET public_part = @text, updated_at = @now WHERE name = @name AND public_part = @old;";

    /// <summary>What the database says.</summary>
    /// <param name="Text">The stored text as it is; null when there is no row.</param>
    /// <param name="Fork">The current recovery fork; null when the account cannot read it.</param>
    /// <param name="Replicated">The database is in an availability group.</param>
    internal readonly record struct State(string? Text, Guid? Fork, bool Replicated);

    public async Task<HistoryLineageRead> ReadAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        for (int attempt = 1; ; attempt++)
        {
            State state = await ReadStateAsync(connection, connections.CommandTimeoutSeconds, cancellationToken);
            StoredLineage? stored = StoredLineage.Parse(state.Text);
            StoredLineage next = StoredLineage.Next(stored, state.Fork, state.Replicated);
            if (next == stored || await TryStoreAsync(connection, state.Text, next, cancellationToken))
            {
                return new HistoryLineageRead(next.Value, stored is { } before && before.Id != next.Id);
            }

            // Another node wrote first: its value counts.
            if (attempt == MaxAttempts)
            {
                throw new InvalidOperationException("The lineage row kept changing while it was read.");
            }
        }
    }

    public async Task<string> RenewAsync(CancellationToken cancellationToken)
    {
        // Without the fork: the nodes note the current one themselves, so doctor keeps saying what THEIR account can read.
        var next = new StoredLineage(Guid.NewGuid(), null);
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken);
        for (int attempt = 1; ; attempt++)
        {
            State state = await ReadStateAsync(connection, connections.CommandTimeoutSeconds, cancellationToken);
            if (await TryStoreAsync(connection, state.Text, next, cancellationToken))
            {
                return next.Value;
            }

            if (attempt == MaxAttempts)
            {
                throw new InvalidOperationException("The lineage row kept changing while it was replaced.");
            }
        }
    }

    internal static async Task<State> ReadStateAsync(SqlConnection connection, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(ReadSql, connection) { CommandTimeout = timeoutSeconds };
        command.Parameters.Add("@name", SqlDbType.VarChar, 64).Value = Slot;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new State(
            await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetString(0),
            await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetGuid(1),
            !await reader.IsDBNullAsync(2, cancellationToken));
    }

    private async Task<bool> TryStoreAsync(SqlConnection connection, string? old, StoredLineage next, CancellationToken cancellationToken)
    {
        await using SqlCommand command = connections.NewCommand(old is null ? InsertSql : ReplaceSql, connection);
        command.Parameters.Add("@name", SqlDbType.VarChar, 64).Value = Slot;
        command.Parameters.Add("@text", SqlDbType.VarChar, 256).Value = next.ToText();
        SqlTime.AddTimestamp(command, "@now", SqlTime.UtcNow(timeProvider));
        if (old is not null)
        {
            command.Parameters.Add("@old", SqlDbType.VarChar, 256).Value = old;
        }

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
