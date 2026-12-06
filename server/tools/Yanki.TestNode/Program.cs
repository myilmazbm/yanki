namespace Yanki.TestNode;

/// <summary>
/// <c>yanki-testnode</c>: runs <c>yanki.exe</c>'s own entry point with the same arguments (<c>serve</c> and its options),
/// after one hook is installed: when the product builds its host, the antimalware scanner and the scanner proof's sample
/// are replaced (<see cref="FakeScanning"/> by default, <see cref="MeasureScanning"/> with
/// <c>--testnode-scanner amsi-measure</c>), and the host refuses to start when it would listen beyond loopback
/// (<see cref="Server.Hosting.LoopbackGuardService"/>: the test node runs on development machines only, where Windows
/// Firewall asks about every new program path that does). Everything else is the product's composition root unchanged:
/// the modules, the configuration, Kestrel, the web application and its security headers.
/// </summary>
/// <remarks>
/// Its own options come first and are taken off before the product parses the rest: <c>--testnode-scanner
/// fake|amsi-measure</c> (fake: the marker scanner, which reads every byte of the buffer and calls nothing harmful but the
/// marker) and <c>--testnode-files-dump &lt;file&gt;</c> (the files module's instruments, written after the node stopped;
/// <see cref="FilesInstrumentDump"/>).
/// </remarks>
internal static class Program
{
    /// <summary>Process entry point.</summary>
    /// <param name="args">The test node's own options, then the arguments of <c>yanki.exe</c>.</param>
    /// <returns>The product's exit code; 2 when the test node's own options are wrong.</returns>
    public static async Task<int> Main(string[] args)
    {
        string scanner = "fake";
        string? filesDump = null;
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--testnode-scanner" when i + 1 < args.Length:
                    scanner = args[++i];
                    break;
                case "--testnode-files-dump" when i + 1 < args.Length:
                    filesDump = args[++i];
                    break;
                default:
                    rest.Add(args[i]);
                    break;
            }
        }

        if (scanner is not ("fake" or "amsi-measure"))
        {
            await Console.Error.WriteLineAsync("--testnode-scanner must be fake or amsi-measure.");
            return 2;
        }

        using FilesInstrumentDump? files = filesDump is null ? null : new FilesInstrumentDump();
        int code;
        using (HostBuildingHook.Install(services =>
        {
            Server.Hosting.LoopbackGuardService.AddFirst(services, static _ => true);
            files?.Share.Register(services);
            if (scanner == "amsi-measure")
            {
                MeasureScanning.Register(services);
            }
            else
            {
                FakeScanning.Register(services);
            }
        }))
        {
            code = await Server.Program.Main([.. rest]).ConfigureAwait(false);
        }

        files?.Write(filesDump!);
        return code;
    }
}
