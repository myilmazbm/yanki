using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Realtime.Cluster;

namespace Yanki.Server.Hosting;

/// <summary>Marks the endpoints that are served on the mesh port, and only there.</summary>
internal sealed class MeshEndpointMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly MeshEndpointMetadata Instance = new();

    private MeshEndpointMetadata()
    {
    }
}

/// <summary>
/// This node's mesh certificate (<c>Yanki:Cluster:Certificate</c>), loaded once on first use: by the
/// startup validation, by Kestrel when it binds the mesh port, and by the mesh's dialler through
/// <see cref="IMeshCertificateProvider"/>, so both directions present the one certificate this resolution
/// loaded. A renewed certificate is picked up on restart.
/// </summary>
internal sealed class MeshCertificate : IMeshCertificateProvider, IDisposable
{
    /// <summary>Configuration path of the mesh certificate, used in messages.</summary>
    public const string Section = ClusterOptions.SectionName + ":Certificate";

    private readonly Lazy<CertificateResolution> _resolution;

    public MeshCertificate(IOptions<ClusterOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _resolution = new Lazy<CertificateResolution>(
            () => CertificateResolver.Resolve(options.Value.Certificate, Section),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The certificate; throws <see cref="YankiStartupException"/> when it cannot be loaded.</summary>
    public X509Certificate2 Certificate =>
        _resolution.Value.Certificate ?? throw new YankiStartupException(
            $"{Section} must be a Store or Pfx certificate; the mesh never runs on the development certificate.");

    /// <summary>Safe one-line description (subject, thumbprint, expiry).</summary>
    public string Description => _resolution.Value.Description;

    /// <inheritdoc />
    public X509Certificate2 GetCertificate() => Certificate;

    public void Dispose()
    {
        if (_resolution.IsValueCreated)
        {
            _resolution.Value.Certificate?.Dispose();
        }
    }
}

/// <summary>
/// The mesh port (decision K4, plan T9): a Kestrel endpoint separate from the client port, HTTP/2 over TLS
/// only, a client certificate required and judged by <see cref="MeshPeerCertificatePolicy"/>, the same
/// policy the mesh applies to the peers it dials. The gRPC service is served on this endpoint only, and this
/// endpoint serves nothing else (<see cref="GatePorts"/>).
/// </summary>
internal static class MeshListener
{
    /// <summary>
    /// Registers the mesh certificate and hands it to the mesh as its <see cref="IMeshCertificateProvider"/>
    /// (the peer policy itself is the realtime module's registration).
    /// </summary>
    public static void AddServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<MeshCertificate>();
        services.AddSingleton<IMeshCertificateProvider>(static sp => sp.GetRequiredService<MeshCertificate>());
    }

    /// <summary>
    /// Binds the client urls, the mesh port and (M5) the push relay's port (<see cref="PushRelayHosting.Bind"/>). Used
    /// instead of <c>UseUrls</c> on a node with either listener (<see cref="HostingPlan.BindsInCode"/>), because Kestrel
    /// ignores <c>UseUrls</c> once one endpoint is configured in code.
    /// </summary>
    public static void Bind(KestrelServerOptions kestrel, HostingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        ArgumentNullException.ThrowIfNull(plan);

        var services = kestrel.ApplicationServices;
        var server = services.GetRequiredService<IOptions<ServerOptions>>().Value;
        foreach (var url in server.Urls)
        {
            BindClientUrl(kestrel, url);
        }

        if (plan.RelayListener)
        {
            PushRelayHosting.Bind(kestrel, plan);
        }

        if (!plan.MeshListener)
        {
            return;
        }

        var certificate = services.GetRequiredService<MeshCertificate>();
        var policy = services.GetRequiredService<MeshPeerCertificatePolicy>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MeshListener).FullName!);

        // Reading the options validates them: a refused Yanki:Cluster:MeshListenAddress stops here with its message,
        // never falls back to every address.
        var address = MeshAddress(services.GetRequiredService<IOptions<ClusterOptions>>().Value);
        if (address is not null)
        {
            RequireOnThisMachine(address, MachineAddresses());
        }

        void Configure(ListenOptions listen)
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = certificate.Certificate,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                CheckCertificateRevocation = true,
                ClientCertificateValidation = (peer, chain, errors) =>
                    policy.Accept(peer, chain, errors, MeshCertificatePurpose.Client, logger),
            });
        }

        if (address is null)
        {
            kestrel.ListenAnyIP(plan.MeshPort, Configure);
        }
        else
        {
            kestrel.Listen(address, plan.MeshPort, Configure);
        }
    }

    /// <summary>
    /// The address the mesh port binds: <c>Yanki:Cluster:MeshListenAddress</c>, or null for every address of the
    /// machine (the default).
    /// </summary>
    /// <param name="cluster">Validated cluster options.</param>
    public static IPAddress? MeshAddress(ClusterOptions cluster)
    {
        ArgumentNullException.ThrowIfNull(cluster);

        return ClusterOptions.TryParseMeshListenAddress(cluster.MeshListenAddress, out var address, out var error)
            ? address
            : throw new YankiStartupException(error!);
    }

    /// <summary>
    /// Refuses a <c>Yanki:Cluster:MeshListenAddress</c> that no network interface of this machine holds (a typo, a
    /// changed network card) with the setting's name, before Kestrel would fail on it with a socket error that names
    /// nothing. A loopback address is always on the machine.
    /// </summary>
    /// <param name="address">The configured address.</param>
    /// <param name="machineAddresses">The unicast addresses of this machine's network interfaces.</param>
    public static void RequireOnThisMachine(IPAddress address, IEnumerable<IPAddress> machineAddresses)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(machineAddresses);

        if (IPAddress.IsLoopback(address) || machineAddresses.Any(address.Equals))
        {
            return;
        }

        throw new YankiStartupException(
            $"{ClusterOptions.SectionName}:{nameof(ClusterOptions.MeshListenAddress)} '{address}' is not an address of this machine: " +
            "give an IP address one of its network cards holds (ipconfig lists them), or leave it unset to listen on every address.");
    }

    /// <summary>The unicast addresses of this machine's network interfaces (also read by <c>yanki doctor</c>).</summary>
    public static IEnumerable<IPAddress> MachineAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(static card => card.GetIPProperties().UnicastAddresses)
            .Select(static unicast => unicast.Address);

    /// <summary>
    /// The endpoints this node would bind beyond loopback, one readable line each (<c>mesh port 9443 on every
    /// address</c>): every client url whose host is not <c>localhost</c> or a loopback address, and the mesh port
    /// unless <c>Yanki:Cluster:MeshListenAddress</c> is a loopback address. Empty when the node listens on loopback
    /// only. The same reading of an address as <see cref="Bind"/> and Kestrel's own binder; the development
    /// machine's test hosts refuse to start on anything but an empty list, because Windows Firewall asks about every
    /// new program path that listens beyond loopback.
    /// </summary>
    /// <param name="urls">The client urls (<c>Yanki:Server:Urls</c> after <c>--urls</c>).</param>
    /// <param name="plan">The hosting plan.</param>
    /// <param name="cluster">Validated cluster options.</param>
    /// <param name="push">The push options (M5: the relay port's listen address); null reads the relay port as listening on every address.</param>
    public static IReadOnlyList<string> EndpointsBeyondLoopback(IEnumerable<string> urls, HostingPlan plan, ClusterOptions cluster, PushOptions? push = null)
    {
        ArgumentNullException.ThrowIfNull(urls);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(cluster);

        var beyond = new List<string>();
        foreach (var url in urls)
        {
            if (!IsLoopbackUrl(url))
            {
                beyond.Add($"client url '{url}'");
            }
        }

        if (plan.MeshListener)
        {
            var address = MeshAddress(cluster);
            if (address is null || !IPAddress.IsLoopback(address))
            {
                beyond.Add(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"mesh port {plan.MeshPort} on {address?.ToString() ?? "every address"}"));
            }
        }

        if (plan.RelayListener)
        {
            var address = push is null ? null : PushRelayHosting.ListenAddress(push);
            if (address is null || !IPAddress.IsLoopback(address))
            {
                beyond.Add(string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"push relay port {plan.RelayPort} on {address?.ToString() ?? "every address"}"));
            }
        }

        return beyond;
    }

    /// <summary>
    /// True when a url or a bound address Kestrel reports (<c>http://127.0.0.1:5000</c>, <c>http://[::]:9443</c>)
    /// listens on loopback only: <c>localhost</c> or a loopback address. A unix socket is local too.
    /// </summary>
    /// <param name="url">The url or address.</param>
    public static bool IsLoopbackUrl(string url)
    {
        ArgumentNullException.ThrowIfNull(url);

        var address = BindingAddress.Parse(url);
        if (address.IsUnixPipe)
        {
            return true;
        }

        return string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <summary>
    /// Refuses (404) a mesh endpoint reached on any port but the mesh port, and anything but a mesh endpoint
    /// reached on the mesh port; the same for the push relay's port and its endpoint (M5): the relay port serves the
    /// relay's service only, and the mesh port never serves it. The local port of the connection decides, never the Host
    /// header.
    /// </summary>
    public static void GatePorts(IApplicationBuilder app, HostingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(plan);

        app.Use(async (context, next) =>
        {
            var port = context.Connection.LocalPort;
            var metadata = context.GetEndpoint()?.Metadata;
            var onMeshPort = plan.MeshListener && port == plan.MeshPort;
            var meshEndpoint = metadata?.GetMetadata<MeshEndpointMetadata>() is not null;
            var onRelayPort = plan.RelayListener && port == plan.RelayPort;
            var relayEndpoint = metadata?.GetMetadata<RelayEndpointMetadata>() is not null;
            if (onMeshPort != meshEndpoint || onRelayPort != relayEndpoint)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });
    }

    /// <summary>The port of a client url as Kestrel reads it (the scheme's default when omitted).</summary>
    public static int PortOf(string url) => BindingAddress.Parse(url).Port;

    private static void BindClientUrl(KestrelServerOptions kestrel, string url)
    {
        // The same reading of an address as Kestrel's own binder: localhost is both loopbacks, an IP
        // address is that address, anything else ('+', '*', a host name) is every address.
        var address = BindingAddress.Parse(url);
        if (address.IsUnixPipe || !string.IsNullOrEmpty(address.PathBase))
        {
            throw new YankiStartupException($"Yanki:Server:Urls entry '{url}' is not supported on a mesh node (no unix socket, no path).");
        }

        var https = string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        void Configure(ListenOptions listen)
        {
            if (https)
            {
                // ConfigureHttpsDefaults supplies the server certificate (Yanki:Server:Certificate); on DevCert Kestrel
                // looks for the development certificate itself and throws when it finds none it accepts.
                // ValidateStartup refuses a missing or expired one first; this keeps any other refusal of Kestrel's
                // to the setting's name too.
                try
                {
                    listen.UseHttps();
                }
                catch (InvalidOperationException ex)
                {
                    throw new YankiStartupException(
                        $"Yanki:Server:Urls entry '{url}' needs a server certificate and Kestrel found none it can use " +
                        $"({ex.Message}). Configure {CertificateResolver.ServerSection} as a Store or Pfx certificate.",
                        ex);
                }
            }
        }

        if (string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            kestrel.ListenLocalhost(address.Port, Configure);
        }
        else if (IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip))
        {
            kestrel.Listen(ip, address.Port, Configure);
        }
        else
        {
            kestrel.ListenAnyIP(address.Port, Configure);
        }
    }
}
