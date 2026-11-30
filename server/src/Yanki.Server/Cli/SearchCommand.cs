using System.CommandLine;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki search rebuild</c> and <c>yanki search status</c> (T9; m3-search-node owns this file). Registered by
/// <see cref="YankiCommandLine"/> (m3-contracts-seams). Until m3-search-node fills them, both refuse loudly.
/// </summary>
internal static class SearchCommand
{
    /// <summary>Builds the <c>search</c> command and its subcommands.</summary>
    /// <param name="arguments">Turns a parse result into the host's startup arguments (as the other commands get them).</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var rebuild = new Command("rebuild", "Rebuild this node's search index from SQL; the old index serves until the swap.");
        rebuild.SetAction((parseResult, token) => NotImplementedAsync());

        var status = new Command("status", "Print the index state of every search node.");
        status.SetAction((parseResult, token) => NotImplementedAsync());

        var search = new Command("search", "Search index utilities (search role).");
        search.Subcommands.Add(rebuild);
        search.Subcommands.Add(status);
        return search;
    }

    private static async Task<int> NotImplementedAsync()
    {
        await Console.Error.WriteLineAsync("yanki search: not implemented yet.");
        return ExitCode.Failure;
    }
}
