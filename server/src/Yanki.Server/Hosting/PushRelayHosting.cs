using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Push;
using Yanki.Push.Relay;
using Yanki.Realtime.Cluster;
using Yanki.Server.Diagnostics;

namespace Yanki.Server.Hosting;

/// <summary>Marks the endpoints that are served on the push relay's port, and only there.</summary>
internal sealed class RelayEndpointMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly RelayEndpointMetadata Instance = new();

    private RelayEndpointMetadata()
    {
    }
}

/// <summary>
/// The relay's certificate (<c>Yanki:Push:Relay:Certificate</c>), loaded once on first use by the start's validation and
/// by Kestrel when it binds the relay port. Never the development certificate. A renewed certificate is picked up on
/// restart.
/// </summary>
internal sealed class RelayCertificate : IDisposable
{
    /// <summary>Configuration path of the relay certificate, used in messages.</summary>
    public const string Section = PushOptions.SectionName + ":Relay:Certificate";

    private readonly Lazy<CertificateResolution> _resolution;

    public RelayCertificate(IOptions<PushOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _resolution = new Lazy<CertificateResolution>(
            () => CertificateResolver.Resolve(options.Value.Relay?.Certificate ?? new CertificateOptions(), Section),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The certificate; throws <see cref="YankiStartupException"/> when it cannot be loaded.</summary>
    public X509Certificate2 Certificate =>
        _resolution.Value.Certificate ?? throw new YankiStartupException(
            $"{Section} must be a Store or Pfx certificate; the push relay never runs on the development certificate.");

    /// <summary>Safe one-line description (subject, thumbprint, expiry).</summary>
    public string Description => _resolution.Value.Description;

    public void Dispose()
    {
        if (_resolution.IsValueCreated)
        {
            _resolution.Value.Certificate?.Dispose();
        }
    }
}

/// <summary>
/// The host's part of the push relay (M5, T15 c, m5-push-relay): the SQL-less composition of a relay-only node, the
/// relay's services on every node, the relay port's binding and the checks the start, <c>yanki config validate</c> and
/// <c>yanki doctor</c> make.
/// </summary>
/// <remarks>
/// <para><b>Two kinds of relay node.</b> With <c>push-relay</c> as its only role (<see cref="HostingPlan.RelayOnly"/>) the
/// process registers the host's own services and the relay, nothing else: no <c>Yanki:Database</c> (no connection string
/// is read or required), no data layer, no <c>cluster_nodes</c> row, no key ring, no identity, chat, search or files
/// module, no client endpoint; <c>/readyz</c> checks only the drain. Combined with other roles (a single server with
/// <c>all</c>) it is an ordinary node that also serves the relay's call, when an inner node is allowed
/// (<see cref="HostingPlan.RelayListener"/>).</para>
/// <para><b>The relay port</b> is a listener of its own: HTTP/2 over TLS, the relay certificate, a client certificate
/// required and judged by <see cref="PushRelayPeerPolicies.InnerNodes"/>, the relay's service only
/// (<see cref="MeshListener.GatePorts"/>); <c>Yanki:Push:Relay:ListenAddress</c> narrows it to one address.</para>
/// </remarks>
internal static class PushRelayHosting
{
    /// <summary>
    /// <c>Modules.AddModules</c>' first line: on a relay-only node, registers the relay and returns true, and the caller
    /// registers nothing else; on any other node, returns false.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    public static bool AddRelayOnlyNode(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (!HostingPlan.From(builder.Configuration).RelayOnly)
        {
            return false;
        }

        AddRelay(builder.Services, builder.Configuration);

        // The host's pipeline (ConfigureApplication) runs authentication, authorization and rate limiting on every node;
        // here they have no scheme, policy or limiter, so they pass every request through, as on a node that never
        // configured them. The relay's caller is authenticated by its TLS client certificate.
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(static _ => { });

        // The host's own doctor rows that read SQL have nothing to read here.
        for (int i = builder.Services.Count - 1; i >= 0; i--)
        {
            if (builder.Services[i].ServiceType == typeof(IDoctorCheck) && builder.Services[i].ImplementationType == typeof(ClockDoctorCheck))
            {
                builder.Services.RemoveAt(i);
            }
        }

        return true;
    }

    /// <summary>
    /// The relay's services: the gate, its gRPC service, the relay certificate, the cross-section validation and the two
    /// doctor rows. Registered on every node (constructed only where used); the client side is the cluster module's.
    /// </summary>
    /// <param name="services">The node's services.</param>
    /// <param name="configuration">The node's configuration.</param>
    public static void AddRelay(IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddYankiPushRelayGate(configuration);
        services.AddYankiPushRelayService(static sp => sp.GetRequiredService<PushRelayGate>());
        services.TryAddSingleton<RelayCertificate>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PushOptions>, ValidatePushRelayHosting>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, PushRelayDoctorCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDoctorCheck, PushRelayLinkDoctorCheck>());
    }

    /// <summary>
    /// The one place that says whether this node will dial a relay: the api role, push on, <c>DirectSend</c> off, and the
    /// node's push transport (the <see cref="IPushTransport"/> the push sender resolves) is the relay's client or was built
    /// around it (<see cref="PushRelayClientUse"/>: a decorator keeps the answer). Only then does the start ask for what the
    /// relay knows the node by (<c>Yanki:Cluster:Certificate</c>); a host that put a transport of its own in place of the
    /// relay's client (a test, a flow) dials no relay, and the certificate is not asked of it. (The relay's address and
    /// pinned identity are still demanded by <see cref="ValidatePushOptions"/> whenever push is on and <c>DirectSend</c> is
    /// off: moving them here changes a Core file and is the lead's to decide.) Constructs the transport (the relay's
    /// client opens nothing until its first push).
    /// </summary>
    /// <param name="services">The built node's services.</param>
    /// <param name="plan">The hosting plan.</param>
    /// <param name="push">Validated push options.</param>
    public static bool SendsThroughRelay(IServiceProvider services, HostingPlan plan, PushOptions push)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(push);
        if (!plan.ServesClients || !push.Enabled || push.DirectSend)
        {
            return false;
        }

        // Resolve first: building the node's transport builds the relay's client when the transport is it or wraps it.
        IPushTransport? transport = services.GetService<IPushTransport>();
        return transport is PushRelayClient || services.GetService<PushRelayClientUse>()?.Built == true;
    }

    /// <summary>What this configuration makes of the node as far as the relay goes, one line (config validate, doctor, start).</summary>
    /// <param name="services">The built node's services.</param>
    /// <param name="plan">The hosting plan.</param>
    /// <param name="push">Validated push options.</param>
    public static string Describe(IServiceProvider services, HostingPlan plan, PushOptions push)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(push);

        string port = plan.RelayPort.ToString(CultureInfo.InvariantCulture);
        string relay = plan.RelayOnly
            ? $"relay only: serves the push relay's call on port {port} and nothing else; no SQL connection, no cluster membership, no key ring, no push contact (Yanki:Push:Subject) or push key"
            : plan.RelayListener
                ? $"combined: an ordinary node that also serves the push relay's call on port {port}"
                : (plan.Roles & NodeRole.PushRelay) == NodeRole.PushRelay
                    ? "the push-relay role names no inner node (Yanki:Push:Relay:AllowedClientThumbprints/AllowedClientSubjects): no relay port"
                    : "not a push relay";
        string sender = !plan.ServesClients
            ? string.Empty
            : !push.Enabled
                ? "; push off (Yanki:Push:Enabled false): sends nothing"
                : push.DirectSend
                    ? "; sends pushes directly (Yanki:Push:DirectSend)"
                    : SendsThroughRelay(services, plan, push)
                        ? $"; sends pushes through the relay at {push.Relay?.Url}"
                        : "; sends pushes through a transport this host put in place of the relay's client: dials no relay";

        // P23: without a usable contact push is not operable and nothing is sent, whatever the route (the key, which
        // lives in SQL, is the doctor's push row's to judge).
        string operable = plan.ServesClients && push.Enabled && !PushOptions.IsSubject(push.Subject)
            ? "; push is not operable until Yanki:Push:Subject is set: nothing is sent"
            : string.Empty;
        return relay + sender + operable;
    }

    /// <summary>
    /// The relay half of <c>ValidateStartup</c> (and of <c>yanki config validate</c>): on a node with the relay port, the
    /// relay certificate loads, its private key is usable, it allows TLS server authentication and is valid now; on a node
    /// that will dial a relay (<see cref="SendsThroughRelay"/>: its push transport is the relay's client), its client certificate (<c>Yanki:Cluster:Certificate</c>, also with the mesh off) does
    /// the same for client authentication. Says once, at Information, which kind of node this is.
    /// </summary>
    /// <param name="app">The built application.</param>
    /// <exception cref="YankiStartupException">A certificate cannot serve.</exception>
    public static void Validate(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        HostingPlan plan = app.Services.GetRequiredService<HostingPlan>();
        PushOptions push = app.Services.GetRequiredService<IOptions<PushOptions>>().Value;
        DateTime now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;

        if (plan.RelayListener)
        {
            RelayCertificate relay = app.Services.GetRequiredService<RelayCertificate>();
            X509Certificate2 certificate = relay.Certificate;
            CertificateResolver.EnsurePrivateKeyAccessible(certificate, relay.Description);
            if (!MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Server))
            {
                throw new YankiStartupException(
                    $"The push relay certificate {relay.Description} must allow TLS server authentication (extended key usage 1.3.6.1.5.5.7.3.1).");
            }

            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            {
                throw new YankiStartupException(
                    $"The push relay certificate {relay.Description} is outside its validity period; inner nodes would refuse it.");
            }
        }

        bool sendsThroughRelay = SendsThroughRelay(app.Services, plan, push);
        if (sendsThroughRelay)
        {
            MeshCertificate own = app.Services.GetRequiredService<MeshCertificate>();
            X509Certificate2 certificate;
            try
            {
                certificate = own.Certificate;
            }
            catch (YankiStartupException ex)
            {
                throw new YankiStartupException(
                    $"Yanki:Push:Enabled sends through the push relay, which knows this node by {MeshCertificate.Section} " +
                    $"(also with the mesh off): {ex.Message}", ex);
            }

            CertificateResolver.EnsurePrivateKeyAccessible(certificate, own.Description);
            if (!MeshPeerCertificatePolicy.HasUsage(certificate, MeshCertificatePurpose.Client) ||
                now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            {
                throw new YankiStartupException(
                    $"{MeshCertificate.Section} ({own.Description}) is this node's identity towards the push relay: it must " +
                    "allow TLS client authentication (1.3.6.1.5.5.7.3.2) and be valid now.");
            }
        }

        if ((plan.Roles & NodeRole.PushRelay) == NodeRole.PushRelay || sendsThroughRelay)
        {
            string mode = Describe(app.Services, plan, push);
            PushRelayHostLog.Mode(app.Logger, mode);
        }
    }

    /// <summary>Binds the relay port (called by <see cref="MeshListener.Bind"/> on a node with <see cref="HostingPlan.RelayListener"/>).</summary>
    /// <param name="kestrel">Kestrel's options.</param>
    /// <param name="plan">The hosting plan.</param>
    public static void Bind(KestrelServerOptions kestrel, HostingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        ArgumentNullException.ThrowIfNull(plan);

        IServiceProvider services = kestrel.ApplicationServices;
        PushOptions push = services.GetRequiredService<IOptions<PushOptions>>().Value;
        RelayCertificate certificate = services.GetRequiredService<RelayCertificate>();
        PushRelayPeerPolicies policies = services.GetRequiredService<PushRelayPeerPolicies>();
        ILogger logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PushRelayHosting).FullName!);

        IPAddress? address = ListenAddress(push);
        if (address is not null && !IPAddress.IsLoopback(address) && !MeshListener.MachineAddresses().Any(address.Equals))
        {
            throw new YankiStartupException(
                $"Yanki:Push:Relay:ListenAddress '{address}' is not an address of this machine: give an IP address one of its " +
                "network cards holds (ipconfig lists them), or leave it unset to listen on every address.");
        }

        void Configure(ListenOptions listen)
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = certificate.Certificate,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,

                // A subject counts only with a known, good revocation status, so it is fetched then; a pin needs none (the
                // pin is withdrawn by removing it), and a DMZ relay, which goes out on TCP 443 only, usually cannot reach
                // the inner CA's lists: fetching them for every connection would only stall it.
                CheckCertificateRevocation = (push.Relay?.AllowedClientSubjects ?? []).Length > 0,
                ClientCertificateValidation = (peer, chain, errors) =>
                {
                    MeshPeerVerdict verdict = policies.InnerNodes.Evaluate(peer, chain, errors, MeshCertificatePurpose.Client);
                    if (MeshPeerCertificatePolicy.IsAccepted(verdict))
                    {
                        return true;
                    }

                    string thumbprint = peer?.Thumbprint ?? "-";
                    PushRelayHostLog.ClientRefused(logger, verdict, thumbprint);
                    return false;
                },
            });
        }

        if (address is null)
        {
            kestrel.ListenAnyIP(plan.RelayPort, Configure);
        }
        else
        {
            kestrel.Listen(address, plan.RelayPort, Configure);
        }
    }

    /// <summary>The address the relay port binds, or null for every address (read like <c>Yanki:Cluster:MeshListenAddress</c>).</summary>
    /// <param name="push">Validated push options.</param>
    public static IPAddress? ListenAddress(PushOptions push)
    {
        ArgumentNullException.ThrowIfNull(push);
        return ClusterOptions.TryParseMeshListenAddress(push.Relay?.ListenAddress, out IPAddress? address, out _)
            ? address
            : throw new YankiStartupException("Yanki:Push:Relay:ListenAddress is not one IP address of this machine.");
    }
}

/// <summary>
/// The host's part of the <c>Yanki:Push</c> validation (M5, m5-push-relay), which <see cref="ValidatePushOptions"/> cannot
/// do because it does not see the roles or the other sections:
/// <list type="bullet">
/// <item>a node with the relay port has push hosts to allow, inner nodes to accept, a certificate that is not the
/// development one, and a port of its own (not a client port, not the mesh port);</item>
/// <item>the relay's identity as inner nodes know it (<c>Yanki:Push:Relay:AllowedThumbprints</c> / <c>AllowedSubjects</c>)
/// is not on the mesh's allow-lists: the relay is never a mesh peer (the mesh's policy refuses it in any case).</item>
/// </list>
/// </summary>
internal sealed class ValidatePushRelayHosting(
    HostingPlan plan,
    IOptions<ClusterOptions> cluster,
    IOptions<ServerOptions> server) : IValidateOptions<PushOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, PushOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        PushRelayOptions relay = options.Relay ?? new PushRelayOptions();
        if (plan.RelayListener)
        {
            if ((options.AllowedHosts ?? []).Length == 0)
            {
                failures.Add("A push relay needs Yanki:Push:AllowedHosts: the push services' host suffixes it may forward to.");
            }

            if ((relay.AllowedClientThumbprints ?? []).Length == 0 && (relay.AllowedClientSubjects ?? []).Length == 0)
            {
                failures.Add("A push relay needs Yanki:Push:Relay:AllowedClientThumbprints or AllowedClientSubjects: the inner nodes it serves.");
            }

            if ((relay.Certificate ?? new CertificateOptions()).Source == CertificateSource.DevCert)
            {
                failures.Add("A push relay needs Yanki:Push:Relay:Certificate as a Store or Pfx certificate; it never runs on the development certificate.");
            }

            ValidatePort(failures);
        }

        ValidateIdentity(relay, failures);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private void ValidatePort(List<string> failures)
    {
        string[] urls;
        try
        {
            urls = server.Value.Urls;
        }
        catch (OptionsValidationException)
        {
            return;
        }

        foreach (string url in urls)
        {
            int port;
            try
            {
                port = MeshListener.PortOf(url);
            }
            catch (FormatException)
            {
                continue;
            }

            if (port == plan.RelayPort)
            {
                failures.Add($"Yanki:Push:Relay:Port {plan.RelayPort.ToString(CultureInfo.InvariantCulture)} is also a client port ({url}); the relay needs a port of its own.");
            }
        }

        if (plan.MeshListener && plan.MeshPort == plan.RelayPort)
        {
            failures.Add($"Yanki:Push:Relay:Port {plan.RelayPort.ToString(CultureInfo.InvariantCulture)} is also the mesh port; the relay needs a port of its own.");
        }
    }

    private void ValidateIdentity(PushRelayOptions relay, List<string> failures)
    {
        ClusterOptions mesh;
        try
        {
            mesh = cluster.Value;
        }
        catch (OptionsValidationException)
        {
            return;
        }

        var peerPins = new HashSet<string>(
            mesh.AllowedPeerThumbprints.Select(static t => ValidateServerOptions.NormalizeThumbprint(t ?? string.Empty)),
            StringComparer.OrdinalIgnoreCase);
        bool sharedPin = (relay.AllowedThumbprints ?? [])
            .Select(static t => ValidateServerOptions.NormalizeThumbprint(t ?? string.Empty))
            .Any(t => t.Length > 0 && peerPins.Contains(t));
        bool sharedSubject = (relay.AllowedSubjects ?? [])
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .Any(s => mesh.AllowedPeerSubjects.Any(p => !string.IsNullOrWhiteSpace(p) && MeshPeerCertificatePolicy.SameSubject(s, p)));
        if (sharedPin || sharedSubject)
        {
            failures.Add(
                "The push relay's identity (Yanki:Push:Relay:AllowedThumbprints/AllowedSubjects) is also on the mesh's allow-list " +
                "(Yanki:Cluster:AllowedPeerThumbprints/AllowedPeerSubjects). The relay is never a mesh peer: give it a certificate of its own.");
        }
    }
}

/// <summary>The host's relay log lines (5660–5679).</summary>
internal static partial class PushRelayHostLog
{
    /// <summary>5660: what the node is as far as the relay goes, once per start (Information).</summary>
    public const int ModeId = YankiLogEventIds.PushRelayFirst + 60;

    /// <summary>5661: the relay port refused a dialling node's certificate in the TLS handshake (Warning).</summary>
    public const int ClientRefusedId = YankiLogEventIds.PushRelayFirst + 61;

    [LoggerMessage(EventId = ModeId, Level = LogLevel.Information, Message = "Push relay: {Mode}.")]
    public static partial void Mode(ILogger logger, string mode);

    [LoggerMessage(EventId = ClientRefusedId, Level = LogLevel.Warning,
        Message = "The push relay port refused a dialling node's certificate: {Verdict} (thumbprint {Thumbprint}). Only the inner nodes of Yanki:Push:Relay:AllowedClientThumbprints and AllowedClientSubjects are served.")]
    public static partial void ClientRefused(ILogger logger, MeshPeerVerdict verdict, string thumbprint);
}
