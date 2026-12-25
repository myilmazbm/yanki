using System.CommandLine;
using Microsoft.Data.SqlClient;
using Yanki.Core.Data;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki lineage renew</c>: tells every client that the database went back (<c>lineage</c> of <c>/sync</c>), for a
/// return the nodes cannot notice themselves: files or a disk snapshot put back without RESTORE, a database in an
/// availability group, an account that cannot read SQL Server's recovery fork. <c>yanki doctor</c> (<c>sql</c>) says
/// whether it is needed. Run by an elevated local administrator whose account can write the database.
/// </summary>
internal static class LineageCommand
{
    /// <summary>Builds the <c>lineage</c> command with <c>renew</c>.</summary>
    /// <param name="arguments">Maps a parse result to the host arguments, shared with the other commands.</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var renew = new Command(
            "renew",
            "After a restore the nodes cannot notice (see 'yanki doctor', sql): every client drops its stored conversations and loads them again.");
        renew.SetAction((parseResult, token) => RenewAsync(
            arguments(parseResult), AdminCommand.IsElevatedLocalAdministrator, Console.Out, Console.Error, token));

        var lineage = new Command("lineage", "The line of history the clients follow (restore of the database).");
        lineage.Subcommands.Add(renew);
        return lineage;
    }

    /// <summary><c>yanki lineage renew</c>.</summary>
    internal static async Task<int> RenewAsync(
        HostStartupArguments arguments,
        Func<bool> isLocalAdministrator,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isLocalAdministrator);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!isLocalAdministrator())
        {
            await error.WriteLineAsync("yanki lineage renew must be run by a local administrator from an elevated prompt.");
            return ExitCode.Failure;
        }

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        try
        {
            await app.Services.GetRequiredService<IHistoryLineageStore>().RenewAsync(cancellationToken);
        }
        catch (SqlException ex)
        {
            await error.WriteLineAsync($"yanki lineage renew: the database refused (SQL error {ex.Number}); nothing changed. Run 'yanki doctor'.");
            return ExitCode.Failure;
        }

        await output.WriteLineAsync(
            "Done. Every client drops its stored conversations and loads them again at its next /sync; unsent messages are kept and sent. "
            + "A running node serves the new value within 30 seconds.");
        return ExitCode.Success;
    }
}
