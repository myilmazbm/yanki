namespace Yanki.Core.Data;

/// <summary>
/// The line of history this node serves: <c>lineage</c> of <c>GET /api/v1/sync</c> (docs/protocol.md, client watermark
/// rule 6). An opaque text of at most 64 characters, the same on every node; another value means that the database went
/// back (a restore) or was replaced, so that <c>seq</c> and <c>rev</c> values may have been given out again.
/// </summary>
public interface IHistoryLineage
{
    /// <summary>
    /// The value held in memory; no query. Null while the node could not read it (the answer then carries none and no
    /// client resets). Waits only while the node's very first read is still running.
    /// </summary>
    ValueTask<string?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>Where the value lives (SQL).</summary>
public interface IHistoryLineageStore
{
    /// <summary>
    /// Reads the value; creates it when the database has none and replaces it when SQL Server says that the database
    /// was restored since it was written.
    /// </summary>
    Task<HistoryLineageRead> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Replaces the value (<c>yanki lineage renew</c>). Returns the new one.</summary>
    Task<string> RenewAsync(CancellationToken cancellationToken);
}

/// <summary>One read of the store.</summary>
/// <param name="Value">The value to serve.</param>
/// <param name="RestoreNoticed">This read found a restore and replaced the value.</param>
public sealed record HistoryLineageRead(string Value, bool RestoreNoticed);
