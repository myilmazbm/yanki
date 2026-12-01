using System.Diagnostics.Metrics;
using Yanki.Core.Diagnostics;

namespace Yanki.Data.Operations;

/// <summary>
/// The instruments of <see cref="YankiInstruments.Meters.Operations"/> (m3-ops): rows the minute writer wrote, client
/// error reports by kind and result, rows the retention sweeper deleted, loss audit recordings. One static meter: the
/// counters are cheap and are recorded off the hot paths (intake, writers, sweeper). Tag values come from closed sets
/// only (<see cref="Core.Operations.ClientErrorKinds"/>, <see cref="YankiInstruments.TagValues.ClientErrorResults"/>,
/// the table names of the sweeper, the loss audit types and results).
/// </summary>
public static class OperationsMetrics
{
    private static readonly Meter Meter = new(YankiInstruments.Meters.Operations);

    private static readonly Counter<long> MetricRows = Meter.CreateCounter<long>(
        YankiInstruments.Operations.MetricRowsWritten, "{row}", "metrics_1m rows written by this node, by result.");

    private static readonly Counter<long> ClientErrors = Meter.CreateCounter<long>(
        YankiInstruments.Operations.ClientErrors, "{report}", "Client error reports, by kind and result.");

    private static readonly Counter<long> RetentionDeleted = Meter.CreateCounter<long>(
        YankiInstruments.Operations.RetentionDeleted, "{row}", "Rows deleted by the retention sweeper, by table.");

    private static readonly Counter<long> LossAuditRecords = Meter.CreateCounter<long>(
        YankiInstruments.Operations.LossAuditRecords, "{event}", "Loss audit recordings, by type and result.");

    /// <summary>Result values of <see cref="YankiInstruments.Operations.MetricRowsWritten"/>.</summary>
    public static class RowResults
    {
        /// <summary>Committed.</summary>
        public const string Ok = "ok";

        /// <summary>Given up (the node kept failing to write them).</summary>
        public const string Failed = "failed";
    }

    /// <summary>Type values of <see cref="YankiInstruments.Operations.LossAuditRecords"/>.</summary>
    public static class LossAuditTypes
    {
        /// <summary>A successful <c>/sync</c>.</summary>
        public const string Synced = "synced";

        /// <summary>A digest request answered 200.</summary>
        public const string Digest = "digest";

        /// <summary>A completion report.</summary>
        public const string Completed = "completed";
    }

    /// <summary>Result values of <see cref="YankiInstruments.Operations.LossAuditRecords"/>.</summary>
    public static class LossAuditResults
    {
        /// <summary>Part of a committed batch.</summary>
        public const string Written = "written";

        /// <summary>A later sighting of a session-day this node already recorded: no write.</summary>
        public const string Coalesced = "coalesced";

        /// <summary>The queue was full, or the pending set too large while SQL failed.</summary>
        public const string Dropped = "dropped";

        /// <summary>The batch failed with a non-transient error and was given up.</summary>
        public const string Failed = "failed";
    }

    /// <summary>Counts <paramref name="rows"/> minute rows with <paramref name="result"/>.</summary>
    public static void MetricRowsWritten(long rows, string result)
    {
        if (rows > 0)
        {
            MetricRows.Add(rows, new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));
        }
    }

    /// <summary>Counts one client error report (<paramref name="kind"/> null when the report named no valid kind).</summary>
    public static void ClientError(string? kind, string result, long count = 1)
    {
        if (count <= 0)
        {
            return;
        }

        var resultTag = new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result);
        if (kind is null)
        {
            ClientErrors.Add(count, resultTag);
        }
        else
        {
            ClientErrors.Add(count, new KeyValuePair<string, object?>(YankiInstruments.Tags.Kind, kind), resultTag);
        }
    }

    /// <summary>Counts rows the sweeper deleted from <paramref name="table"/>.</summary>
    public static void Retention(string table, long rows)
    {
        if (rows > 0)
        {
            RetentionDeleted.Add(rows, new KeyValuePair<string, object?>(YankiInstruments.Tags.Table, table));
        }
    }

    /// <summary>Counts loss audit recordings.</summary>
    public static void LossAudit(string type, string result, long count = 1)
    {
        if (count > 0)
        {
            LossAuditRecords.Add(
                count,
                new KeyValuePair<string, object?>(YankiInstruments.Tags.Type, type),
                new KeyValuePair<string, object?>(YankiInstruments.Tags.Result, result));
        }
    }
}
