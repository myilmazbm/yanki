using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;

namespace Yanki.Realtime.Cluster;

/// <summary>Which side of the TLS handshake a peer certificate was presented on.</summary>
public enum MeshPeerRole
{
    /// <summary>The peer dialed this node (its certificate must allow client authentication).</summary>
    Client = 0,

    /// <summary>This node dialed the peer (its certificate must allow server authentication).</summary>
    Server = 1,
}

/// <summary>Why a peer certificate was refused (closed set; logged, never the certificate itself).</summary>
public enum MeshPeerRefusal
{
    /// <summary>Accepted.</summary>
    None = 0,

    /// <summary>No certificate was presented.</summary>
    NoCertificate = 1,

    /// <summary>Outside its validity period.</summary>
    NotValidNow = 2,

    /// <summary>The enhanced key usage does not allow this side of the handshake.</summary>
    KeyUsage = 3,

    /// <summary>On the subject list, but its chain does not validate.</summary>
    Chain = 4,

    /// <summary>Neither its thumbprint nor its subject is on a list.</summary>
    NotListed = 5,
}

/// <summary>
/// The mesh's peer identity rule (K4; docs/cluster.md "Kimlik"). Identity comes from the transport only: a peer is
/// accepted when its certificate is within its validity period, its enhanced key usage (when present) allows the
/// side it was presented on, and either its SHA-1 thumbprint is on <c>Yanki:Cluster:AllowedPeerThumbprints</c>
/// (pinning: no chain needed) or its exact subject is on <c>Yanki:Cluster:AllowedPeerSubjects</c> and its chain
/// validates for that usage, revocation included. Both lists come from local configuration, never from SQL.
/// </summary>
/// <remarks>
/// The mesh applies this rule itself to every stream it accepts (before reading a frame) and to every peer it dials
/// (in the TLS handshake). A host may call it from the mesh listener's <c>ClientCertificateValidation</c> as well,
/// so a refused peer fails at the TLS layer already; the listener must not apply a stricter default chain policy,
/// or pinned self-signed certificates never reach this check.
/// </remarks>
public sealed class MeshPeerVerifier
{
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    private readonly HashSet<string> _thumbprints;
    private readonly HashSet<string> _subjects;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the verifier from the mesh options.</summary>
    public MeshPeerVerifier(IOptions<ClusterOptions> options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ClusterOptions value = options.Value;
        _thumbprints = new HashSet<string>(
            value.AllowedPeerThumbprints.Select(static t => ValidateServerOptions.NormalizeThumbprint(t ?? string.Empty)),
            StringComparer.OrdinalIgnoreCase);
        _subjects = new HashSet<string>(
            value.AllowedPeerSubjects.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
        _timeProvider = timeProvider;
    }

    /// <summary>Applies the rule; true when the peer is accepted.</summary>
    public bool IsAllowed(X509Certificate2? certificate, MeshPeerRole role) =>
        Check(certificate, role) == MeshPeerRefusal.None;

    /// <summary>Applies the rule and says why a certificate was refused.</summary>
    public MeshPeerRefusal Check(X509Certificate2? certificate, MeshPeerRole role)
    {
        if (certificate is null)
        {
            return MeshPeerRefusal.NoCertificate;
        }

        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            return MeshPeerRefusal.NotValidNow;
        }

        string usage = role == MeshPeerRole.Client ? ClientAuthOid : ServerAuthOid;
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (extension is X509EnhancedKeyUsageExtension eku && !HasUsage(eku, usage))
            {
                return MeshPeerRefusal.KeyUsage;
            }
        }

        if (_thumbprints.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA1)))
        {
            return MeshPeerRefusal.None;
        }

        if (!_subjects.Contains(certificate.Subject))
        {
            return MeshPeerRefusal.NotListed;
        }

        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(5);
        chain.ChainPolicy.VerificationTime = now;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(usage));
        return chain.Build(certificate) ? MeshPeerRefusal.None : MeshPeerRefusal.Chain;
    }

    private static bool HasUsage(X509EnhancedKeyUsageExtension eku, string usage)
    {
        foreach (Oid oid in eku.EnhancedKeyUsages)
        {
            if (string.Equals(oid.Value, usage, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
