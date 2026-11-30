using System.Globalization;

namespace Yanki.Core.Data;

/// <summary>Where a transient backend failure happened.</summary>
public enum DataFailureStage
{
    /// <summary>Not recorded (an exception made outside the data layer).</summary>
    Unknown = 0,

    /// <summary>
    /// A connection could not be obtained: the pool's wait ran out, or opening a new physical connection failed (or the
    /// pool answered with the error of an earlier failed open, which SqlClient keeps for a blocking period).
    /// </summary>
    Connection = 1,

    /// <summary>A connection was obtained and the statement failed (timeout, deadlock victim, broken connection …).</summary>
    Statement = 2,
}

/// <summary>
/// What a <see cref="DataUnavailableException"/> knows about its cause, safe to log: the stage, the kind, the provider's
/// error number and class (never its message, which can carry server, database and login names) and how long the stage
/// ran before it failed. A connection failure that took well under a millisecond did not reach the server: the pool
/// answered it from a cached error.
/// </summary>
/// <param name="Stage">Where it failed.</param>
/// <param name="Kind">
/// <c>pool_timeout</c> (the wait for a pooled connection ran out), <c>sql_error</c> (a <c>SqlException</c>; see
/// <paramref name="ErrorNumber"/>), <c>no_backend</c> (nothing to ask), or <c>unknown</c>.
/// </param>
/// <param name="ErrorNumber">The first SQL error number (SNI errors carry the Windows error, e.g. 231, 233, 10054), 0 if none.</param>
/// <param name="ErrorClass">The SQL error class (severity), 0 if none.</param>
/// <param name="ElapsedMs">How long the failed stage ran, in milliseconds (-1 when not measured).</param>
public readonly record struct DataFailure(DataFailureStage Stage, string Kind, int ErrorNumber, int ErrorClass, double ElapsedMs)
{
    /// <summary>The failure of an exception made outside the data layer.</summary>
    public static DataFailure Unknown { get; } = new(DataFailureStage.Unknown, "unknown", 0, 0, -1);

    /// <summary>Nothing to ask (a node without the backend the request needs).</summary>
    public static DataFailure NoBackend { get; } = new(DataFailureStage.Unknown, "no_backend", 0, 0, -1);

    /// <summary>The stage as a lower-case log value.</summary>
    public string StageName => Stage switch
    {
        DataFailureStage.Connection => "connection",
        DataFailureStage.Statement => "statement",
        _ => "unknown",
    };

    /// <summary>One line for a log value, e.g. <c>connection sql_error 231 class 20 in 0.04 ms</c>.</summary>
    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"{StageName} {Kind} {ErrorNumber} class {ErrorClass} in {(ElapsedMs < 0 ? "?" : ElapsedMs.ToString("0.###", CultureInfo.InvariantCulture))} ms");
}
