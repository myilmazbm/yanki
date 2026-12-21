using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Yanki.Tools.Shared;

namespace Yanki.Seed;

/// <summary>The commands of <c>yanki-seed</c>.</summary>
internal static class SeedProgram
{
    /// <summary>Environment variable read when <c>--connection</c> is not given.</summary>
    public const string ConnectionVariable = "YANKILOAD_CONNECTION";

    public static async Task<int> RunAsync(SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (arguments.Command == "plan")
        {
            return await PlanAsync(arguments, output, error, cancellationToken);
        }

        // The environment variable keeps the connection string off a command line a driver would otherwise carry.
        string? connectionString = arguments.String("--connection") ?? Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync($"--connection (or {ConnectionVariable}) is required.");
            return 2;
        }

        SeedDatabase? database = SeedDatabase.Create(connectionString, out string? problem);
        if (database is null)
        {
            await error.WriteLineAsync(problem);
            return 2;
        }

        Func<Task<int>>? command = arguments.Command switch
        {
            "run" => () => RunSeedAsync(database, arguments, output, error, cancellationToken),
            "reads" => () => ReadsBench.RunAsync(database, arguments, output, error, cancellationToken),
            "sessions" => () => SessionsAsync(database, arguments, output, error, cancellationToken),
            "report" => () => ReportAsync(database, arguments, output, cancellationToken),
            "backup" => () => BackupAsync(database, arguments, output, error, cancellationToken),
            "restore" => () => RestoreAsync(database, arguments, output, error, cancellationToken),
            "audit" => () => AuditAsync(database, arguments, output, error, cancellationToken),
            "index" => () => IndexFeeder.RunAsync(database, arguments, output, error, cancellationToken),
            "search-bench" => () => SearchQueryBench.RunAsync(database, arguments, output, error, cancellationToken),
            "feed-bench" => () => FeedReadBench.RunAsync(database, arguments, output, error, cancellationToken),
            _ => null,
        };

        if (command is null)
        {
            await error.WriteLineAsync($"Unknown command '{arguments.Command}'.");
            return 2;
        }

        // Every option is read before the command touches the database, so a typo stops the run here.
        int code = await command();
        return code;
    }

    private static async Task<int> RunSeedAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        SeedParameters requested = arguments.Parameters();
        SessionTiming timing = Timing(arguments);
        int batchRows = arguments.Int("--batch-rows", 200_000);
        int tailBatch = arguments.Int("--tail-batch", 2_000);
        bool keepIndexes = arguments.Has("--keep-indexes");
        string? schemaTo = arguments.String("--schema-to");
        string? reportPath = arguments.String("--report");
        if (Unused(arguments, error)
            || (requested.Validate() is { } invalid && Fail(error, invalid))
            || (!Usable(timing) && Fail(error, "--session-hours must be positive and below --server-absolute-days.")))
        {
            return 2;
        }

        byte[]? secret = LoadSessionTokens.ReadSecret();
        if (secret is null)
        {
            await error.WriteLineAsync(
                $"{LoadSessionTokens.SecretVariable} must hold the run secret (at least {LoadSessionTokens.MinimumSecretLength} characters).");
            return 2;
        }

        var clock = Stopwatch.StartNew();
        SeedState state = await database.MarkOrResumeAsync(cancellationToken);
        var ids = new SeedIds(state.MarkerId);
        SeedParameters parameters = requested;
        if (state.Parameters is { } stored)
        {
            SeedParameters previous = SeedParameters.FromJson(stored);
            if (previous != requested)
            {
                await error.WriteLineAsync(
                    "The database was seeded with other plan parameters; a resume must pass the same values. Stored: " + stored);
                return 2;
            }

            parameters = previous;
            await output.WriteLineAsync($"Resuming '{database.DatabaseName}' at phase {state.Phase.ToString(CultureInfo.InvariantCulture)}.");
        }

        await database.MigrateAsync(cancellationToken, schemaTo);
        await database.AssertOnlySeededIdentitiesAsync(ids, cancellationToken);
        DateTime anchor = state.Anchor ?? DateTime.UtcNow;
        if (state.Parameters is null)
        {
            await database.SaveParametersAsync(parameters, anchor, cancellationToken);
        }

        await using (SqlConnection connection = await database.OpenAsync(cancellationToken))
        await using (var recovery = new SqlCommand(
            "DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET RECOVERY SIMPLE;'; EXEC sp_executesql @sql;",
            connection))
        {
            // A load-test database: the bulk load needs no point-in-time recovery, and the log stays small.
            await recovery.ExecuteNonQueryAsync(cancellationToken);
        }

        SeedPlan plan = SeedPlan.Build(parameters);
        await output.WriteLineAsync(SeedReport.Summary(plan));
        state = (await database.ReadStateAsync(cancellationToken))!;
        var writer = new SeedWriter(database, plan, ids, anchor, output)
        {
            BatchRows = batchRows,
            TailBatchRows = tailBatch,
            KeepIndexes = keepIndexes,
        };
        await writer.RunAsync(state, timing, secret, cancellationToken);
        await output.WriteLineAsync($"Seed of '{database.DatabaseName}' complete in {clock.Elapsed.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture)} min.");

        state = (await database.ReadStateAsync(cancellationToken))!;
        await WriteReportAsync(database, state, plan, reportPath, output, cancellationToken);
        return 0;
    }

    private static async Task<int> PlanAsync(SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        SeedParameters parameters = arguments.Parameters();
        if (Unused(arguments, error) || (parameters.Validate() is { } invalid && Fail(error, invalid)))
        {
            return 2;
        }

        SeedPlan plan = SeedPlan.Build(parameters);
        await output.WriteLineAsync(SeedReport.Summary(plan));
        await using Stream stdout = Console.OpenStandardOutput();
        await SeedReport.WritePlanAsync(plan, stdout, cancellationToken);
        await output.WriteLineAsync();
        return 0;
    }

    private static async Task<int> SessionsAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        SessionTiming timing = Timing(arguments);
        int devices = arguments.Int("--devices", 1);
        if (Unused(arguments, error) || (!Usable(timing) && Fail(error, "--session-hours must be positive and below --server-absolute-days."))
            || (devices is < 1 or > 4 && Fail(error, "--devices must be 1 to 4.")))
        {
            return 2;
        }

        byte[]? secret = LoadSessionTokens.ReadSecret();
        if (secret is null)
        {
            await error.WriteLineAsync($"{LoadSessionTokens.SecretVariable} must hold the run secret.");
            return 2;
        }

        SeedState state = await database.RequireMarkedAsync(cancellationToken);
        if (state.Parameters is null || state.Phase < SeedPhase.Conversations)
        {
            await error.WriteLineAsync("The database has no seeded users yet; use 'run'.");
            return 2;
        }

        var ids = new SeedIds(state.MarkerId);
        await database.AssertOnlySeededIdentitiesAsync(ids, cancellationToken);
        SeedPlan plan = SeedPlan.Build(SeedParameters.FromJson(state.Parameters));
        var writer = new SeedWriter(database, plan, ids, state.Anchor ?? DateTime.UtcNow, output);
        await writer.RegenerateSessionsAsync(timing, secret, cancellationToken, devices);
        return 0;
    }

    private static async Task<int> ReportAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, CancellationToken cancellationToken)
    {
        string? reportPath = arguments.String("--report");
        if (Unused(arguments, Console.Error))
        {
            return 2;
        }

        SeedState state = await database.RequireMarkedAsync(cancellationToken);
        if (state.Parameters is null)
        {
            throw new SeedRefusedException("The database is marked but holds no plan yet.");
        }

        SeedPlan plan = SeedPlan.Build(SeedParameters.FromJson(state.Parameters));
        await WriteReportAsync(database, state, plan, reportPath, output, cancellationToken);
        return 0;
    }

    private static async Task<int> BackupAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? path = arguments.String("--to");
        bool compression = arguments.Has("--compression");
        if (Unused(arguments, error) || path is null && Fail(error, "--to is required."))
        {
            return 2;
        }

        await database.RequireMarkedAsync(cancellationToken);
        var clock = Stopwatch.StartNew();
        await SeedBackup.BackupAsync(database, path!, compression, cancellationToken);
        await output.WriteLineAsync($"Backup of '{database.DatabaseName}' written in {clock.Elapsed.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture)} min.");
        return 0;
    }

    private static async Task<int> RestoreAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? path = arguments.String("--from");
        string? dataDirectory = arguments.String("--data-dir");
        if (Unused(arguments, error) || path is null && Fail(error, "--from is required."))
        {
            return 2;
        }

        var clock = Stopwatch.StartNew();
        await SeedBackup.RestoreAsync(database, path!, dataDirectory, cancellationToken);
        await output.WriteLineAsync(
            $"Restored '{database.DatabaseName}' in {clock.Elapsed.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture)} min; " +
            "the seeded sessions have probably expired: run 'yanki-seed sessions'.");
        return 0;
    }

    private static async Task<int> AuditAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> ledgerPaths = arguments.All("--ledger");
        string? reportPath = arguments.String("--report");
        double? deadline = arguments.String("--deadline-seconds") is null ? null : arguments.Double("--deadline-seconds", 10);
        var options = new AuditOptions(
            TimeSpan.FromSeconds(arguments.Double("--margin-seconds", 2)),
            deadline is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
            arguments.All("--kill").Select(text => SeedArguments.ParseUtc("--kill", text)).ToList(),
            arguments.Utc("--window-from"),
            arguments.Utc("--window-to"),
            arguments.All("--rehome").Select(text => SeedArguments.ParseUtc("--rehome", text)).ToList());
        if (Unused(arguments, error) || ledgerPaths.Count == 0 && Fail(error, "--ledger is required."))
        {
            return 2;
        }

        await database.RequireMarkedAsync(cancellationToken);
        Ledger ledger = await LedgerAudit.ReadAllAsync(ledgerPaths, cancellationToken);
        AuditResult result = await LedgerAudit.RunAsync(database, ledger, options, cancellationToken);
        await using (Stream destination = reportPath is null ? Console.OpenStandardOutput() : File.Create(reportPath))
        {
            LedgerAudit.Write(result, ledger, options, destination);
        }

        await output.WriteLineAsync();
        await output.WriteLineAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"audit: {result.Expected} expected deliveries, {result.Missing} missing, {result.IdMismatches} id mismatches, " +
            $"{result.Phantoms} phantoms, {result.DeadlineViolations} late -> {(result.Passed ? "PASSED" : "FAILED")}"));
        return result.Passed ? 0 : 1;
    }

    private static async Task WriteReportAsync(SeedDatabase database, SeedState state, SeedPlan plan, string? path, TextWriter output, CancellationToken cancellationToken)
    {
        if (path is null)
        {
            await using Stream stdout = Console.OpenStandardOutput();
            await SeedReport.WriteAsync(database, state, plan, stdout, cancellationToken);
            await output.WriteLineAsync();
            return;
        }

        await using (FileStream file = File.Create(path))
        {
            await SeedReport.WriteAsync(database, state, plan, file, cancellationToken);
        }

        await output.WriteLineAsync($"Report written to {Path.GetFileName(path)}.");
    }

    private static SessionTiming Timing(SeedArguments arguments) => new(
        TimeSpan.FromHours(arguments.Double("--session-hours", 48)),
        TimeSpan.FromDays(arguments.Double("--server-absolute-days", 90)));

    private static bool Usable(SessionTiming timing) =>
        timing.Lifetime > TimeSpan.Zero && timing.Lifetime < timing.ServerAbsoluteLifetime;

    private static bool Unused(SeedArguments arguments, TextWriter error)
    {
        arguments.String("--connection");
        List<string> unused = [.. arguments.Unused()];
        if (unused.Count == 0)
        {
            return false;
        }

        error.WriteLine($"Unknown option(s) for '{arguments.Command}': {string.Join(", ", unused)}.");
        return true;
    }

    private static bool Fail(TextWriter error, string message)
    {
        error.WriteLine(message);
        return true;
    }
}
