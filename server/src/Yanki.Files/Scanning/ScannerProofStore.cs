using System.Data;
using Microsoft.Data.SqlClient;
using Yanki.Core.Domain;
using Yanki.Data;

namespace Yanki.Files.Scanning;

/// <summary>
/// Reads and writes <c>scanner_proofs</c> (docs/data-model.md): one row per node. The check job reads its own node's row
/// before every scan; <c>yanki doctor</c> reads all of them; only the proof action writes (by an operator's command or the
/// worker's automatic renewal). One short statement each.
/// </summary>
public sealed class ScannerProofStore(SqlConnectionSource connections)
{
    private static long _writes;

    /// <summary>
    /// How many proof writes this process has begun (counted before and after each write). The check job compares it before
    /// and after a scan: a change means a proof was written meanwhile, and only then is the row read again.
    /// </summary>
    public static long Writes => Interlocked.Read(ref _writes);

    private const string Columns = "node_id, provider, provider_version, proven_size_bytes, detected, checked_at";

    private const string ReadSql = $"SELECT {Columns} FROM scanner_proofs WHERE node_id = @node;";

    private const string ReadAllSql = $"SELECT {Columns} FROM scanner_proofs ORDER BY node_id;";

    private const string UpsertSql = """
        UPDATE scanner_proofs
           SET provider = @provider, provider_version = @version, proven_size_bytes = @size, detected = @detected,
               checked_at = @at
         WHERE node_id = @node;
        IF @@ROWCOUNT = 0
            INSERT INTO scanner_proofs (node_id, provider, provider_version, proven_size_bytes, detected, checked_at)
            VALUES (@node, @provider, @version, @size, @detected, @at);
        """;

    /// <summary>The node's row, or null.</summary>
    public async Task<ScannerProof?> ReadAsync(string nodeId, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(ReadSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@node", SqlDbType.NVarChar, 128).Value = nodeId;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Map(reader) : null;
    }

    /// <summary>Every node's row, by node id.</summary>
    public async Task<IReadOnlyList<ScannerProof>> ReadAllAsync(CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(ReadAllSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<ScannerProof>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Map(reader));
        }

        return rows;
    }

    /// <summary>Writes the node's row (a failed attempt too: <see cref="ScannerProof.Detected"/> false).</summary>
    public async Task WriteAsync(ScannerProof proof, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proof);
        Interlocked.Increment(ref _writes);
        try
        {
            await WriteCoreAsync(proof, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Increment(ref _writes);
        }
    }

    private async Task WriteCoreAsync(ScannerProof proof, CancellationToken cancellationToken)
    {
        await using SqlConnection connection = await connections.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(UpsertSql, connection) { CommandTimeout = connections.CommandTimeoutSeconds };
        command.Parameters.Add("@node", SqlDbType.NVarChar, 128).Value = proof.NodeId;
        command.Parameters.Add("@provider", SqlDbType.NVarChar, ScannerProvider.MaxIdentityLength).Value = proof.Provider;
        command.Parameters.Add("@version", SqlDbType.NVarChar, ScannerProvider.MaxVersionLength).Value = proof.ProviderVersion;
        command.Parameters.Add("@size", SqlDbType.BigInt).Value = proof.ProvenSizeBytes;
        command.Parameters.Add("@detected", SqlDbType.Bit).Value = proof.Detected;
        SqlParameter at = command.Parameters.Add("@at", SqlDbType.DateTime2);
        at.Scale = 3;
        at.Value = proof.CheckedAt;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static ScannerProof Map(SqlDataReader reader) => new()
    {
        NodeId = reader.GetString(0),
        Provider = reader.GetString(1),
        ProviderVersion = reader.GetString(2),
        ProvenSizeBytes = reader.GetInt64(3),
        Detected = reader.GetBoolean(4),
        CheckedAt = DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
    };
}
