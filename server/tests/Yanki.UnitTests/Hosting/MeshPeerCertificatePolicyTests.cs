using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Time.Testing;
using Yanki.Core.Configuration;
using Yanki.Realtime.Cluster;

namespace Yanki.UnitTests.Hosting;

/// <summary>Decision K4: who may join the mesh. One test per rule a regression would silently break.</summary>
public sealed class MeshPeerCertificatePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_pin_accepts_a_self_signed_peer_but_never_waives_validity_or_usage()
    {
        using var pinned = Create("CN=node1.corp.example", ClientAndServer);
        using var unknown = Create("CN=node2.corp.example", ClientAndServer);
        using var serverOnly = Create("CN=node3.corp.example", [MeshPeerCertificatePolicy.ServerAuthenticationOid]);
        using var expired = Create("CN=node4.corp.example", ClientAndServer, notAfter: Now.AddDays(-1));

        var policy = Policy(thumbprints: [Spaced(pinned.Thumbprint), serverOnly.Thumbprint, expired.Thumbprint]);

        // A self-signed certificate has an untrusted root; the pin is the identity (the lab has no CA).
        Assert.Equal(MeshPeerVerdict.AcceptedByThumbprint, Evaluate(policy, pinned, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.AcceptedByThumbprint, Evaluate(policy, pinned, MeshCertificatePurpose.Server));
        Assert.Equal(MeshPeerVerdict.NotAllowed, Evaluate(policy, unknown, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.WrongUsage, Evaluate(policy, serverOnly, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.Expired, Evaluate(policy, expired, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.Missing, policy.Evaluate(null, null, SslPolicyErrors.RemoteCertificateNotAvailable, MeshCertificatePurpose.Client));
    }

    [Fact]
    public void A_subject_match_counts_only_with_a_trusted_chain()
    {
        using var named = Create("CN=node1.corp.example, O=Example", ClientAndServer);

        // Written differently from the certificate (spacing, case): the comparison is on the parsed name.
        var policy = Policy(subjects: ["cn=node1.corp.example,O=Example"]);

        // Self-signed: the name matches, but nothing vouches for it, so it is refused.
        Assert.Equal(MeshPeerVerdict.UntrustedChain, Evaluate(policy, named, MeshCertificatePurpose.Client));
        Assert.Equal(MeshPeerVerdict.NotAllowed, Evaluate(Policy(subjects: ["CN=node1.corp.example"]), named, MeshCertificatePurpose.Client));
    }

    private static readonly string[] ClientAndServer =
        [MeshPeerCertificatePolicy.ClientAuthenticationOid, MeshPeerCertificatePolicy.ServerAuthenticationOid];

    private static MeshPeerCertificatePolicy Policy(string[]? thumbprints = null, string[]? subjects = null) =>
        new(
            new ClusterOptions { AllowedPeerThumbprints = thumbprints ?? [], AllowedPeerSubjects = subjects ?? [] },
            new FakeTimeProvider(Now));

    private static MeshPeerVerdict Evaluate(MeshPeerCertificatePolicy policy, X509Certificate2 certificate, MeshCertificatePurpose purpose)
    {
        // The chain as the TLS layer would build it, without a network fetch.
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = Now.UtcDateTime;
        var errors = chain.Build(certificate) ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
        return policy.Evaluate(certificate, chain, errors, purpose);
    }

    private static string Spaced(string thumbprint) =>
        string.Join(' ', thumbprint.Chunk(2).Select(pair => new string(pair))).ToLowerInvariant();

    private static X509Certificate2 Create(string subject, string[] usages, DateTimeOffset? notAfter = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var oids = new OidCollection();
        foreach (var usage in usages)
        {
            oids.Add(new Oid(usage));
        }

        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(oids, critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));

        var end = notAfter ?? Now.AddDays(30);
        return request.CreateSelfSigned(end.AddDays(-60), end);
    }
}
