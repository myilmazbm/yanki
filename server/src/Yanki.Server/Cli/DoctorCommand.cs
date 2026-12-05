using Yanki.Core.Diagnostics;
using Yanki.Files.Scanning;
using Yanki.Server.Diagnostics;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki doctor</c> — runs every registered <see cref="IDoctorCheck"/> in parallel and prints a
/// table. Meant to be the first thing an operator runs on a new node.
/// </summary>
internal static class DoctorCommand
{
    /// <summary>The option that makes the scanner proof before the checks (m4-files-scan).</summary>
    public const string ProveScannerOption = "--prove-scanner";

    /// <summary>Runs the checks and prints the report.</summary>
    /// <param name="arguments">Parsed command line values.</param>
    /// <param name="proveScanner">Make this node's scanner proof first (<see cref="ScannerProofAction"/>).</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns><see cref="ExitCode.Failure"/> when any check reported an error or the proof was not made.</returns>
    public static async Task<int> RunAsync(HostStartupArguments arguments, bool proveScanner, CancellationToken cancellationToken)
    {
        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);

        await using var app = builder.Build();

        bool proofFailed = false;
        if (proveScanner)
        {
            ScannerProofAction? action = app.Services.GetService<ScannerProofAction>();
            ProofAttempt attempt = action is null
                ? new ProofAttempt(false, false, "The file scanning module is not registered in this build.")
                : await action.RunAsync(cancellationToken);
            Console.WriteLine($"scanner proof: {attempt.Message}");
            Console.WriteLine();
            proofFailed = !attempt.Detected;
        }

        var outcomes = await DoctorRunner.RunAsync(
            app.Services.GetServices<IDoctorCheck>(),
            app.Services.GetRequiredService<TimeProvider>(),
            cancellationToken);

        Console.Write(DoctorRunner.Render(outcomes));

        var errors = outcomes.Count(outcome => outcome.Result.Severity == DoctorSeverity.Error);
        var warnings = outcomes.Count(outcome => outcome.Result.Severity == DoctorSeverity.Warning);
        Console.WriteLine();
        Console.WriteLine($"{outcomes.Count} check(s): {errors} error(s), {warnings} warning(s).");

        return errors > 0 || proofFailed ? ExitCode.Failure : ExitCode.Success;
    }
}
