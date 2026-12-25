using Microsoft.Extensions.Logging;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;

namespace Yanki.Data.Operations;

/// <summary>
/// Log lines of m3-ops' data side (event ids 3800–3849; the host side uses 3850–3899). No line carries a token, a
/// user, session or conversation id, a report's text or a provider message: a transient SQL failure is described by
/// its <see cref="DataFailure"/> fields only.
/// </summary>
internal static partial class OperationsLog
{
    private const int First = YankiLogEventIds.OperationsFirst;

    /// <summary>Writes the right line for a failed background write of <paramref name="what"/>.</summary>
    public static void WriteFailed(ILogger logger, string what, int rows, Exception exception)
    {
        if (exception is DataUnavailableException unavailable)
        {
            DataFailure f = unavailable.Failure;
            WriteUnavailable(logger, what, rows, f.StageName, f.Kind, f.ErrorNumber, f.ErrorClass);
        }
        else
        {
            WriteError(logger, what, rows, exception);
        }
    }

    [LoggerMessage(EventId = First + 0, Level = LogLevel.Warning,
        Message = "Writing {Rows} {What} failed because the database is unavailable (stage {Stage}, kind {Kind}, SQL error {ErrorNumber} class {ErrorClass}); kept for the next attempt.")]
    private static partial void WriteUnavailable(ILogger logger, string what, int rows, string stage, string kind, int errorNumber, int errorClass);

    [LoggerMessage(EventId = First + 1, Level = LogLevel.Error,
        Message = "Writing {Rows} {What} failed; they are given up.")]
    private static partial void WriteError(ILogger logger, string what, int rows, Exception exception);

    [LoggerMessage(EventId = First + 2, Level = LogLevel.Warning,
        Message = "Dropped {Rows} {What}: {Reason}.")]
    public static partial void Dropped(ILogger logger, int rows, string what, string reason);

    [LoggerMessage(EventId = First + 3, Level = LogLevel.Information,
        Message = "Retention deleted {Rows} rows of {Table} older than {Cutoff:O}.")]
    public static partial void Swept(ILogger logger, long rows, string table, DateTime cutoff);

    [LoggerMessage(EventId = First + 4, Level = LogLevel.Warning,
        Message = "The retention sweep of {Table} failed; it runs again at the next interval.")]
    public static partial void SweepFailed(ILogger logger, string table, Exception exception);

    [LoggerMessage(EventId = First + 5, Level = LogLevel.Information,
        Message = "The loss audit is on: each session-day's first successful /sync, digest request and completion report are recorded in loss_audits.")]
    public static partial void LossAuditOn(ILogger logger);

    [LoggerMessage(EventId = First + 6, Level = LogLevel.Warning,
        Message = "Writing {Rows} {What} failed unexpectedly ({Error}); kept for the next attempt.")]
    public static partial void WriteKept(ILogger logger, int rows, string what, string error);
}
