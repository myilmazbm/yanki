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
/// The test node's own options are taken off wherever they stand before the product parses the rest:
/// <c>--testnode-scanner fake|amsi-measure</c> (fake: the marker scanner, which reads every byte of the buffer and calls
/// nothing harmful but the marker), <c>--testnode-files-dump &lt;file&gt;</c> (the files module's instruments, written
/// after the node stopped; <see cref="FilesInstrumentDump"/>) and <c>--scan-hold-file &lt;path&gt;</c>, the file whose
/// presence holds the fake scanner's verdicts (<see cref="FakeScanning"/>; the web flows use it to see a file "scanning"
/// before its verdict). The hold belongs to the fake scanner only: with <c>amsi-measure</c> it is refused, so a
/// measurement can never be held and a hold can never silently replace the measurement scanner. M5 (m5-push-finish):
/// <c>--testnode-push off|measure</c> with <c>--testnode-push-dump &lt;file&gt;</c> and, for <c>measure</c>,
/// <c>--testnode-push-subscriber &lt;file&gt;</c> (<see cref="PushMeasurement"/>: push's load measurement, an in-memory key
/// and a transport that drops every request inside the process). M5 (m5-e2e-rig): <c>--testnode-media-set-key</c> runs
/// the product's <c>media-node set-key</c> handler without the privilege check instead of a node
/// (<see cref="MediaKeyCommand"/>). M5 (m5-measure-load): <c>--testnode-mesh-dump &lt;file&gt;</c>, the mesh link's frames,
/// bytes and peer queue depth as the node's own writer sees them (<see cref="MeshMeasurement"/>). M5 (m5-measure-drill):
/// <c>--testnode-mesh-faults &lt;folder&gt;</c>, the mesh links dropped on purpose while a file named <c>partition</c> exists
/// in the folder (<see cref="MeshFaultSwitch"/>; not with <c>--testnode-mesh-dump</c>).
/// </remarks>
internal static class Program
{
    /// <summary>The test node's own option: the verdict hold's file.</summary>
    internal const string HoldFileOption = "--scan-hold-file";

    /// <summary>Process entry point.</summary>
    /// <param name="args">The test node's own options and the arguments of <c>yanki.exe</c>.</param>
    /// <returns>The product's exit code; 2 when the test node's own options are wrong.</returns>
    public static async Task<int> Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (await MediaKeyCommand.TryRunAsync(args).ConfigureAwait(false) is int keyCode)
        {
            return keyCode;
        }

        string scanner = "fake";
        string? filesDump = null;
        string? holdFile = null;
        string? push = null;
        string? pushDump = null;
        string? pushSubscriber = null;
        string? meshDump = null;
        string? meshFaults = null;
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            if (name is not ("--testnode-scanner" or "--testnode-files-dump" or HoldFileOption or "--testnode-push" or "--testnode-push-dump" or "--testnode-push-subscriber" or "--testnode-mesh-dump" or "--testnode-mesh-faults"))
            {
                rest.Add(name);
                continue;
            }

            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
            {
                await Console.Error.WriteLineAsync($"{name} needs a value.").ConfigureAwait(false);
                return 2;
            }

            string value = args[++i];
            switch (name)
            {
                case "--testnode-scanner":
                    scanner = value;
                    break;
                case "--testnode-files-dump":
                    filesDump = value;
                    break;
                case "--testnode-push":
                    push = value;
                    break;
                case "--testnode-push-dump":
                    pushDump = value;
                    break;
                case "--testnode-push-subscriber":
                    pushSubscriber = value;
                    break;
                case "--testnode-mesh-dump":
                    meshDump = value;
                    break;
                case "--testnode-mesh-faults":
                    meshFaults = value;
                    break;
                default:
                    holdFile = value;
                    break;
            }
        }

        if (scanner is not ("fake" or "amsi-measure"))
        {
            await Console.Error.WriteLineAsync("--testnode-scanner must be fake or amsi-measure.").ConfigureAwait(false);
            return 2;
        }

        if (scanner == "amsi-measure" && holdFile is not null)
        {
            await Console.Error.WriteLineAsync($"{HoldFileOption} holds the fake scanner only; it cannot be used with amsi-measure.").ConfigureAwait(false);
            return 2;
        }

        if (push is not (null or "off" or "measure") || (push is null) != (pushDump is null) || (pushSubscriber is not null && push != "measure"))
        {
            await Console.Error.WriteLineAsync("--testnode-push must be off or measure and comes with --testnode-push-dump; --testnode-push-subscriber needs measure.").ConfigureAwait(false);
            return 2;
        }

        if (meshDump is not null && meshFaults is not null)
        {
            await Console.Error.WriteLineAsync("--testnode-mesh-faults and --testnode-mesh-dump both use the mesh's one fault seam: give one.").ConfigureAwait(false);
            return 2;
        }

        using FilesInstrumentDump? files = filesDump is null ? null : new FilesInstrumentDump();
        using PushMeasurement? pushMeasurement = push is null ? null : new PushMeasurement(push, pushSubscriber);
        MeshMeasurement? mesh = meshDump is null ? null : new MeshMeasurement();
        MeshFaultSwitch? faults = meshFaults is null ? null : new MeshFaultSwitch(meshFaults);
        int code;
        using (HostBuildingHook.Install(services =>
        {
            Server.Hosting.LoopbackGuardService.AddFirst(services, static _ => true);
            files?.Share.Register(services);
            pushMeasurement?.Register(services);
            mesh?.Register(services);
            faults?.Register(services);
            if (scanner == "amsi-measure")
            {
                MeasureScanning.Register(services);
            }
            else
            {
                FakeScanning.Register(services, holdFile);
            }
        }))
        {
            code = await Server.Program.Main([.. rest]).ConfigureAwait(false);
        }

        files?.Write(filesDump!);
        pushMeasurement?.Write(pushDump!);
        mesh?.Write(meshDump!);
        return code;
    }
}
