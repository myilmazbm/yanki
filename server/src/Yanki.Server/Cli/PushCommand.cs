using System.Buffers.Text;
using System.CommandLine;
using System.Globalization;
using Yanki.Push.Keys;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki push key generate [--replace]</c> (M5, T15 c; m5-push-core owns this file): makes the server's web push (VAPID)
/// key pair and stores it in the cluster's key ring, where every inner node reads it. A new key invalidates every web push
/// subscription: replacing an existing key needs <c>--replace</c>, and then every subscription is removed and the browsers
/// subscribe again with the new key. Prints the public key only. Run by an elevated local administrator, on a node whose
/// account can write the key ring (as for the identity sources' secrets).
/// </summary>
internal static class PushCommand
{
    /// <summary>The confirming switch.</summary>
    public const string ReplaceOption = "--replace";

    /// <summary>Builds the <c>push</c> command with <c>key generate</c>.</summary>
    /// <param name="arguments">Maps a parse result to the host arguments, shared with the other commands.</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var replace = new Option<bool>(ReplaceOption)
        {
            Description = "Confirms replacing an existing key: every web push subscription is removed and the browsers subscribe again.",
        };
        var generate = new Command("generate", "Make the web push key pair and store it in the key ring (prints the public key).")
        {
            replace,
        };
        generate.SetAction((parseResult, token) => GenerateAsync(
            arguments(parseResult), parseResult.GetValue(replace), AdminCommand.IsElevatedLocalAdministrator, Console.Out, Console.Error, token));

        var key = new Command("key", "The server's web push (VAPID) key.");
        key.Subcommands.Add(generate);

        var push = new Command("push", "Web push utilities (M5; push is off until Yanki:Push:Enabled is true).");
        push.Subcommands.Add(key);
        return push;
    }

    /// <summary><c>yanki push key generate</c>.</summary>
    internal static async Task<int> GenerateAsync(
        HostStartupArguments arguments,
        bool replace,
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
            await error.WriteLineAsync("yanki push key generate must be run by a local administrator from an elevated prompt.");
            return ExitCode.Failure;
        }

        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        (WebPushKeyResult result, byte[]? publicKey, int removed) = await app.Services
            .GetRequiredService<WebPushKeyAdministration>()
            .GenerateAsync(replace, cancellationToken);

        switch (result)
        {
            case WebPushKeyResult.ConfirmationRequired:
                await error.WriteLineAsync(
                    "A web push key exists. Replacing it invalidates every web push subscription: they are removed, and every "
                    + "browser subscribes again when it next connects. Run again with " + ReplaceOption + " to replace it.");
                return ExitCode.Failure;
            case WebPushKeyResult.Replaced:
                await output.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"The web push key was replaced; {removed} subscriptions were removed. Every node uses the new key within a minute."));
                break;
            default:
                await output.WriteLineAsync("The web push key was made. Every node uses it within a minute.");
                break;
        }

        await output.WriteLineAsync("Public key: " + Base64Url.EncodeToString(publicKey!));
        return ExitCode.Success;
    }
}
