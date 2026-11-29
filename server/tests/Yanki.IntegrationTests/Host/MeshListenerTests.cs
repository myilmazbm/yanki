using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Decision K4 on real Kestrel endpoints: the mesh gRPC service answers on the mesh port only, only over
/// mutual TLS with a peer on the allow-list, and the mesh port serves nothing else.
/// </summary>
public sealed class MeshListenerTests : IDisposable
{
    private const string MeshPath = "/yanki.cluster.v1.MeshService/Stream";

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "yanki-tests", "mesh-" + Guid.NewGuid().ToString("N"));

    private readonly string _passwordVariable = "YANKI_TEST_MESH_PFX_" + Guid.NewGuid().ToString("N");

    public MeshListenerTests() => Directory.CreateDirectory(_dataDirectory);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_passwordVariable, null);
        try
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task The_mesh_service_is_reachable_only_on_the_mesh_port_with_an_allowed_client_certificate()
    {
        using var nodeCertificate = RoleHost.CreateNodeCertificate("CN=node1.corp.example");
        using var peer = RoleHost.CreateNodeCertificate("CN=node2.corp.example");
        using var stranger = RoleHost.CreateNodeCertificate("CN=node3.corp.example");

        var password = Guid.NewGuid().ToString("N");
        var pfx = Path.Combine(_dataDirectory, "mesh.pfx");
        await File.WriteAllBytesAsync(pfx, nodeCertificate.Export(X509ContentType.Pfx, password));
        Environment.SetEnvironmentVariable(_passwordVariable, password);

        var meshPort = RoleHost.FreePort();
        await using var app = RoleHost.Build(
            "api",
            _dataDirectory,
            "Yanki:Cluster:Enabled=true",
            $"Yanki:Cluster:MeshPort={meshPort.ToString(CultureInfo.InvariantCulture)}",
            "Yanki:Cluster:Certificate:Source=Pfx",
            $"Yanki:Cluster:Certificate:PfxPath={pfx}",
            $"Yanki:Cluster:Certificate:PfxPasswordEnvVar={_passwordVariable}",
            $"Yanki:Cluster:AllowedPeerThumbprints:0={peer.Thumbprint}");
        await app.StartAsync();

        var client = RoleHost.ClientAddress(app);
        var mesh = new Uri($"https://localhost:{meshPort.ToString(CultureInfo.InvariantCulture)}");

        // The client port: the host's own endpoints answer, the mesh service does not exist there, not
        // even when the Host header names the mesh port.
        using (var plain = new HttpClient { BaseAddress = client })
        {
            using var health = await plain.GetAsync(new Uri("/healthz", UriKind.Relative));
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);

            using var onClientPort = await plain.SendAsync(GrpcRequest(new Uri(client, MeshPath)));
            Assert.Equal(HttpStatusCode.NotFound, onClientPort.StatusCode);

            using var spoofed = GrpcRequest(new Uri(client, MeshPath));
            spoofed.Headers.Host = $"localhost:{meshPort.ToString(CultureInfo.InvariantCulture)}";
            using var spoofedResponse = await plain.SendAsync(spoofed);
            Assert.Equal(HttpStatusCode.NotFound, spoofedResponse.StatusCode);
        }

        // The mesh port with the allowed peer: a gRPC answer from the mesh service; nothing else is served.
        using (var allowed = MeshClient(peer, nodeCertificate.Thumbprint))
        {
            using var response = await allowed.SendAsync(GrpcRequest(new Uri(mesh, MeshPath)), HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            _ = await response.Content.ReadAsByteArrayAsync();
            Assert.True(
                response.Headers.Contains("grpc-status") || response.TrailingHeaders.Contains("grpc-status"),
                "The mesh port did not answer with gRPC.");

            using var health = await allowed.GetAsync(new Uri(mesh, "/healthz"));
            Assert.Equal(HttpStatusCode.NotFound, health.StatusCode);
        }

        // A certificate that is not on the allow-list, and no certificate at all, never get a response.
        using (var refused = MeshClient(stranger, nodeCertificate.Thumbprint))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => refused.SendAsync(GrpcRequest(new Uri(mesh, MeshPath))));
        }

        using (var anonymous = MeshClient(certificate: null, nodeCertificate.Thumbprint))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => anonymous.SendAsync(GrpcRequest(new Uri(mesh, MeshPath))));
        }

        await app.StopAsync();
    }

    private static HttpRequestMessage GrpcRequest(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new ByteArrayContent([]),
            Version = uri.Scheme == Uri.UriSchemeHttps ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        request.Headers.TryAddWithoutValidation("TE", "trailers");
        return request;
    }

    private static HttpClient MeshClient(X509Certificate2? certificate, string serverThumbprint)
    {
        var handler = new SocketsHttpHandler();
        if (certificate is not null)
        {
            handler.SslOptions.ClientCertificates = [certificate];
        }

        // The node's certificate is self-signed: pinned by thumbprint, like a peer would.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) =>
            presented is not null && string.Equals(presented.GetCertHashString(), serverThumbprint, StringComparison.OrdinalIgnoreCase);
        return new HttpClient(handler, disposeHandler: true)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };
    }
}
