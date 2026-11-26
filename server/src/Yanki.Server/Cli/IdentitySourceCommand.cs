using System.CommandLine;
using Yanki.Identity.Admin;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki identity-source add --file &lt;path|-&gt;</c> — creates the first identity source of a new
/// installation, before any org_admin exists to use the admin API (docs/operations.md section 11).
/// The document is the body of <c>POST /api/v1/admin/identity-sources</c> and goes through the same
/// code as that endpoint. Only an elevated local administrator may run it; the document is never
/// printed, a secret in it is stored protected and never echoed.
/// </summary>
internal static class IdentitySourceCommand
{
    /// <summary>Largest document read; an identity source request is a few hundred bytes.</summary>
    internal const int MaxDocumentChars = 64 * 1024;

    /// <summary>Builds the <c>identity-source</c> command with its <c>add</c> subcommand.</summary>
    /// <param name="arguments">Maps a parse result to the host arguments, shared with the other commands.</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var file = new Option<string>("--file", "-f")
        {
            Description = "JSON document of the source, as POST /api/v1/admin/identity-sources accepts it; '-' reads standard input.",
            HelpName = "path",
            Required = true,
        };
        var add = new Command(
            "add",
            "Add an identity source (the first one on a new installation). Requires an elevated local administrator.")
        {
            file,
        };
        add.SetAction((parseResult, token) => RunAsync(
            arguments(parseResult), parseResult.GetValue(file)!, AdminCommand.IsElevatedLocalAdministrator, Console.In, token));

        var command = new Command("identity-source", "Identity sources from the command line, for the first installation.");
        command.Subcommands.Add(add);
        return command;
    }

    /// <summary>Reads the document and adds the source.</summary>
    /// <param name="arguments">Host arguments (configuration, data directory).</param>
    /// <param name="file">Path of the document, or <c>-</c> for <paramref name="standardInput"/>.</param>
    /// <param name="isLocalAdministrator">The privilege check; tests substitute it.</param>
    /// <param name="standardInput">Standard input; tests substitute it.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns><see cref="ExitCode.Success"/> when the source was created.</returns>
    internal static async Task<int> RunAsync(
        HostStartupArguments arguments,
        string file,
        Func<bool> isLocalAdministrator,
        TextReader standardInput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(standardInput);

        if (!isLocalAdministrator())
        {
            await Console.Error.WriteLineAsync(
                "yanki identity-source must be run by a local administrator from an elevated prompt.");
            return ExitCode.Failure;
        }

        if (string.IsNullOrWhiteSpace(file))
        {
            await Console.Error.WriteLineAsync("--file is required: a path, or '-' for standard input.");
            return ExitCode.Failure;
        }

        string? document = await ReadDocumentAsync(file, standardInput, cancellationToken);
        if (document is null)
        {
            return ExitCode.Failure;
        }

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();

        IdentitySourceAddResult result = await scope.ServiceProvider.GetRequiredService<IdentitySourceBootstrap>()
            .AddAsync(document, AdminCommand.OperatorSid(), cancellationToken);

        if (result.Outcome != IdentitySourceAddOutcome.Created)
        {
            await Console.Error.WriteLineAsync(result.Outcome == IdentitySourceAddOutcome.Conflict
                ? "The identity source was not added:"
                : "The identity source was not added; the document is invalid:");
            foreach (string error in result.Errors)
            {
                await Console.Error.WriteLineAsync("  - " + error);
            }

            return ExitCode.Failure;
        }

        Console.WriteLine($"Identity source {result.SourceId:D} added (audited).");
        Console.WriteLine(
            "Its users can sign in now; a running node also starts the first directory sync of the source within its scheduler interval (one minute by default), no restart needed.");
        return ExitCode.Success;
    }

    private static async Task<string?> ReadDocumentAsync(string file, TextReader standardInput, CancellationToken cancellationToken)
    {
        string document;
        try
        {
            if (file == "-")
            {
                document = await standardInput.ReadToEndAsync(cancellationToken);
            }
            else
            {
                if (new FileInfo(file) is { Exists: true, Length: > MaxDocumentChars * 4L })
                {
                    await Console.Error.WriteLineAsync($"The file is larger than an identity source document can be ({MaxDocumentChars} characters).");
                    return null;
                }

                document = await File.ReadAllTextAsync(file, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await Console.Error.WriteLineAsync($"Cannot read the document: {ex.GetType().Name}.");
            return null;
        }

        if (document.Length > MaxDocumentChars)
        {
            await Console.Error.WriteLineAsync($"The document is larger than an identity source document can be ({MaxDocumentChars} characters).");
            return null;
        }

        if (string.IsNullOrWhiteSpace(document))
        {
            await Console.Error.WriteLineAsync("The document is empty.");
            return null;
        }

        return document;
    }
}
