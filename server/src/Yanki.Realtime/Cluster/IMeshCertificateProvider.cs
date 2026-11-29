using System.Security.Cryptography.X509Certificates;

namespace Yanki.Realtime.Cluster;

/// <summary>
/// The certificate this node presents when it dials a peer (K4, mutual TLS; <c>Yanki:Cluster:Certificate</c>). The
/// listener side is configured on the mesh Kestrel endpoint by the host; the dialing side is the mesh's own
/// <c>SocketsHttpHandler</c> and takes the certificate from here. The host registers it from the same resolution it
/// uses for the listener, so both directions present one certificate.
/// </summary>
/// <remarks>
/// Called for every new peer channel, so a renewed certificate is picked up at the next dial. The returned instance
/// stays owned by the provider (the mesh never disposes it) and must carry its private key. When the mesh is enabled
/// and no provider is registered, the mesh refuses to start.
/// </remarks>
public interface IMeshCertificateProvider
{
    /// <summary>The certificate with its private key.</summary>
    X509Certificate2 GetCertificate();
}
