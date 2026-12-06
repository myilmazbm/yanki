namespace Yanki.WsLoad;

/// <summary>Runs, judges, writes the report and the ledger; returns the exit code.</summary>
internal static class WsLoadProgram
{
    public static async Task<int> RunAsync(LoadOptions options, byte[] secret, TextWriter output, CancellationToken cancellationToken)
    {
        // Collections, thread pool and the pause detector of this process, for the report (lead decision 2 of 2026-11-30).
        using var runtime = new Yanki.Core.Diagnostics.RuntimeMonitor();
        var runner = new LoadRunner(options, output);
        runner.Metrics.Runtime = runtime;
        RunSummary summary;
        try
        {
            summary = await runner.RunAsync(secret, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await output.WriteLineAsync("Interrupted.");
            return 130;
        }
        catch (RunRefusedException refused)
        {
            await output.WriteLineAsync(refused.Message);
            return 4;
        }

        Verdict verdict = LoadReport.Evaluate(summary, options);
        if (options.ReportPath is { } reportPath)
        {
            await using FileStream file = File.Create(reportPath);
            LoadReport.Write(summary, options, verdict, file);
        }

        if (options.LedgerPath is { } ledgerPath)
        {
            await using FileStream file = File.Create(ledgerPath);
            LedgerFile.Write(runner.Metrics, runner.Clients, file);
        }

        if (options.EventsPath is { } eventsPath && runner.Context is { } context)
        {
            await using FileStream file = File.Create(eventsPath);
            RunEvents.WriteEvents(options, runner.Metrics, context, runner.Clients, file);
        }

        LoadReport.WriteConsole(summary, verdict, options.Thresholds, output);
        return verdict.ExitCode;
    }
}
