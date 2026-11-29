using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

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
/// startup validation, by Kestrel when it binds the mesh port, and by the dialler's TLS options. A renewed
/// certificate is picked up on restart.
/// </summary>
internal sealed class MeshCertificate : IDisposable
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
/// only, a client certificate required and judged by <see cref="MeshPeerCertificatePolicy"/>. The gRPC
/// service is served on this endpoint only, and this endpoint serves nothing else (<see cref="GatePorts"/>).
/// </summary>
internal static partial class MeshListener
{
    /// <summary>
    /// DI key of a <c>Func&lt;SslClientAuthenticationOptions&gt;</c> for the mesh dialler: this node's
    /// certificate as client certificate, HTTP/2 by ALPN, and the listening peer judged by the same allow-list
    /// as <see cref="MeshCertificatePurpose.Server"/>. Each call returns a new instance.
    /// </summary>
    public const string ClientTlsKey = "Yanki.Mesh";

    /// <summary>Registers the mesh certificate, the peer policy and the dialler's TLS options.</summary>
    public static void AddServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<MeshCertificate>();
        services.AddSingleton(static sp => new MeshPeerCertificatePolicy(
            sp.GetRequiredService<IOptions<ClusterOptions>>().Value,
            sp.GetRequiredService<TimeProvider>()));
        services.AddKeyedSingleton<Func<SslClientAuthenticationOptions>>(ClientTlsKey, static (sp, _) =>
        {
            var certificate = sp.GetRequiredService<MeshCertificate>();
            var policy = sp.GetRequiredService<MeshPeerCertificatePolicy>();
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MeshListener).FullName!);
            return () => CreateClientOptions(certificate.Certificate, policy, logger);
        });
    }

    /// <summary>TLS options for dialling a peer's mesh port.</summary>
    public static SslClientAuthenticationOptions CreateClientOptions(
        X509Certificate2 certificate,
        MeshPeerCertificatePolicy policy,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(logger);

        return new SslClientAuthenticationOptions
        {
            ClientCertificates = [certificate],
            ApplicationProtocols = [SslApplicationProtocol.Http2],
            CertificateRevocationCheckMode = X509RevocationMode.Online,
            RemoteCertificateValidationCallback = (_, peer, chain, errors) =>
                Judge(policy, logger, peer as X509Certificate2, chain, errors, MeshCertificatePurpose.Server),
        };
    }

    /// <summary>
    /// Binds the client urls and the mesh port. Used instead of <c>UseUrls</c> on a mesh node, because
    /// Kestrel ignores <c>UseUrls</c> once one endpoint is configured in code.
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

        var certificate = services.GetRequiredService<MeshCertificate>();
        var policy = services.GetRequiredService<MeshPeerCertificatePolicy>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(MeshListener).FullName!);

        kestrel.ListenAnyIP(plan.MeshPort, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new HttpsConnectionAdapterOptions
            {
                ServerCertificate = certificate.Certificate,
                ClientCertificateMode = ClientCertificateMode.RequireCertificate,
                CheckCertificateRevocation = true,
                ClientCertificateValidation = (peer, chain, errors) =>
                    Judge(policy, logger, peer, chain, errors, MeshCertificatePurpose.Client),
            });
        });
    }

    /// <summary>
    /// Refuses (404) a mesh endpoint reached on any port but the mesh port, and anything but a mesh endpoint
    /// reached on the mesh port. The local port of the connection decides, never the Host header.
    /// </summary>
    public static void GatePorts(IApplicationBuilder app, HostingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(plan);

        app.Use(async (context, next) =>
        {
            var onMeshPort = plan.MeshListener && context.Connection.LocalPort == plan.MeshPort;
            var meshEndpoint = context.GetEndpoint()?.Metadata.GetMetadata<MeshEndpointMetadata>() is not null;
            if (onMeshPort != meshEndpoint)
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
                // ConfigureHttpsDefaults supplies the server certificate (Yanki:Server:Certificate).
                listen.UseHttps();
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

    private static bool Judge(
        MeshPeerCertificatePolicy policy,
        ILogger logger,
        X509Certificate2? peer,
        X509Chain? chain,
        SslPolicyErrors errors,
        MeshCertificatePurpose purpose)
    {
        var verdict = policy.Evaluate(peer, chain, errors, purpose);
        if (MeshPeerCertificatePolicy.IsAccepted(verdict))
        {
            return true;
        }

        // The thumbprint identifies the certificate an operator has to look at; the certificate itself is
        // never logged.
        LogPeerRefused(logger, purpose, verdict, peer?.Thumbprint ?? "-");
        return false;
    }

    [LoggerMessage(EventId = 2101, Level = LogLevel.Warning,
        Message = "Mesh TLS: refused the peer's certificate as {Purpose} ({Verdict}, thumbprint {Thumbprint}).")]
    private static partial void LogPeerRefused(ILogger logger, MeshCertificatePurpose purpose, MeshPeerVerdict verdict, string thumbprint);
}
