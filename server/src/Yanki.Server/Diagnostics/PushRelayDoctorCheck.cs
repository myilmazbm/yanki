using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Push.Relay;
using Yanki.Realtime.Cluster;
using Yanki.Server.Hosting;

namespace Yanki.Server.Diagnostics;

/// <summary>
/// <c>push-relay</c> (M5, m5-push-relay): on a node with the relay port, what the relay stands on: the mode, the port and
/// its address (and whether something answers there), the relay certificate (loads, private key usable by the account
/// doctor runs as, server authentication, validity, expiry within 30 days a warning, client authentication as well a
/// warning), the inner nodes it accepts, and for each allowed suffix a name lookup at the relay (an inward address is an
/// error) and a TLS handshake on 443, with nothing sent after the handshake. <b>This row reaches the internet</b>: it
/// says so in its details, and the installation text tells a site without granted egress to skip doctor.
/// </summary>
/// <remarks>
/// A default suffix is probed at a push host the vendor documents under it (<see cref="DocumentedHosts"/>), judged like a
/// real push (the platform's verdict, name included); an unresolved documented host is an error. A suffix an operator
/// added is probed at its own name: no address there is a warning (push hosts are names under it; the first real push is
/// the test) and a certificate for another name is accepted (only the chain is judged).
/// </remarks>
internal sealed class PushRelayDoctorCheck(
    HostingPlan plan,
    IOptions<PushOptions> push,
    IServiceProvider services,
    TimeProvider timeProvider) : IDoctorCheck
{
    /// <summary>Longest wait for one suffix's lookup and handshake together.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Longest wait for the local connect to the relay port.</summary>
    private static readonly TimeSpan ListenerTimeout = TimeSpan.FromSeconds(3);

    /// <summary>What <c>details["egressProbe"]</c> says: this row contacts the internet.</summary>
    internal const string EgressNotice =
        "reaches the internet: a name lookup and a TLS handshake on TCP 443 with each allowed push host, nothing sent";

    /// <summary>
    /// The push host probed for a default suffix: an address the vendor documents under it (docs/operations.md 21.3).
    /// <c>cloud.notify.windows.com</c> is the send address of Microsoft Learn's WNS overview ("Sending a notification");
    /// Google's push service is <c>fcm.googleapis.com</c> itself (Firebase, "Configure your Network for FCM").
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> DocumentedHosts =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["notify.windows.com"] = "cloud.notify.windows.com",
            ["fcm.googleapis.com"] = "fcm.googleapis.com",
        };

    /// <inheritdoc />
    public string Name => "push-relay";

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check reports every failure as a row and never throws.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        PushOptions options;
        try
        {
            options = push.Value;
        }
        catch (OptionsValidationException ex)
        {
            return DoctorResult.Error($"Yanki:Push is invalid: {string.Join(" ", ex.Failures)}");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = PushRelayHosting.Describe(services, plan, options),
        };
        if (!plan.RelayListener)
        {
            return DoctorResult.Ok("This node opens no push relay port.", details);
        }

        PushRelayOptions relay = options.Relay ?? new PushRelayOptions();
        details["port"] = plan.RelayPort.ToString(CultureInfo.InvariantCulture);
        details["listenAddress"] = string.IsNullOrWhiteSpace(relay.ListenAddress) ? "every address" : relay.ListenAddress.Trim();
        details["allowedClients"] = string.Create(
            CultureInfo.InvariantCulture,
            $"{(relay.AllowedClientThumbprints ?? []).Length} pinned thumbprint(s), {(relay.AllowedClientSubjects ?? []).Length} subject(s)");
        details["allowedHosts"] = string.Join(", ", options.AllowedHosts ?? []);
        details["egressProbe"] = EgressNotice;

        var errors = new List<string>();
        var warnings = new List<string>();
        CheckCertificate(details, errors, warnings);
        details["listener"] = await ProbeListenerAsync(PushRelayHosting.ListenAddress(options), plan.RelayPort, warnings, cancellationToken);
        if ((relay.AllowedClientThumbprints ?? []).Length == 0 && (relay.AllowedClientSubjects ?? []).Length == 0)
        {
            errors.Add("no inner node is allowed (Yanki:Push:Relay:AllowedClientThumbprints/AllowedClientSubjects)");
        }

        PushRelayEgress egress = services.GetRequiredService<PushRelayEgress>();
        foreach (string suffix in options.AllowedHosts ?? [])
        {
            (DoctorSeverity severity, string text) = await ProbeAsync(egress, suffix, cancellationToken);
            details[$"egress {suffix}"] = text;
            (severity == DoctorSeverity.Error ? errors : severity == DoctorSeverity.Warning ? warnings : null)?.Add($"{suffix}: {text}");
        }

        if (errors.Count > 0)
        {
            return DoctorResult.Error(string.Join("; ", errors), details);
        }

        return warnings.Count > 0
            ? DoctorResult.Warning(string.Join("; ", warnings), details)
            : DoctorResult.Ok(
                "The relay's certificate, its port, its inner nodes and the way out to every allowed push host are in order " +
                "(this row reached the push hosts on the internet).",
                details);
    }

    private void CheckCertificate(Dictionary<string, string> details, List<string> errors, List<string> warnings)
    {
        RelayCertificate relay = services.GetRequiredService<RelayCertificate>();
        try
        {
            X509Certificate2 certificate = relay.Certificate;
            details["certificate"] = relay.Description;
            CertificateResolver.EnsurePrivateKeyAccessible(certificate, relay.Description);
            if (!MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Server))
            {
                errors.Add("the relay certificate does not allow TLS server authentication");
            }

            if (MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Client))
            {
                warnings.Add("the relay certificate also allows TLS client authentication: with server authentication only, " +
                    "every mesh listener refuses it (docs/operations.md 21.1)");
            }

            DateTime now = timeProvider.GetUtcNow().UtcDateTime;
            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            {
                errors.Add("the relay certificate is outside its validity period");
            }
            else if (certificate.NotAfter.ToUniversalTime() - now < CertificateDoctorCheck.ExpiryWarningWindow)
            {
                warnings.Add("the relay certificate expires within 30 days");
            }
        }
        catch (YankiStartupException ex)
        {
            errors.Add(ex.Message);
        }
    }

    /// <summary>
    /// One local TCP connect to the relay port (at its listen address, or loopback when it listens on every address): nothing
    /// answering there is a warning (the service is not running, or doctor runs on another machine than the relay).
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check reports every failure as a row and never throws.")]
    private static async Task<string> ProbeListenerAsync(IPAddress? listenAddress, int port, List<string> warnings, CancellationToken cancellationToken)
    {
        IPAddress address = listenAddress is null || listenAddress.Equals(IPAddress.Any) || listenAddress.Equals(IPAddress.IPv6Any)
            ? IPAddress.Loopback
            : listenAddress;
        string where = string.Create(CultureInfo.InvariantCulture, $"{address}:{port}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ListenerTimeout);
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
            return $"answers on {where}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            warnings.Add($"nothing answers on the relay port {where} ({ex.GetType().Name}): is the service running?");
            return $"no answer on {where}";
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check reports every failure as a row and never throws.")]
    private static async Task<(DoctorSeverity Severity, string Text)> ProbeAsync(PushRelayEgress egress, string suffix, CancellationToken cancellationToken)
    {
        bool documented = DocumentedHosts.TryGetValue(suffix, out string? documentedHost);
        string host = documented ? documentedHost! : suffix;
        string probed = documented ? $"probed at {host}: " : string.Empty;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        IPAddress[] addresses;
        try
        {
            addresses = await egress.ResolveAsync(host, timeout.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return documented
                ? (DoctorSeverity.Error, $"{probed}the name does not resolve here ({ex.GetType().Name}): check the DMZ's DNS and its way out")
                : (DoctorSeverity.Warning, $"the name itself does not resolve here ({ex.GetType().Name}); push hosts are names under it, not judged");
        }

        if (addresses.Length == 0)
        {
            return documented
                ? (DoctorSeverity.Error, $"{probed}the name has no address here: check the DMZ's DNS and its way out")
                : (DoctorSeverity.Warning, "the name itself has no address; push hosts are names under it, not judged");
        }

        if (addresses.Any(address => !egress.IsPermitted(address)))
        {
            return (DoctorSeverity.Error, $"{probed}the name resolves to a private, loopback or reserved address here; the relay would refuse it (check the DMZ's DNS)");
        }

        try
        {
            await using Stream stream = await egress.ConnectAsync(addresses[0], 443, timeout.Token);
            SslPolicyErrors seen = SslPolicyErrors.None;
            await using var tls = new SslStream(stream, leaveInnerStreamOpen: false);
            await tls.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    {
                        seen = errors;

                        // A documented push host is judged as a push is; a suffix's own name may carry another name's certificate.
                        return egress.ValidateServerCertificate(
                            certificate,
                            chain,
                            documented ? errors : errors & ~SslPolicyErrors.RemoteCertificateNameMismatch);
                    },
                },
                timeout.Token);
            return (DoctorSeverity.Ok, !documented && (seen & SslPolicyErrors.RemoteCertificateNameMismatch) != 0
                ? "resolved and TLS handshake on 443 completed (certificate for another name under it; chain trusted)"
                : $"{probed}resolved and TLS handshake on 443 completed");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (DoctorSeverity.Error, $"{probed}no TLS handshake on 443 ({ex.GetType().Name}): a firewall, a proxy, a missing root certificate or an untrusted chain is in the way");
        }
    }
}

/// <summary>
/// <c>push-relay-link</c> (M5, m5-push-relay): on an api node that sends pushes through a relay, dials
/// <c>Yanki:Push:Relay:Url</c> with this node's certificate (<c>Yanki:Cluster:Certificate</c>), judges the relay's
/// certificate as pinned (<c>Yanki:Push:Relay:AllowedThumbprints</c> / <c>AllowedSubjects</c>) and sends one empty call
/// the relay refuses before sending anything (<c>INVALID_ARGUMENT</c>): both sides accepted each other and the relay
/// serves its call. Elsewhere it says why there is nothing to check.
/// </summary>
internal sealed class PushRelayLinkDoctorCheck(
    HostingPlan plan,
    IOptions<PushOptions> push,
    IServiceProvider services) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "push-relay-link";

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check reports every failure as a row and never throws.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        PushOptions options;
        try
        {
            options = push.Value;
        }
        catch (OptionsValidationException ex)
        {
            return DoctorResult.Error($"Yanki:Push is invalid: {string.Join(" ", ex.Failures)}");
        }

        if (!PushRelayHosting.SendsThroughRelay(services, plan, options))
        {
            return DoctorResult.Ok(!plan.ServesClients
                ? "Not an api node: it sends no pushes."
                : !options.Enabled
                    ? "Push is off (Yanki:Push:Enabled false): this node sends nothing out."
                    : options.DirectSend
                        ? "Pushes go directly (Yanki:Push:DirectSend), not through a relay."
                        : "This node's push transport is not the relay's client (the host put another in its place): it dials no relay.");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["relay"] = options.Relay?.Url ?? "-",
            ["pinned"] = string.Create(
                CultureInfo.InvariantCulture,
                $"{(options.Relay?.AllowedThumbprints ?? []).Length} thumbprint(s), {(options.Relay?.AllowedSubjects ?? []).Length} subject(s)"),
        };
        if (services.GetService<PushRelayClient>() is not { } client)
        {
            return DoctorResult.Error("The relay client is not registered in this build.", details);
        }

        try
        {
            (bool reached, StatusCode status, _) = await client.ProbeAsync(cancellationToken);
            details["answer"] = status.ToString();
            return reached
                ? DoctorResult.Ok("The relay accepted this node's certificate, presented the pinned identity and serves its call.", details)
                : DoctorResult.Error(
                    status == StatusCode.Unauthenticated
                        ? "The relay refused this node: add this node's Yanki:Cluster:Certificate thumbprint to the relay's Yanki:Push:Relay:AllowedClientThumbprints."
                        : $"The relay did not answer as itself ({status}): it is unreachable on its port, or one side refused the other's certificate in the handshake (this node's log, event 5641, names a refused relay certificate; the relay's, event 5661, a refused inner node).",
                    details);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return DoctorResult.Error($"The relay could not be dialled ({ex.GetType().Name}).", details);
        }
    }
}
