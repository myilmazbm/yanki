using System.CommandLine;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Extensions.Options;
using Yanki.Core.Data;
using Yanki.Data.Updates;
using Yanki.Server.Cli.Updates;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki updates sign | publish | withdraw | list</c> (T5, T6, K3; docs/protocol.md "Güncellemeler (M4; T5, T6)",
/// docs/operations.md "Masaüstü güncellemeleri"). m4-updates-server owns this file.
/// </summary>
/// <remarks>
/// <c>sign</c> runs where the signing key is, never on a node: it builds no host, reads no configuration and opens no
/// database. <c>publish</c>, <c>withdraw</c> and <c>list</c> run on a node (any role) and only talk to SQL: they build the
/// host like <c>yanki search status</c> does, never start it, and bind nothing. Every refusal ends with exit code 1 and one
/// paragraph that says what was found and what to do; nothing is changed by a refused or failed run.
/// </remarks>
internal static class UpdatesCommand
{
    /// <summary>Builds the <c>updates</c> command and its subcommands.</summary>
    /// <param name="arguments">Turns a parse result into the host's startup arguments (as the other commands get them).</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var updates = new Command("updates", "Desktop application updates: sign where the key is, then publish, withdraw or list on a node.");
        updates.Subcommands.Add(CreateSign());
        updates.Subcommands.Add(CreatePublish(arguments));
        updates.Subcommands.Add(CreateWithdraw(arguments));
        updates.Subcommands.Add(CreateList(arguments));
        return updates;
    }

    private static Command CreateSign()
    {
        var thumbprint = new Option<string>("--thumbprint")
        {
            Description = "SHA-1 thumbprint of the certificate whose ECDSA P-256 key signs (in a My store of this machine; the key may sit in a hardware module).",
            HelpName = "hex",
            Required = true,
        };
        var store = new Option<StoreLocation>("--store")
        {
            Description = "Which My store holds the certificate.",
            DefaultValueFactory = _ => StoreLocation.CurrentUser,
        };
        var sequence = new Option<string>("--sequence")
        {
            Description = "The manifest's sequence: greater than every envelope published so far ('yanki updates list' prints the next one).",
            HelpName = "n",
            Required = true,
        };
        var version = new Option<string?>("--version")
        {
            Description = "The version the manifest offers: the new release, or for a withdrawal the published release to fall back to.",
            HelpName = "MAJOR.MINOR.BUILD",
        };
        var package = new Option<string?>("--package")
        {
            Description = "The package (the signed MSI) of --version; its size and SHA-256 are computed here.",
            HelpName = "file",
        };
        var publishedAt = new Option<string?>("--published-at")
        {
            Description = "Only for a withdrawal that falls back to an earlier release: that release's publication time exactly as 'yanki updates list' prints it. A new release takes the time of signing.",
            HelpName = "time",
        };
        var offerNone = new Option<bool>("--offer-none")
        {
            Description = "Sign a withdrawal envelope that offers no version (desktops then stay where they are).",
        };
        var output = new Option<string>("--out")
        {
            Description = "The envelope file to write (it must not exist yet).",
            HelpName = "file",
            Required = true,
        };

        var sign = new Command("sign", "Sign an update manifest with the update key and write the envelope file. Runs where the key is, never on a node.")
        {
            thumbprint, store, sequence, version, package, publishedAt, offerNone, output,
        };
        sign.SetAction((parseResult, token) =>
        {
            var request = new SignRequest(
                parseResult.GetValue(sequence)!,
                parseResult.GetValue(version),
                parseResult.GetValue(package),
                parseResult.GetValue(publishedAt),
                parseResult.GetValue(offerNone),
                parseResult.GetValue(output)!);
            string print = parseResult.GetValue(thumbprint)!;
            StoreLocation location = parseResult.GetValue(store);
            return SignAsync(
                request,
                () => OperatingSystem.IsWindows()
                    ? WindowsCertificateSigningKey.Open(print, location)
                    : throw new UpdateSigningKeyException("yanki updates sign uses a key held by Windows; run it on Windows."),
                TimeProvider.System,
                Console.Out,
                Console.Error,
                token);
        });
        return sign;
    }

    private static Command CreatePublish(Func<ParseResult, HostStartupArguments> arguments)
    {
        var envelope = new Option<string>("--envelope") { Description = "The envelope file 'yanki updates sign' wrote.", HelpName = "file", Required = true };
        var package = new Option<string>("--package") { Description = "The package the envelope was signed for.", HelpName = "file", Required = true };
        var publish = new Command("publish", "Store a new release and its signed envelope; desktops see it at their next check.")
        {
            envelope, package,
        };
        publish.SetAction((parseResult, token) => WithStoreAsync(
            arguments(parseResult),
            (store, node, ct) => PublishAsync(store, node, parseResult.GetValue(envelope)!, parseResult.GetValue(package)!, Console.Out, Console.Error, ct),
            token));
        return publish;
    }

    private static Command CreateWithdraw(Func<ParseResult, HostStartupArguments> arguments)
    {
        var version = new Argument<string>("version") { Description = "The published version to withdraw." };
        var envelope = new Option<string>("--envelope")
        {
            Description = "The withdrawal's envelope file: signed with a higher sequence, offering the release desktops are offered now (when that is not the one withdrawn), an earlier release, or none.",
            HelpName = "file",
            Required = true,
        };
        var withdraw = new Command("withdraw", "Withdraw a release: its package is no longer served, and the signed envelope replaces what is offered.")
        {
            version, envelope,
        };
        withdraw.SetAction((parseResult, token) => WithStoreAsync(
            arguments(parseResult),
            (store, node, ct) => WithdrawAsync(store, node, parseResult.GetValue(version)!, parseResult.GetValue(envelope)!, Console.Out, Console.Error, ct),
            token));
        return withdraw;
    }

    private static Command CreateList(Func<ParseResult, HostStartupArguments> arguments)
    {
        var list = new Command("list", "Show the releases (published, withdrawn) and the envelope desktops are served.");
        list.SetAction((parseResult, token) => WithStoreAsync(
            arguments(parseResult),
            (store, node, ct) => ListAsync(store, node, Console.Out, Console.Error, ct),
            token));
        return list;
    }

    /// <summary>
    /// What <c>publish</c>, <c>withdraw</c> and <c>list</c> take from the node: its <c>Yanki:Updates</c> settings and the
    /// Windows account that runs the command (copied into the audit row's <c>actor_name</c>).
    /// </summary>
    internal sealed record UpdateNode(UpdatesOptions Options, string ActorName);

    /// <summary>What <c>sign</c> was asked for, as typed.</summary>
    internal sealed record SignRequest(
        string Sequence,
        string? Version,
        string? Package,
        string? PublishedAt,
        bool OfferNone,
        string Output);

    /// <summary><c>yanki updates sign</c>.</summary>
    /// <param name="request">The options as typed.</param>
    /// <param name="openKey">Opens the signing key (the Windows key in the product; an in-memory key in tests).</param>
    /// <param name="time">The clock (a new release's <c>publishedAt</c>).</param>
    /// <param name="output">Standard output.</param>
    /// <param name="error">Standard error.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    internal static async Task<int> SignAsync(
        SignRequest request,
        Func<IUpdateSigningKey> openKey,
        TimeProvider time,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(openKey);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!UpdateManifest.TryPositiveInt64(request.Sequence, out long sequence))
        {
            await error.WriteLineAsync("yanki updates sign: --sequence must be a whole number from 1 to 9223372036854775807 without leading zeros. 'yanki updates list' on a node prints the next one.");
            return ExitCode.Failure;
        }

        if (File.Exists(request.Output))
        {
            await error.WriteLineAsync($"yanki updates sign: {request.Output} already exists; nothing was written. Choose a new file name (an envelope is never overwritten).");
            return ExitCode.Failure;
        }

        ReleaseDescription? offer = null;
        if (request.OfferNone)
        {
            if (request.Version is not null || request.Package is not null || request.PublishedAt is not null)
            {
                await error.WriteLineAsync("yanki updates sign: --offer-none signs an envelope that offers nothing; leave out --version, --package and --published-at.");
                return ExitCode.Failure;
            }
        }
        else
        {
            if (request.Version is null || request.Package is null)
            {
                await error.WriteLineAsync("yanki updates sign: give --version and --package (a new release, or the release a withdrawal falls back to), or --offer-none for a withdrawal that offers nothing.");
                return ExitCode.Failure;
            }

            if (!DesktopVersion.TryParse(request.Version, out DesktopVersion version))
            {
                await error.WriteLineAsync("yanki updates sign: --version must be MAJOR.MINOR.BUILD in decimal without leading zeros, at most 255.255.65535 (the MSI's ProductVersion).");
                return ExitCode.Failure;
            }

            DateTime publishedAt;
            if (request.PublishedAt is null)
            {
                DateTime now = time.GetUtcNow().UtcDateTime;
                publishedAt = new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
            }
            else if (!DateTime.TryParseExact(
                request.PublishedAt,
                UpdateManifest.TimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out publishedAt))
            {
                await error.WriteLineAsync("yanki updates sign: --published-at must be copied exactly from 'yanki updates list' (yyyy-MM-ddTHH:mm:ss.fffZ).");
                return ExitCode.Failure;
            }

            (long size, byte[] sha256)? described = await DescribePackageAsync(request.Package, error, "sign", cancellationToken);
            if (described is not { } package)
            {
                return ExitCode.Failure;
            }

            offer = new ReleaseDescription(version, package.size, package.sha256, DateTime.SpecifyKind(publishedAt, DateTimeKind.Utc));
        }

        UpdateEnvelopeFile file;
        try
        {
            using IUpdateSigningKey key = openKey();
            file = UpdateEnvelopeFile.Sign(key, new UpdateManifest(sequence, offer));
        }
        catch (UpdateSigningKeyException ex)
        {
            await error.WriteLineAsync("yanki updates sign: " + ex.Message);
            return ExitCode.Failure;
        }
        catch (CryptographicException ex)
        {
            await error.WriteLineAsync($"yanki updates sign: the key could not sign ({ex.Message.Trim()}); nothing was written.");
            return ExitCode.Failure;
        }

        try
        {
            await using var stream = new FileStream(request.Output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(file.ToJson(), cancellationToken);
        }
        catch (IOException ex)
        {
            await error.WriteLineAsync($"yanki updates sign: {request.Output} could not be written ({ex.Message.Trim()}).");
            return ExitCode.Failure;
        }
        catch (UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"yanki updates sign: this account may not write {request.Output}.");
            return ExitCode.Failure;
        }

        await output.WriteLineAsync($"Signed with key {file.KeyId}: sequence {sequence}, {Describe(offer)}.");
        await output.WriteLineAsync($"Wrote {request.Output}. Check that {file.KeyId} is a key the desktop application has built in, then on a node run:");
        await output.WriteLineAsync(offer is null
            ? "  yanki updates withdraw <version> --envelope <this file>"
            : $"  yanki updates publish --envelope <this file> --package <the same package>    (a new release)"
              + Environment.NewLine
              + $"  yanki updates withdraw <version> --envelope <this file>                    (a withdrawal falling back to {offer.Version})");
        return ExitCode.Success;
    }

    /// <summary><c>yanki updates publish</c>.</summary>
    internal static async Task<int> PublishAsync(
        IDesktopUpdateStore store,
        UpdateNode node,
        string envelopePath,
        string packagePath,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (await ReadEnvelopeAsync(envelopePath, error, "publish", cancellationToken) is not { } read)
        {
            return ExitCode.Failure;
        }

        (UpdateEnvelopeFile file, UpdateManifest manifest) = read;
        if (!await TrustedAsync(node, file.KeyId, error, "publish"))
        {
            return ExitCode.Failure;
        }

        if (manifest.Offer is not { } offer)
        {
            await error.WriteLineAsync("yanki updates publish: this envelope offers no version, so it is a withdrawal's. Use 'yanki updates withdraw <version> --envelope <file>'. Nothing was changed.");
            return ExitCode.Failure;
        }

        (long size, byte[] sha256)? described = await DescribePackageAsync(packagePath, error, "publish", cancellationToken);
        if (described is not { } package)
        {
            return ExitCode.Failure;
        }

        if (package.size != offer.Size || !package.sha256.AsSpan().SequenceEqual(offer.Sha256))
        {
            await error.WriteLineAsync(
                $"yanki updates publish: {packagePath} is not the package the envelope was signed for (envelope: {offer.Size} bytes, SHA-256 {Convert.ToHexStringLower(offer.Sha256)}; file: {package.size} bytes, SHA-256 {Convert.ToHexStringLower(package.sha256)}). Nothing was changed. Give the package that was signed, or sign this one with a new sequence.");
            return ExitCode.Failure;
        }

        // Read once more: the bytes stored are the bytes just hashed (the store checks them again inside SQL).
        byte[] bytes = await File.ReadAllBytesAsync(packagePath, cancellationToken);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(offer.Sha256))
        {
            await error.WriteLineAsync($"yanki updates publish: {packagePath} changed while it was read. Nothing was changed; run the command again.");
            return ExitCode.Failure;
        }

        UpdateChange change;
        try
        {
            change = await store.PublishAsync(
                new NewDesktopRelease(offer, bytes),
                new NewUpdateEnvelope(manifest.Sequence, file.KeyId, file.Manifest, file.Signature, offer.Version),
                node.ActorName,
                cancellationToken);
        }
        catch (DataUnavailableException)
        {
            await error.WriteLineAsync("yanki updates publish: SQL Server could not be reached (or another publish held the update lock for 30 s). Nothing was changed; run the command again, or 'yanki doctor'.");
            return ExitCode.Failure;
        }

        string releaseText = $"{offer.Version} ({offer.Size} bytes, SHA-256 {Convert.ToHexStringLower(offer.Sha256)})";
        switch (change.Outcome)
        {
            case UpdateChangeOutcome.Done:
                await output.WriteLineAsync($"Published {releaseText} with sequence {manifest.Sequence}, signed by key {file.KeyId}.");
                await output.WriteLineAsync("Every node serves it now; desktops install it at their next check (at start, then every 6 hours).");
                await WarnIfNotNewestAsync(store, offer.Version, output, cancellationToken);
                return ExitCode.Success;
            case UpdateChangeOutcome.AlreadyDone:
                await output.WriteLineAsync($"This envelope (sequence {manifest.Sequence}, {offer.Version}) was already published by an earlier run; nothing changed.");
                if (change.Release?.WithdrawnAt is { } withdrawnAt)
                {
                    await output.WriteLineAsync($"Note: {offer.Version} was withdrawn at {Time(withdrawnAt)}; its package is not served.");
                }

                if (change.HighestSequence != manifest.Sequence)
                {
                    await output.WriteLineAsync($"Note: desktops are served sequence {change.HighestSequence}, not this envelope; 'yanki updates list' shows what it offers.");
                }

                return ExitCode.Success;
            case UpdateChangeOutcome.SequenceNotGreater:
                await error.WriteLineAsync(
                    $"yanki updates publish: the envelope's sequence {manifest.Sequence} is not greater than the highest stored sequence {change.HighestSequence}. Nothing was changed. Sign again with --sequence {NextSequence(change.HighestSequence)} or higher.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.VersionExists:
                await error.WriteLineAsync(
                    $"yanki updates publish: version {offer.Version} was already published{(change.Release?.WithdrawnAt is { } at ? " and withdrawn at " + Time(at) : string.Empty)}. A version is published once. Nothing was changed. Build the release with a higher version and sign that.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.PackageCorrupted:
                await error.WriteLineAsync("yanki updates publish: SQL Server stored other bytes than were sent (length or SHA-256 differ); the transaction was rolled back and nothing was changed. Run the command again; if it repeats, check the database.");
                return ExitCode.Failure;
            default:
                await error.WriteLineAsync($"yanki updates publish: refused ({change.Outcome}); nothing was changed.");
                return ExitCode.Failure;
        }
    }

    /// <summary><c>yanki updates withdraw</c>.</summary>
    internal static async Task<int> WithdrawAsync(
        IDesktopUpdateStore store,
        UpdateNode node,
        string versionText,
        string envelopePath,
        TextWriter output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!DesktopVersion.TryParse(versionText, out DesktopVersion withdrawn))
        {
            await error.WriteLineAsync("yanki updates withdraw: the version must be MAJOR.MINOR.BUILD as 'yanki updates list' prints it.");
            return ExitCode.Failure;
        }

        if (await ReadEnvelopeAsync(envelopePath, error, "withdraw", cancellationToken) is not { } read)
        {
            return ExitCode.Failure;
        }

        (UpdateEnvelopeFile file, UpdateManifest manifest) = read;
        if (!await TrustedAsync(node, file.KeyId, error, "withdraw"))
        {
            return ExitCode.Failure;
        }

        ReleaseDescription? fallback = manifest.Offer;
        if (fallback?.Version == withdrawn)
        {
            await error.WriteLineAsync(
                $"yanki updates withdraw: the envelope offers {withdrawn}, the version being withdrawn. Nothing was changed. Sign a withdrawal envelope that offers an earlier published release (--version, --package, --published-at) or none (--offer-none).");
            return ExitCode.Failure;
        }

        UpdateChange change;
        try
        {
            change = await store.WithdrawAsync(
                withdrawn,
                fallback,
                new NewUpdateEnvelope(manifest.Sequence, file.KeyId, file.Manifest, file.Signature, fallback?.Version),
                node.ActorName,
                cancellationToken);
        }
        catch (DataUnavailableException)
        {
            await error.WriteLineAsync("yanki updates withdraw: SQL Server could not be reached (or another publish held the update lock for 30 s). Nothing was changed; run the command again, or 'yanki doctor'.");
            return ExitCode.Failure;
        }

        DesktopReleaseRow? about = change.Release;
        switch (change.Outcome)
        {
            case UpdateChangeOutcome.Done:
                await output.WriteLineAsync($"Withdrew {withdrawn}: its package is no longer served (404 on every node).");
                await output.WriteLineAsync($"Desktops are now served sequence {manifest.Sequence}, signed by key {file.KeyId}, which {Describe(fallback)}.");
                await output.WriteLineAsync("Desktops that already installed it keep it until a higher version is published: build and publish a fixed release.");
                return ExitCode.Success;
            case UpdateChangeOutcome.AlreadyDone:
                await output.WriteLineAsync($"This withdrawal (sequence {manifest.Sequence}) was already stored by an earlier run; {withdrawn} is withdrawn. Nothing changed.");
                return ExitCode.Success;
            case UpdateChangeOutcome.SequenceNotGreater:
                await error.WriteLineAsync(
                    $"yanki updates withdraw: the envelope's sequence {manifest.Sequence} is not greater than the highest stored sequence {change.HighestSequence}. Nothing was changed. Sign again with --sequence {NextSequence(change.HighestSequence)} or higher.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.VersionUnknown:
                await error.WriteLineAsync($"yanki updates withdraw: {withdrawn} was never published ('yanki updates list' shows what was). Nothing was changed.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.AlreadyWithdrawn:
                await error.WriteLineAsync(
                    $"yanki updates withdraw: {withdrawn} was already withdrawn at {Time(about!.WithdrawnAt!.Value)}. Nothing was changed; 'yanki updates list' shows what desktops are served.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.FallbackIsWithdrawn:
                await error.WriteLineAsync($"yanki updates withdraw: the envelope offers {withdrawn}, the version being withdrawn. Nothing was changed.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.FallbackUnknown:
                await error.WriteLineAsync($"yanki updates withdraw: the envelope offers {fallback!.Version}, which was never published. Nothing was changed. Offer a published release, or none (--offer-none).");
                return ExitCode.Failure;
            case UpdateChangeOutcome.FallbackWithdrawn:
                await error.WriteLineAsync($"yanki updates withdraw: the envelope offers {fallback!.Version}, which was withdrawn at {Time(about!.WithdrawnAt!.Value)}. A withdrawn release is never offered again. Nothing was changed. Offer another published release, or none (--offer-none).");
                return ExitCode.Failure;
            case UpdateChangeOutcome.WouldStopCurrentOffer:
                await error.WriteLineAsync(
                    $"yanki updates withdraw: desktops are offered {about!.Version} now (sequence {change.HighestSequence}), and it stays published; this envelope offers {(fallback is null ? "no version" : fallback.Version.ToString())}, so the withdrawal would stop {about.Version}'s rollout. Nothing was changed. Sign the withdrawal offering {about.Version}: --version {about.Version} --package <its package> --published-at {Time(about.PublishedAt)} --sequence {NextSequence(change.HighestSequence)}. To stop offering {about.Version} as well, withdraw it first.");
                return ExitCode.Failure;
            case UpdateChangeOutcome.FallbackMismatch:
                await error.WriteLineAsync(
                    $"yanki updates withdraw: the envelope describes {fallback!.Version} differently from the stored release (envelope: {fallback.Size} bytes, SHA-256 {Convert.ToHexStringLower(fallback.Sha256)}, published {Time(fallback.PublishedAt)}; stored: {about!.Size} bytes, SHA-256 {Convert.ToHexStringLower(about.Sha256)}, published {Time(about.PublishedAt)}). Nothing was changed. Sign again with that release's own package and --published-at {Time(about.PublishedAt)}.");
                return ExitCode.Failure;
            default:
                await error.WriteLineAsync($"yanki updates withdraw: refused ({change.Outcome}); nothing was changed.");
                return ExitCode.Failure;
        }
    }

    /// <summary><c>yanki updates list</c>.</summary>
    internal static async Task<int> ListAsync(IDesktopUpdateStore store, UpdateNode node, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        DesktopUpdateListing listing;
        try
        {
            listing = await store.ListAsync(cancellationToken);
        }
        catch (DataUnavailableException)
        {
            await error.WriteLineAsync("yanki updates list: SQL Server could not be reached. Run 'yanki doctor'.");
            return ExitCode.Failure;
        }

        await output.WriteAsync(Render(listing, node.Options));
        return ExitCode.Success;
    }

    /// <summary>The listing as text.</summary>
    internal static string Render(DesktopUpdateListing listing, UpdatesOptions options)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(options);
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        if (listing.Releases.Count == 0)
        {
            text.WriteLine("No release has been published.");
        }
        else
        {
            text.WriteLine("Releases (highest version first):");
            foreach (DesktopReleaseRow row in listing.Releases)
            {
                string state = row.WithdrawnAt is { } at ? "withdrawn " + Time(at) : "published";
                text.WriteLine($"  {row.Version,-13}  {state,-34}  published-at {Time(row.PublishedAt)}  {row.Size} bytes  sha256 {Convert.ToHexStringLower(row.Sha256)}");
            }
        }

        if (listing.Latest is { } latest)
        {
            string offers = latest.Version is { } version ? "offers " + version : "offers no version";
            string trust = options.Trusts(latest.KeyId) ? "in " + UpdatesOptions.TrustedKeyIdsKey : "NOT in " + UpdatesOptions.TrustedKeyIdsKey;
            text.WriteLine($"Served envelope: sequence {latest.Sequence} (key {latest.KeyId}, {trust}; stored {Time(latest.StoredAt)}), {offers}.");
            text.WriteLine($"Next sequence: {NextSequence(latest.Sequence)}");
        }
        else
        {
            text.WriteLine("No envelope is stored: the manifest route answers 404. Next sequence: 1");
        }

        return text.ToString();
    }

    /// <summary>Builds the node's host (never started), resolves the store and runs <paramref name="body"/>.</summary>
    private static async Task<int> WithStoreAsync(
        HostStartupArguments arguments,
        Func<IDesktopUpdateStore, UpdateNode, CancellationToken, Task<int>> body,
        CancellationToken cancellationToken)
    {
        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();
        UpdatesOptions options = app.Services.GetRequiredService<IOptions<UpdatesOptions>>().Value;
        return await body(app.Services.GetRequiredService<IDesktopUpdateStore>(), new UpdateNode(options, OperatorName()), cancellationToken);
    }

    /// <summary>
    /// The Windows account running the command as <c>DOMAIN\name</c> (the audit row's <c>actor_name</c>; the commands run as
    /// an account on a node, not as a Yanki user).
    /// </summary>
    internal static string OperatorName()
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }

        return Environment.UserName;
    }

    /// <summary>
    /// Refuses, before anything is read further or stored, an envelope whose key id the node does not list in
    /// <c>Yanki:Updates:TrustedKeyIds</c> (the keys built into the desktop shell): desktops would refuse it, and the version it
    /// names could not be published again.
    /// </summary>
    private static async Task<bool> TrustedAsync(UpdateNode node, string keyId, TextWriter error, string command)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.Options.TrustedKeyIds.Count == 0)
        {
            await error.WriteLineAsync(
                $"yanki updates {command}: {UpdatesOptions.TrustedKeyIdsKey} is not set on this node, so no envelope is accepted. Nothing was changed. Set it first to the key ids built into the desktop application (docs/operations.md 15.1), then run the command again. This envelope is signed by key {keyId}.");
            return false;
        }

        if (!node.Options.Trusts(keyId))
        {
            await error.WriteLineAsync(
                $"yanki updates {command}: the envelope is signed by key {keyId}, which is not in {UpdatesOptions.TrustedKeyIdsKey} ({string.Join(", ", node.Options.TrustedKeyIds)}); desktops would refuse it. Nothing was changed. Sign again with a key the desktop application has built in, or, if {keyId} is one of them, add it to {UpdatesOptions.TrustedKeyIdsKey} on this node.");
            return false;
        }

        return true;
    }

    private static async Task<(UpdateEnvelopeFile File, UpdateManifest Manifest)?> ReadEnvelopeAsync(
        string path,
        TextWriter error,
        string command,
        CancellationToken cancellationToken)
    {
        byte[] json;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                await error.WriteLineAsync($"yanki updates {command}: the envelope file {path} does not exist.");
                return null;
            }

            if (info.Length > UpdateEnvelopeFile.MaxFileBytes)
            {
                await error.WriteLineAsync($"yanki updates {command}: {path} is too large to be an envelope file; give the file 'yanki updates sign' wrote.");
                return null;
            }

            json = await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"yanki updates {command}: the envelope file {path} cannot be read ({ex.GetType().Name}).");
            return null;
        }

        if (!UpdateEnvelopeFile.TryRead(json, out UpdateEnvelopeFile? file, out string? reason)
            || !file.TryVerify(out UpdateManifest? manifest, out reason))
        {
            await error.WriteLineAsync($"yanki updates {command}: {path} is not a usable envelope: {reason}. Nothing was changed. Use the file 'yanki updates sign' wrote, unchanged.");
            return null;
        }

        return (file, manifest);
    }

    private static async Task<(long Size, byte[] Sha256)?> DescribePackageAsync(
        string path,
        TextWriter error,
        string command,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                await error.WriteLineAsync($"yanki updates {command}: the package {path} does not exist.");
                return null;
            }

            if (info.Length < 1 || info.Length > SqlDesktopUpdateStore.MaxPackageBytes)
            {
                await error.WriteLineAsync($"yanki updates {command}: the package must be 1 byte to {SqlDesktopUpdateStore.MaxPackageBytes / (1024 * 1024)} MiB; {path} is {info.Length} bytes.");
                return null;
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81_920, useAsync: true);
            byte[] sha256 = await SHA256.HashDataAsync(stream, cancellationToken);
            return (stream.Length, sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"yanki updates {command}: the package {path} cannot be read ({ex.GetType().Name}).");
            return null;
        }
    }

    private static async Task WarnIfNotNewestAsync(IDesktopUpdateStore store, DesktopVersion published, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            DesktopUpdateListing listing = await store.ListAsync(cancellationToken);
            if (listing.Releases.FirstOrDefault(row => row.Version > published) is { } higher)
            {
                await output.WriteLineAsync($"Note: {higher.Version} was published before; desktops already on it or above do not install {published}.");
            }
        }
        catch (DataUnavailableException)
        {
            // The publish is committed; the note is only advice.
        }
    }

    private static string Describe(ReleaseDescription? offer) =>
        offer is null
            ? "offers no version"
            : $"offers {offer.Version} ({offer.Size} bytes, SHA-256 {Convert.ToHexStringLower(offer.Sha256)}, published-at {Time(offer.PublishedAt)})";

    private static string Time(DateTime utc) => utc.ToString(UpdateManifest.TimeFormat, CultureInfo.InvariantCulture);

    private static string NextSequence(long highest) =>
        highest == long.MaxValue ? "(none: the highest sequence is used)" : (highest + 1).ToString(CultureInfo.InvariantCulture);
}
