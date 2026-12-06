namespace Yanki.TestNode;

/// <summary>
/// <c>yanki-testnode</c>: runs <c>yanki.exe</c>'s own entry point with the same arguments (<c>serve</c> and its options),
/// after one hook is installed: when the product builds its host, the antimalware scanner and the scanner proof's sample
/// are replaced by fakes (<see cref="FakeScanning"/>). Everything else is the product's composition root unchanged: the
/// modules, the configuration, Kestrel, the web application and its security headers.
/// </summary>
internal static class Program
{
    /// <summary>Process entry point.</summary>
    /// <param name="args">The arguments of <c>yanki.exe</c>.</param>
    /// <returns>The product's exit code.</returns>
    public static async Task<int> Main(string[] args)
    {
        using var hook = HostBuildingHook.Install(FakeScanning.Register);
        return await Server.Program.Main(args).ConfigureAwait(false);
    }
}
