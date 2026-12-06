using System.Diagnostics.Metrics;

namespace Yanki.Files.Sweeping;

/// <summary>
/// The sweeper's instruments (meter <see cref="MeterName"/>): what each pass did with the objects it looked at, and how each
/// pass ended. Diagnostic only. Tag values come from the closed sets below; no id, key or name is ever a tag.
/// </summary>
/// <remarks>The names are this package's until the lead moves them into <c>YankiInstruments</c> (a shared Core file).</remarks>
public static class FileSweeperMetrics
{
    /// <summary>The files module's meter.</summary>
    public const string MeterName = "Yanki.Files";

    /// <summary>Objects (sessions, rows, temporary objects, listed files) a pass handled, by pass and result.</summary>
    public const string ItemsName = "yanki.files.sweep.items";

    /// <summary>Passes run, by pass and outcome.</summary>
    public const string PassesName = "yanki.files.sweep.passes";

    private const string PassTag = "pass";
    private const string ResultTag = "result";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Items = Meter.CreateCounter<long>(
        ItemsName, "{item}", "Objects a file sweeper pass handled, by pass and result.");

    private static readonly Counter<long> Passes = Meter.CreateCounter<long>(
        PassesName, "{pass}", "File sweeper passes, by pass and outcome.");

    /// <summary>Counts <paramref name="count"/> items of <paramref name="pass"/> with <paramref name="result"/>.</summary>
    public static void Item(FileSweepPass pass, FileSweepResult result, long count = 1)
    {
        if (count > 0)
        {
            Items.Add(
                count,
                new KeyValuePair<string, object?>(PassTag, PassName(pass)),
                new KeyValuePair<string, object?>(ResultTag, ResultName(result)));
        }
    }

    /// <summary>Counts one ended pass.</summary>
    public static void Pass(FileSweepPass pass, FileSweepOutcome outcome) =>
        Passes.Add(
            1,
            new KeyValuePair<string, object?>(PassTag, PassName(pass)),
            new KeyValuePair<string, object?>(ResultTag, OutcomeName(outcome)));

    /// <summary>The tag value (and log name) of a pass.</summary>
    public static string PassName(FileSweepPass pass) => pass switch
    {
        FileSweepPass.Sessions => "sessions",
        FileSweepPass.Unbound => "unbound",
        FileSweepPass.Deleted => "deleted",
        FileSweepPass.Harmful => "harmful",
        FileSweepPass.Unstored => "unstored",
        FileSweepPass.Temporary => "temporary",
        FileSweepPass.FinalListing => "final-listing",
        _ => throw new ArgumentOutOfRangeException(nameof(pass), pass, null),
    };

    /// <summary>The tag value of a result.</summary>
    public static string ResultName(FileSweepResult result) => result switch
    {
        FileSweepResult.Removed => "removed",
        FileSweepResult.Repaired => "repaired",
        FileSweepResult.Changed => "changed",
        FileSweepResult.Busy => "busy",
        FileSweepResult.Waiting => "waiting",
        FileSweepResult.Conflict => "conflict",
        FileSweepResult.Missing => "missing",
        FileSweepResult.Orphan => "orphan",
        FileSweepResult.Foreign => "foreign",
        _ => throw new ArgumentOutOfRangeException(nameof(result), result, null),
    };

    /// <summary>The tag value (and log name) of an outcome.</summary>
    public static string OutcomeName(FileSweepOutcome outcome) => outcome switch
    {
        FileSweepOutcome.Complete => "complete",
        FileSweepOutcome.Partial => "partial",
        FileSweepOutcome.ShareUnavailable => "share-unavailable",
        FileSweepOutcome.SqlError => "sql-error",
        FileSweepOutcome.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };
}

/// <summary>The sweeper's passes (docs/operations.md §13.6).</summary>
public enum FileSweepPass
{
    /// <summary>Upload sessions past their expiry: the temporary object, then the session and its parts.</summary>
    Sessions,

    /// <summary>Completed files no message bound within seven days.</summary>
    Unbound,

    /// <summary>Condemned rows (a deleted message's attachments past the grace; unbound ones at once): content, then rows.</summary>
    Deleted,

    /// <summary>Harmful files whose content is still there (K7): content only, the row stays.</summary>
    Harmful,

    /// <summary>Rows whose move to the final key is not recorded: finish or record it.</summary>
    Unstored,

    /// <summary>Temporary objects no session or attachment names, old enough that no session can own them.</summary>
    Temporary,

    /// <summary>Final files no attachment row names: counted and reported, never deleted.</summary>
    FinalListing,
}

/// <summary>What a pass did with one object.</summary>
public enum FileSweepResult
{
    /// <summary>Its content (if any) and then its row (or the object itself) were removed.</summary>
    Removed,

    /// <summary>A half-done move was finished or recorded.</summary>
    Repaired,

    /// <summary>The row changed after it was read (bound, completed, taken by another sweeper): left alone.</summary>
    Changed,

    /// <summary>Another handle holds the object (a writer still open): left for the next pass.</summary>
    Busy,

    /// <summary>Not yet removable (a completed session whose check has not run).</summary>
    Waiting,

    /// <summary>Both the temporary object and the final file exist for one row: left, reported.</summary>
    Conflict,

    /// <summary>Neither the temporary object nor the final file exists for an unstored row: left, reported.</summary>
    Missing,

    /// <summary>A final file no row names: left, reported.</summary>
    Orphan,

    /// <summary>A key the sweeper did not make, or a row whose recorded key is not its own: left, reported.</summary>
    Foreign,
}

/// <summary>How a pass ended.</summary>
public enum FileSweepOutcome
{
    /// <summary>It looked at everything it was due to.</summary>
    Complete,

    /// <summary>It reached its per-pass bound; the rest waits for the next run.</summary>
    Partial,

    /// <summary>The share could not be listed or reached: the pass stopped (never read as "nothing there").</summary>
    ShareUnavailable,

    /// <summary>SQL failed: the pass stopped.</summary>
    SqlError,

    /// <summary>Another error stopped the pass.</summary>
    Failed,
}
