namespace Yanki.Core.Data;

/// <summary>
/// A transient backend failure (SQL Server unreachable, connection pool exhausted, command timeout,
/// deadlock victim, failover in progress). Thrown by the M2 data interfaces instead of the provider's own
/// exception, so callers outside <c>Yanki.Data</c> can tell "try again" from a bug without referencing
/// SqlClient: the WebSocket answers <c>UNAVAILABLE</c>, HTTP <c>503 unavailable</c>, and the client retries
/// with back-off. Every other exception from a data interface is a bug (<c>INTERNAL</c>).
/// </summary>
/// <remarks>
/// The message is fixed and safe to log; it never carries SQL text, server names or logins. The provider
/// exception is the <see cref="Exception.InnerException"/> for server-side logs only.
/// </remarks>
public sealed class DataUnavailableException : Exception
{
    /// <summary>The fixed message.</summary>
    public const string DefaultMessage = "The database is temporarily unavailable.";

    public DataUnavailableException()
        : base(DefaultMessage)
    {
    }

    public DataUnavailableException(string message)
        : base(message)
    {
    }

    public DataUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>What is known about the cause, safe to log (<see cref="DataFailure"/>).</summary>
    public DataFailure Failure { get; init; } = DataFailure.Unknown;
}
