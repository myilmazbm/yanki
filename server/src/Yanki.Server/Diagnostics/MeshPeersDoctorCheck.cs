using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Authentication;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Realtime.Cluster;
using Yanki.Server.Hosting;

namespace Yanki.Server.Diagnostics;

/// <summary>
/// <c>mesh-peers</c>: on an api node, dials the mesh port of every other api or search node (the nodes it dials:
/// broadcast links and search requests) that is alive in <c>cluster_nodes</c> with a mesh port (a row with port 0 is a
/// node without the mesh listener: not a peer, not counted), with this node's mesh certificate, and completes a mutual TLS handshake and one HTTP/2 request. A peer passes
/// when both sides accept each other (K4: both directions verify); the request itself is answered with 404
/// by the peer's port gate and opens no mesh stream.
/// </summary>
internal sealed class MeshPeersDoctorCheck(
    HostingPlan plan,
    IOptions<ClusterOptions> cluster,
    IServiceProvider services,
    INodeInfo node,
    ILoggerFactory loggers) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "mesh-peers";

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check reports every failure as a row and never throws.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!plan.MeshListener)
        {
            return DoctorResult.Ok("Not a mesh node.");
        }

        if (!plan.JoinsBroadcast)
        {
            return DoctorResult.Ok("A search-only node: api nodes dial its mesh port; it dials none.");
        }

        var options = cluster.Value;
        IReadOnlyList<ClusterNodeInfo> alive;
        try
        {
            alive = await services.GetRequiredService<IClusterNodeRegistry>()
                .ListAliveAsync(options.NodeAliveWindow, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DoctorResult.Error($"Cannot read cluster_nodes: {ex.GetType().Name}. See the 'sql' row.");
        }

        var peers = alive
            .Where(peer => (peer.Roles & (NodeRole.Api | NodeRole.Search)) != NodeRole.None && peer.GrpcPort > 0 && !IsThisMachine(peer))
            .ToList();
        if (peers.Count == 0)
        {
            return DoctorResult.Warning("No other api or search node with a mesh listener is alive in cluster_nodes; nothing to dial.");
        }

        using var mesh = new MeshCertificate(cluster);
        System.Security.Cryptography.X509Certificates.X509Certificate2 certificate;
        try
        {
            certificate = mesh.Certificate;
        }
        catch (YankiStartupException ex)
        {
            return DoctorResult.Error($"Cannot load the mesh certificate: {ex.Message}");
        }

        var policy = services.GetRequiredService<MeshPeerCertificatePolicy>();
        var logger = loggers.CreateLogger(typeof(MeshPeersDoctorCheck).FullName!);
        var timeout = TimeSpan.FromMilliseconds(options.ConnectTimeoutMs);

        var results = await Task.WhenAll(peers.Select(peer => ProbeAsync(peer, certificate, policy, logger, timeout, cancellationToken)));

        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (peer, outcome, _) in results)
        {
            details[string.Create(CultureInfo.InvariantCulture, $"{peer.NodeId} ({peer.HostName}:{peer.GrpcPort})")] = outcome;
        }

        var failed = results.Count(result => !result.Ok);
        return failed == 0
            ? DoctorResult.Ok(string.Create(CultureInfo.InvariantCulture, $"Mutual TLS with all {results.Length} alive peer(s)."), details)
            : DoctorResult.Error(string.Create(CultureInfo.InvariantCulture, $"{failed} of {results.Length} alive peer(s) cannot be reached with mutual TLS."), details);
    }

    private bool IsThisMachine(ClusterNodeInfo peer) =>
        string.Equals(peer.NodeId, node.NodeId, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(peer.HostName, node.HostName, StringComparison.OrdinalIgnoreCase) ||
        peer.HostName.StartsWith(node.HostName + ".", StringComparison.OrdinalIgnoreCase);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Every failure of one probe is that peer's row.")]
    private static async Task<(ClusterNodeInfo Peer, string Outcome, bool Ok)> ProbeAsync(
        ClusterNodeInfo peer,
        System.Security.Cryptography.X509Certificates.X509Certificate2 certificate,
        MeshPeerCertificatePolicy policy,
        ILogger logger,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = timeout,
            SslOptions = policy.CreateClientOptions(certificate, logger),
        };
        using var client = new HttpClient(handler)
        {
            Timeout = timeout,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        var started = Stopwatch.GetTimestamp();
        try
        {
            var uri = new UriBuilder(Uri.UriSchemeHttps, peer.HostName, peer.GrpcPort, "/").Uri;
            using var response = await client.GetAsync(uri, cancellationToken);
            var elapsed = Stopwatch.GetElapsedTime(started);
            return (peer, string.Create(CultureInfo.InvariantCulture, $"ok, {elapsed.TotalMilliseconds:0} ms"), true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (peer, Describe(ex), false);
        }
    }

    private static string Describe(Exception ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case AuthenticationException:
                    return "TLS handshake failed: the peer's certificate is not on this node's allow-list, or the chain or usage does not validate";
                case System.Net.Sockets.SocketException socket:
                    return $"cannot connect ({socket.SocketErrorCode})";
                case TaskCanceledException or TimeoutException:
                    return "timed out";
                case HttpProtocolException or IOException:
                    return "the peer closed the connection: it probably refused this node's certificate";
            }
        }

        return ex.GetType().Name;
    }
}
