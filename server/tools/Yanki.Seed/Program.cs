using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Yanki.Seed;

[assembly: InternalsVisibleTo("Yanki.LoadTools.Tests")]

if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
{
    await Console.Out.WriteLineAsync(SeedArguments.Usage);
    return 0;
}

SeedArguments? arguments = SeedArguments.Parse(args, Console.Error);
if (arguments is null)
{
    await Console.Error.WriteLineAsync(SeedArguments.Usage);
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

try
{
    return await SeedProgram.RunAsync(arguments, Console.Out, Console.Error, cancellation.Token);
}
catch (SeedRefusedException ex)
{
    await Console.Error.WriteLineAsync("Refused: " + ex.Message);
    return 3;
}
catch (FormatException ex)
{
    await Console.Error.WriteLineAsync(ex.Message);
    return 2;
}
catch (OperationCanceledException)
{
    await Console.Error.WriteLineAsync("Interrupted; 'run' resumes where it stopped.");
    return 130;
}
catch (SqlException ex)
{
    // SQL error texts name objects of the database, never the connection string.
    await Console.Error.WriteLineAsync($"SQL error {ex.Number.ToString(CultureInfo.InvariantCulture)}: {ex.Message}");
    return 4;
}
