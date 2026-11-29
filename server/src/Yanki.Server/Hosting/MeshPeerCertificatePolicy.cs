using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Yanki.Core.Configuration;

namespace Yanki.Server.Hosting;

/// <summary>Which side of a mesh link a certificate authenticates.</summary>
internal enum MeshCertificatePurpose
{
    /// <summary>The peer dialled this node: its certificate must allow TLS client authentication.</summary>
    Client,

    /// <summary>This node dialled the peer: its certificate must allow TLS server authentication.</summary>
    Server,
}

/// <summary>Why a peer certificate was accepted or refused. Closed set: safe as a log value.</summary>
internal enum MeshPeerVerdict
{
    /// <summary>Accepted: its thumbprint is on <c>Yanki:Cluster:AllowedPeerThumbprints</c>.</summary>
    AcceptedByThumbprint,

    /// <summary>Accepted: its subject is on <c>Yanki:Cluster:AllowedPeerSubjects</c> and its chain is trusted.</summary>
    AcceptedBySubject,

    /// <summary>No certificate was presented.</summary>
    Missing,

    /// <summary>Outside its validity period.</summary>
    Expired,

    /// <summary>Its extended key usage does not name the purpose, or its key usage forbids TLS.</summary>
    WrongUsage,

    /// <summary>Neither its thumbprint nor its subject is on an allow-list.</summary>
    NotAllowed,

    /// <summary>The subject matched, but the chain does not validate (untrusted root, revoked, unknown revocation, ...).</summary>
    UntrustedChain,

    /// <summary>The thumbprint matched, but the chain reports a defect a pin does not excuse (revoked, bad signature, ...).</summary>
    InvalidChain,
}

/// <summary>
/// Decision K4 (docs/m2-plan.md): mutual TLS on the mesh port; a peer is recognised by an exact subject
/// name or a thumbprint from an allow-list in local configuration, never from SQL. Both directions use
/// this policy: the mesh listener for the dialling peer (<see cref="MeshCertificatePurpose.Client"/>) and
/// the dialler for the listening peer (<see cref="MeshCertificatePurpose.Server"/>).
/// </summary>
/// <remarks>
/// <para>Every certificate must be inside its validity period, carry an extended key usage that names
/// the purpose (a certificate without one is refused: K4 asks for a template made for client
/// authentication), and, when it has a key usage extension, allow a digital signature or key
/// encipherment.</para>
/// <para>A subject match is a name, so it counts only together with a chain that validates without any
/// error (trusted root, revocation known and good); the host name in the TLS layer is not used, because
/// <c>cluster_nodes</c> addresses are not identities (T9). A thumbprint is a pin of one certificate: it
/// does not need a trusted root (the lab has no CA), so only an untrusted or partial chain and an
/// unknown revocation status are excused; a revoked certificate, a broken signature or a chain that is
/// not valid for the usage are refused even when pinned.</para>
/// </remarks>
internal sealed class MeshPeerCertificatePolicy
{
    /// <summary>OID of the TLS client authentication extended key usage.</summary>
    public const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>OID of the TLS server authentication extended key usage.</summary>
    public const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>Chain conditions a thumbprint pin excuses: the root is not trusted here, or revocation cannot be checked.</summary>
    private const X509ChainStatusFlags PinExcused =
        X509ChainStatusFlags.UntrustedRoot |
        X509ChainStatusFlags.PartialChain |
        X509ChainStatusFlags.RevocationStatusUnknown |
        X509ChainStatusFlags.OfflineRevocation;

    private readonly HashSet<string> _thumbprints;
    private readonly HashSet<string> _subjects;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the policy from the allow-lists of <paramref name="options"/>.</summary>
    public MeshPeerCertificatePolicy(ClusterOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _timeProvider = timeProvider;
        _thumbprints = new HashSet<string>(
            options.AllowedPeerThumbprints
                .Select(value => ValidateServerOptions.NormalizeThumbprint(value ?? string.Empty))
                .Where(value => value.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        _subjects = new HashSet<string>(
            options.AllowedPeerSubjects
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(NormalizeSubject),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True for the two accepting verdicts.</summary>
    public static bool IsAccepted(MeshPeerVerdict verdict) =>
        verdict is MeshPeerVerdict.AcceptedByThumbprint or MeshPeerVerdict.AcceptedBySubject;

    /// <summary>Judges the certificate a peer presented in a TLS handshake.</summary>
    /// <param name="certificate">The peer certificate, or null when none was sent.</param>
    /// <param name="chain">The chain the TLS layer built, or null to build one here.</param>
    /// <param name="errors">The TLS layer's verdict; only the chain part is used, never the name check.</param>
    /// <param name="purpose">The role the peer plays on this link.</param>
    /// <returns>The verdict.</returns>
    public MeshPeerVerdict Evaluate(
        X509Certificate2? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        MeshCertificatePurpose purpose)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return MeshPeerVerdict.Missing;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            return MeshPeerVerdict.Expired;
        }

        if (!HasUsage(certificate, purpose))
        {
            return MeshPeerVerdict.WrongUsage;
        }

        var pinned = _thumbprints.Contains(certificate.Thumbprint);
        var named = !pinned && _subjects.Contains(NormalizeSubject(certificate.Subject));
        if (!pinned && !named)
        {
            return MeshPeerVerdict.NotAllowed;
        }

        var status = ChainStatus(certificate, chain, purpose);
        if (pinned)
        {
            return (status & ~PinExcused) == X509ChainStatusFlags.NoError
                ? MeshPeerVerdict.AcceptedByThumbprint
                : MeshPeerVerdict.InvalidChain;
        }

        return status == X509ChainStatusFlags.NoError && (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0
            ? MeshPeerVerdict.AcceptedBySubject
            : MeshPeerVerdict.UntrustedChain;
    }

    /// <summary>
    /// True when <paramref name="certificate"/> names <paramref name="purpose"/> in its extended key usage
    /// and its key usage (if present) allows a TLS handshake. Also used for this node's own certificate.
    /// </summary>
    public static bool HasUsage(X509Certificate2 certificate, MeshCertificatePurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(certificate);

        var wanted = purpose == MeshCertificatePurpose.Client ? ClientAuthenticationOid : ServerAuthenticationOid;
        var hasEku = false;
        foreach (var extension in certificate.Extensions)
        {
            switch (extension)
            {
                case X509EnhancedKeyUsageExtension eku:
                    if (!eku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>()
                        .Any(oid => string.Equals(oid.Value, wanted, StringComparison.Ordinal)))
                    {
                        return false;
                    }

                    hasEku = true;
                    break;

                case X509KeyUsageExtension ku:
                    if ((ku.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment)) == 0)
                    {
                        return false;
                    }

                    break;
            }
        }

        return hasEku;
    }

    /// <summary>
    /// Canonical form of a distinguished name for comparison: encoded and decoded again, so spacing and the
    /// case of attribute names do not matter (the constructor alone keeps the string as written).
    /// </summary>
    private static string NormalizeSubject(string subject)
    {
        try
        {
            return new X500DistinguishedName(new X500DistinguishedName(subject.Trim()).RawData).Name;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // An entry the platform cannot parse can never equal a real certificate subject.
            return "\0" + subject;
        }
    }

    private static X509ChainStatusFlags ChainStatus(X509Certificate2 certificate, X509Chain? chain, MeshCertificatePurpose purpose)
    {
        if (chain is not null && chain.ChainElements.Count > 0)
        {
            return Flags(chain);
        }

        // No chain from the TLS layer: build one with the same policy the layer would use.
        using var built = new X509Chain();
        built.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        built.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        built.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid(
            purpose == MeshCertificatePurpose.Client ? ClientAuthenticationOid : ServerAuthenticationOid));
        built.Build(certificate);
        return Flags(built);
    }

    private static X509ChainStatusFlags Flags(X509Chain chain)
    {
        var flags = X509ChainStatusFlags.NoError;
        foreach (var status in chain.ChainStatus)
        {
            flags |= status.Status;
        }

        foreach (var element in chain.ChainElements)
        {
            foreach (var status in element.ChainElementStatus)
            {
                flags |= status.Status;
            }
        }

        return flags;
    }
}
