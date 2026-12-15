using Yanki.Server.Cli;
using Yanki.Server.Hosting;

namespace Yanki.TestNode;

/// <summary>
/// <c>yanki-testnode --testnode-media-set-key &lt;node&gt; --key-name &lt;name&gt; [yanki.exe's options]</c> (m5-e2e-rig):
/// stores a media node's LiveKit key pair through the product's own <c>yanki media-node set-key</c> handler
/// (<see cref="MediaNodeCommand.RunAsync"/>), the secret read from standard input, with only the privilege check
/// substituted, as the product's own tests do. The web flows' media rig runs on development machines whose shell is not
/// elevated, where the product's command refuses by design; the node it configures is <c>yanki.exe</c> itself.
/// </summary>
internal static class MediaKeyCommand
{
    /// <summary>The test node's option that selects this command.</summary>
    internal const string Option = "--testnode-media-set-key";

    /// <summary>Runs the command when <paramref name="args"/> selects it; otherwise returns null.</summary>
    /// <param name="args">The test node's whole command line.</param>
    /// <returns>The product command's exit code, 2 for a wrong command line, or null when not selected.</returns>
    public static async Task<int?> TryRunAsync(string[] args)
    {
        int at = Array.IndexOf(args, Option);
        if (at < 0)
        {
            return null;
        }

        string? node = null;
        string? keyName = null;
        string? dataDirectory = null;
        string? roles = null;
        var settings = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            if (name is not (Option or "--key-name" or "--data-dir" or "--role" or "--set"))
            {
                // Host settings (--environment) are picked out below; nothing else is taken.
                continue;
            }

            if (i + 1 >= args.Length)
            {
                await Console.Error.WriteLineAsync($"{name} needs a value.").ConfigureAwait(false);
                return 2;
            }

            string value = args[++i];
            switch (name)
            {
                case Option:
                    node = value;
                    break;
                case "--key-name":
                    keyName = value;
                    break;
                case "--data-dir":
                    dataDirectory = value;
                    break;
                case "--role":
                    roles = value;
                    break;
                default:
                    settings.Add(value);
                    break;
            }
        }

        if (node is null || keyName is null)
        {
            await Console.Error.WriteLineAsync($"{Option} <node> needs --key-name <name>.").ConfigureAwait(false);
            return 2;
        }

        var arguments = new HostStartupArguments(null, roles, [], settings, HostStartupArguments.ExtractHostSettings(args))
        {
            DataDirectory = dataDirectory,
        };
        return await MediaNodeCommand.RunAsync(
            arguments,
            node,
            keyName,
            "-",
            static () => true,
            static () => null,
            Console.OpenStandardInput,
            Console.Out,
            Console.Error,
            CancellationToken.None).ConfigureAwait(false);
    }
}
