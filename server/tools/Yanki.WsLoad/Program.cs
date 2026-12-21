using System.Runtime.CompilerServices;
using Yanki.Tools.Shared;
using Yanki.WsLoad;

[assembly: InternalsVisibleTo("Yanki.LoadTools.Tests")]

if (args.Length > 0 && args[0] == "search")
{
    byte[]? searchSecret = LoadSessionTokens.ReadSecret();
    if (searchSecret is null)
    {
        await Console.Error.WriteLineAsync($"{LoadSessionTokens.SecretVariable} must hold the seed's run secret.");
        return 2;
    }

    using var searchCancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        searchCancellation.Cancel();
    };
    return await SearchTraffic.RunAsync(args, searchSecret, Console.Out, searchCancellation.Token);
}

if (args.Length > 0 && args[0] == "drill")
{
    byte[]? drillSecret = LoadSessionTokens.ReadSecret();
    if (drillSecret is null)
    {
        await Console.Error.WriteLineAsync($"{LoadSessionTokens.SecretVariable} must hold the seed's run secret.");
        return 2;
    }

    using var drillCancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        drillCancellation.Cancel();
    };
    return await DrillRunner.RunAsync(args, drillSecret, Console.Out, drillCancellation.Token);
}

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h") || args.Contains("-?"))
{
    await Console.Out.WriteLineAsync(LoadOptions.Usage);
    return 0;
}

LoadOptions? options = LoadOptions.Parse(args, Console.Error);
if (options is null)
{
    await Console.Error.WriteLineAsync("Run with --help for the options.");
    return 2;
}

byte[]? secret = LoadSessionTokens.ReadSecret();
if (secret is null)
{
    await Console.Error.WriteLineAsync(
        $"{LoadSessionTokens.SecretVariable} must hold the seed's run secret (at least {LoadSessionTokens.MinimumSecretLength} characters).");
    return 2;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

await Console.Out.WriteLineAsync(
    $"yanki-wsload run {options.RunId}: {options.Users} users, warm-up {options.Warmup.TotalSeconds:F0} s, steady {options.Duration.TotalSeconds:F0} s.");
return await WsLoadProgram.RunAsync(options, secret, Console.Out, cancellation.Token);
