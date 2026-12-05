using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Files;

/// <summary>
/// Reads and writes <c>file_share_checks</c>: each node's last share check with its own (service) identity. One short
/// statement each; no transaction, nothing of the share is touched here.
/// </summary>
public sealed class FileShareCheckStore(SqlConnectionSource connections)
{
    private const string UpsertSql = """
        UPDATE file_share_checks
           SET [identity] = @identity, available = @available, failed_step = @step, error_code = @code,
               latency_ms = @latency, checked_at = SYSUTCDATETIME()
         WHERE node_id = @node;
        IF @@ROWCOUNT = 0
            INSERT INTO file_share_checks (node_id, [identity], available, failed_step, error_code, latency_ms, checked_at)
            VALUES (@node, @identity, @available, @step, @code, @latency, SYSUTCDATETIME());
        """;

    private const string ReadSql = """
        SELECT [identity], available, failed_step, error_code, latency_ms, checked_at, SYSUTCDATETIME()
          FROM file_share_checks
         WHERE node_id = @node;
        """;

    /// <summary>Writes this node's row (SQL Server's clock stamps it).</summary>
    public async Task WriteAsync(string nodeId, string identity, FileShareProbeResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(UpsertSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@node", SqlDbType.NVarChar, 128).Value = nodeId;
        command.Parameters.Add("@identity", SqlDbType.NVarChar, 256).Value = identity.Length > 256 ? identity[..256] : identity;
        command.Parameters.Add("@available", SqlDbType.Bit).Value = result.Available;
        command.Parameters.Add("@step", SqlDbType.TinyInt).Value = result.FailedStep is { } step ? (byte)step : DBNull.Value;
        command.Parameters.Add("@code", SqlDbType.Int).Value = result.ErrorCode is { } code ? code : DBNull.Value;
        command.Parameters.Add("@latency", SqlDbType.Int).Value = result.Available
            ? (int)Math.Min(int.MaxValue, Math.Ceiling(result.Elapsed.TotalMilliseconds))
            : DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads a node's row and how old it is by SQL Server's clock; null when the node never wrote one.</summary>
    public async Task<(FileShareCheck Check, TimeSpan Age)?> ReadAsync(string nodeId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(ReadSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@node", SqlDbType.NVarChar, 128).Value = nodeId;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        bool noStep = await reader.IsDBNullAsync(2, cancellationToken).ConfigureAwait(false);
        bool noCode = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false);
        bool noLatency = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false);
        var check = new FileShareCheck
        {
            NodeId = nodeId,
            Identity = reader.GetString(0),
            Available = reader.GetBoolean(1),
            FailedStep = noStep ? null : (ShareProbeStep)reader.GetByte(2),
            ErrorCode = noCode ? null : reader.GetInt32(3),
            LatencyMs = noLatency ? null : reader.GetInt32(4),
            CheckedAt = DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
        };
        TimeSpan age = DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc) - check.CheckedAt;
        return (check, age < TimeSpan.Zero ? TimeSpan.Zero : age);
    }
}
