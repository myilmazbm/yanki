namespace Yanki.Data.Lineage;

/// <summary>
/// The product's own identifier of the line of history, with SQL Server's recovery fork as a node last saw it
/// (<c>sys.database_recovery_status.recovery_fork_guid</c>: every RESTORE and every revert to a database snapshot gives
/// the database another one; a restart, a backup, offline/online and detach/attach do not).
/// </summary>
/// <remarks>
/// Clients see <see cref="Id"/> only. The fork is kept beside it instead of being part of the value, so that nodes whose
/// accounts may and may not read it serve the same value, and granting or losing that right changes nothing.
/// </remarks>
/// <param name="Id">The identifier.</param>
/// <param name="Fork">The fork it was last seen on; null while no node could read one.</param>
public readonly record struct StoredLineage(Guid Id, Guid? Fork)
{
    /// <summary>The value the clients see.</summary>
    public string Value => Id.ToString("N");

    /// <summary>The stored text: the identifier, and the fork after a slash when known.</summary>
    public string ToText() => Fork is { } fork ? $"{Id:N}/{fork:N}" : Value;

    /// <summary>Reads <see cref="ToText"/>; null for anything else.</summary>
    public static StoredLineage? Parse(string? text)
    {
        if (text is null)
        {
            return null;
        }

        string[] parts = text.Split('/');
        if (parts.Length > 2 || !Guid.TryParseExact(parts[0], "N", out Guid id))
        {
            return null;
        }

        if (parts.Length == 1)
        {
            return new StoredLineage(id, null);
        }

        return Guid.TryParseExact(parts[1], "N", out Guid fork) ? new StoredLineage(id, fork) : null;
    }

    /// <summary>What must be stored now.</summary>
    /// <param name="stored">What the database holds; null when nothing (a new database, or a backup older than the value).</param>
    /// <param name="fork">The database's current fork; null when this account cannot read it.</param>
    /// <param name="replicated">
    /// The database is in an availability group. Whether a failover without loss keeps the fork is not established, and a
    /// failover must not make every client start over, so there a new fork is only noted; <c>yanki doctor</c> then asks
    /// for the command after a restore.
    /// </param>
    public static StoredLineage Next(StoredLineage? stored, Guid? fork, bool replicated)
    {
        if (stored is not { } current)
        {
            return new StoredLineage(Guid.NewGuid(), fork);
        }

        if (fork is null || fork == current.Fork)
        {
            return current;
        }

        return current.Fork is null || replicated
            ? current with { Fork = fork }
            : new StoredLineage(Guid.NewGuid(), fork);
    }
}
