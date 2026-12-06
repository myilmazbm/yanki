namespace Yanki.TestNode;

/// <summary>
/// <c>yanki-testnode</c>: runs <c>yanki.exe</c>'s own entry point with the same arguments (<c>serve</c> and its options),
/// after one hook is installed: when the product builds its host, the antimalware scanner and the scanner proof's sample
/// are replaced by fakes (<see cref="FakeScanning"/>), and the host refuses to start when it would listen beyond loopback
/// (<see cref="Server.Hosting.LoopbackGuardService"/>: the test node runs on development machines only, where Windows
/// Firewall asks about every new program path that does). Everything else is the product's composition root unchanged:
/// the modules, the configuration, Kestrel, the web application and its security headers.
/// </summary>
/// <remarks>
/// One argument is the test node's own and is taken off before the product sees the command line:
/// <c>--scan-hold-file &lt;path&gt;</c>, the file whose presence holds the fake scanner's verdicts
/// (<see cref="FakeScanning"/>; the web flows use it to see a file "scanning" before its verdict).
/// </remarks>
internal static class Program
{
    /// <summary>Process entry point.</summary>
    /// <param name="args">The arguments of <c>yanki.exe</c>.</param>
    /// <returns>The product's exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? holdFile = TakeOption(ref args, HoldFileOption);
        using var hook = HostBuildingHook.Install(services =>
        {
            Server.Hosting.LoopbackGuardService.AddFirst(services, static _ => true);
            FakeScanning.Register(services, holdFile);
        });
        return await Server.Program.Main(args).ConfigureAwait(false);
    }

    /// <summary>The test node's own option: the verdict hold's file.</summary>
    internal const string HoldFileOption = "--scan-hold-file";

    /// <summary>Removes <paramref name="name"/> and its value from <paramref name="args"/>; returns the value.</summary>
    private static string? TakeOption(ref string[] args, string name)
    {
        int at = Array.IndexOf(args, name);
        if (at < 0)
        {
            return null;
        }

        if (at + 1 >= args.Length || string.IsNullOrWhiteSpace(args[at + 1]))
        {
            throw new ArgumentException($"{name} needs a file path.", nameof(args));
        }

        string value = args[at + 1];
        args = [.. args[..at], .. args[(at + 2)..]];
        return value;
    }
}
