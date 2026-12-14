using System.CommandLine;
using System.Text;
using Microsoft.Extensions.Options;
using Yanki.Core.Calls;
using Yanki.Core.Configuration;
using Yanki.Core.Media;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki media-node set-key &lt;node&gt; --key-name &lt;name&gt; [--secret-file &lt;path|-&gt;]</c> — puts a media
/// node's LiveKit API key pair into the cluster's protected store (<see cref="IMediaNodeKeyStore"/>; docs/operations.md
/// "Anahtarlar ve değişimi"). The key's name is not secret and is an argument; the secret never is: it is read from a
/// file or from standard input (by default), and when standard input is a console it is typed without being shown.
/// Nothing echoes the secret or the key's name back. Only an elevated local administrator may run it.
/// </summary>
internal static class MediaNodeCommand
{
    /// <summary>The shortest secret taken (LiveKit's own rule for an API secret).</summary>
    internal const int MinSecretLength = 32;

    /// <summary>The longest secret taken.</summary>
    internal const int MaxSecretLength = 512;

    /// <summary>The longest key name taken.</summary>
    internal const int MaxKeyNameLength = 128;

    /// <summary>Builds the <c>media-node</c> command with its <c>set-key</c> subcommand.</summary>
    /// <param name="arguments">Maps a parse result to the host arguments, shared with the other commands.</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var node = new Argument<string>("node") { Description = "The media node's name, as configured under Yanki:Media:Nodes." };
        var keyName = new Option<string>("--key-name")
        {
            Description = "The API key's name, as written in the node's livekit.yaml 'keys' (and its 'webhook.api_key').",
            HelpName = "name",
            Required = true,
        };
        var secretFile = new Option<string>("--secret-file")
        {
            Description = "A file holding the API secret (one line); '-' (the default) reads standard input, typed without echo at a console.",
            HelpName = "path",
            DefaultValueFactory = _ => "-",
        };
        var setKey = new Command(
            "set-key",
            "Store a media node's LiveKit API key pair in the cluster's protected store. Requires an elevated local administrator.")
        {
            node,
            keyName,
            secretFile,
        };
        setKey.SetAction((parseResult, token) => RunAsync(
            arguments(parseResult),
            parseResult.GetValue(node)!,
            parseResult.GetValue(keyName)!,
            parseResult.GetValue(secretFile) ?? "-",
            AdminCommand.IsElevatedLocalAdministrator,
            ReadConsoleSecret,
            Console.OpenStandardInput,
            Console.Out,
            Console.Error,
            token));

        var command = new Command("media-node", "Media nodes (LiveKit) from the command line.");
        command.Subcommands.Add(setKey);
        return command;
    }

    /// <summary>Reads the secret and stores the pair.</summary>
    /// <param name="arguments">Host arguments (configuration, data directory).</param>
    /// <param name="node">The node's configured name.</param>
    /// <param name="keyName">The API key's name.</param>
    /// <param name="secretFile">A path, or <c>-</c> for standard input.</param>
    /// <param name="isLocalAdministrator">The privilege check; tests substitute it.</param>
    /// <param name="readConsoleSecret">Reads a line from an interactive console without echo, or returns null when standard input is redirected; tests substitute it.</param>
    /// <param name="openStandardInput">Opens the raw bytes of standard input (read as UTF-8); tests substitute it.</param>
    /// <param name="output">Standard output.</param>
    /// <param name="error">Standard error.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns><see cref="ExitCode.Success"/> when the pair is stored.</returns>
    internal static async Task<int> RunAsync(
        HostStartupArguments arguments,
        string node,
        string keyName,
        string secretFile,
        Func<bool> isLocalAdministrator,
        Func<string?> readConsoleSecret,
        Func<Stream> openStandardInput,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(isLocalAdministrator);
        ArgumentNullException.ThrowIfNull(readConsoleSecret);
        ArgumentNullException.ThrowIfNull(openStandardInput);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!isLocalAdministrator())
        {
            await error.WriteLineAsync("yanki media-node must be run by a local administrator from an elevated prompt.");
            return ExitCode.Failure;
        }

        if (!CallContract.IsMediaNodeName(node))
        {
            await error.WriteLineAsync($"The node name must be 1 to {CallContract.MaxMediaNodeNameLength} characters of a-z, 0-9 and '-'.");
            return ExitCode.Failure;
        }

        if (string.IsNullOrEmpty(keyName) || keyName.Length > MaxKeyNameLength || keyName.Any(static c => c is < '!' or > '~'))
        {
            await error.WriteLineAsync($"--key-name must be 1 to {MaxKeyNameLength} printable ASCII characters without spaces.");
            return ExitCode.Failure;
        }

        string? secret = await ReadSecretAsync(secretFile, readConsoleSecret, openStandardInput, output, error, cancellationToken);
        if (secret is null)
        {
            return ExitCode.Failure;
        }

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        MediaOptions media = app.Services.GetRequiredService<IOptions<MediaOptions>>().Value;
        if (!(media.Nodes ?? []).Any(n => n is not null && n.Name == node))
        {
            await error.WriteLineAsync($"No media node named '{node}' is configured under Yanki:Media:Nodes on this machine; add it first.");
            return ExitCode.Failure;
        }

        await app.Services.GetRequiredService<IMediaNodeKeyStore>()
            .SetAsync(node, new MediaNodeKey(keyName, secret), cancellationToken);
        await output.WriteLineAsync(
            $"The key of media node '{node}' is stored. Every api node uses it within a minute; run 'yanki doctor' to check the node accepts it.");
        return ExitCode.Success;
    }

    private static async Task<string?> ReadSecretAsync(
        string secretFile,
        Func<string?> readConsoleSecret,
        Func<Stream> openStandardInput,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        string? text;
        try
        {
            if (secretFile == "-")
            {
                await output.WriteAsync("API secret: ");
                text = readConsoleSecret();
                await output.WriteLineAsync();
                if (text is null)
                {
                    using var reader = new StreamReader(
                        openStandardInput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: true);
                    char[] buffer = new char[MaxSecretLength + 3];
                    int read = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
                    text = new string(buffer, 0, read);
                }
            }
            else
            {
                if (new FileInfo(secretFile) is { Exists: true, Length: > (MaxSecretLength + 3) * 4L })
                {
                    await error.WriteLineAsync("The secret file is longer than a secret can be.");
                    return null;
                }

                text = await File.ReadAllTextAsync(secretFile, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            await error.WriteLineAsync($"Cannot read the secret: {ex.GetType().Name}.");
            return null;
        }

        string secret = text.Trim();
        if (secret.Contains('\n', StringComparison.Ordinal) || secret.Length < MinSecretLength || secret.Length > MaxSecretLength ||
            secret.Any(static c => c is < '!' or > '~'))
        {
            await error.WriteLineAsync(
                $"The secret must be one line of {MinSecretLength} to {MaxSecretLength} printable ASCII characters without spaces (LiveKit's rule).");
            return null;
        }

        return secret;
    }

    /// <summary>Reads one line typed at an interactive console without showing it; null when standard input is redirected.</summary>
    private static string? ReadConsoleSecret()
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }

        var typed = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                return typed.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (typed.Length > 0)
                {
                    typed.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar) && typed.Length <= MaxSecretLength)
            {
                typed.Append(key.KeyChar);
            }
        }
    }
}
