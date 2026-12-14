using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Yanki.Core.Configuration;

namespace Yanki.Realtime.Cluster;

/// <summary>Which side of a mesh link a certificate authenticates.</summary>
public enum MeshCertificatePurpose
{
    /// <summary>The peer dialled this node: its certificate must allow TLS client authentication.</summary>
    Client = 0,

    /// <summary>This node dialled the peer: its certificate must allow TLS server authentication.</summary>
    Server = 1,
}

/// <summary>Why a peer certificate was accepted or refused. Closed set: safe as a log value.</summary>
public enum MeshPeerVerdict
{
    /// <summary>Accepted: its thumbprint is on <c>Yanki:Cluster:AllowedPeerThumbprints</c>.</summary>
    AcceptedByThumbprint = 0,

    /// <summary>Accepted: its subject is on <c>Yanki:Cluster:AllowedPeerSubjects</c> and its chain is trusted.</summary>
    AcceptedBySubject = 1,

    /// <summary>No certificate was presented.</summary>
    Missing = 2,

    /// <summary>Outside its validity period.</summary>
    Expired = 3,

    /// <summary>Its extended key usage does not name the purpose (or is absent), or its key usage forbids TLS.</summary>
    WrongUsage = 4,

    /// <summary>Neither its thumbprint nor its subject is on an allow-list.</summary>
    NotAllowed = 5,

    /// <summary>The subject matched, but the chain does not validate without any error (untrusted root, revoked, unknown revocation, ...).</summary>
    UntrustedChain = 6,

    /// <summary>The thumbprint matched, but the chain reports a defect a pin does not excuse (revoked, bad signature, ...).</summary>
    InvalidChain = 7,

    /// <summary>
    /// The push relay's identity (M5, T15 c: <c>Yanki:Push:Relay:AllowedThumbprints</c> or <c>AllowedSubjects</c> of this
    /// node's configuration): recognised for the relay connection only, never as a mesh peer, whatever the mesh's own
    /// allow-lists say.
    /// </summary>
    RelayIdentity = 8,
}

/// <summary>A list of certificate identities: SHA-1 thumbprints (pins) and full subjects.</summary>
/// <param name="Thumbprints">Thumbprints, any separators.</param>
/// <param name="Subjects">Full distinguished names.</param>
public sealed record PeerIdentityList(IReadOnlyList<string> Thumbprints, IReadOnlyList<string> Subjects);

/// <summary>
/// The one mesh certificate policy (decision K4, docs/configuration.md "Karşılıklı TLS (K4)", docs/cluster.md
/// "Kimlik"): mutual TLS on the mesh port; a peer is recognised by an exact subject name or a thumbprint from an
/// allow-list in local configuration, never from SQL. Both directions use this class: the mesh listener's
/// client-certificate callback and the mesh's own check of every accepted stream judge the dialling peer
/// (<see cref="MeshCertificatePurpose.Client"/>); the dialler judges the listening peer in its TLS handshake
/// (<see cref="MeshCertificatePurpose.Server"/>, <see cref="CreateClientOptions"/>). Nothing in a mesh frame,
/// <c>NodeHello</c> included, is identity.
/// </summary>
/// <remarks>
/// <para>Every certificate must be inside its validity period, carry an extended key usage that names the purpose
/// (a certificate without one is refused: K4 asks for a template made for client authentication), and, when it has
/// a key usage extension, allow a digital signature or key encipherment. A pin never waives these.</para>
/// <para>A subject match is a name, so it counts only together with a chain that validates without any error
/// (trusted root, revocation known and good); the host name in the TLS layer is not used, because
/// <c>cluster_nodes</c> addresses are not identities (T9). A thumbprint is a pin of one certificate: it needs no
/// trusted root (a lab without a CA), so only an untrusted root, a partial chain and an unknown or offline revocation
/// status are excused; a revoked certificate, a broken signature or a chain not valid for the usage are refused even
/// when pinned.</para>
/// <para>A refusal is logged at Warning with the purpose, the verdict and the certificate's thumbprint (what an
/// operator has to look at); the certificate itself is never logged. Thread-safe.</para>
/// </remarks>
public sealed class MeshPeerCertificatePolicy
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

    /// <summary>Longest wait for a revocation list when the policy builds a chain itself.</summary>
    private static readonly TimeSpan RevocationFetchTimeout = TimeSpan.FromSeconds(5);

    private readonly HashSet<string> _thumbprints;
    private readonly HashSet<string> _subjects;
    private readonly HashSet<string> _refusedThumbprints;
    private readonly HashSet<string> _refusedSubjects;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the policy from the allow-lists of <paramref name="options"/>.</summary>
    public MeshPeerCertificatePolicy(ClusterOptions options, TimeProvider timeProvider)
        : this(options, timeProvider, refused: null)
    {
    }

    /// <summary>
    /// Creates the policy from the allow-lists of <paramref name="options"/>, refusing every certificate that
    /// <paramref name="refused"/> names (<see cref="MeshPeerVerdict.RelayIdentity"/>) before the allow-lists are read: the
    /// mesh's policy is built with the push relay's identity here (M5, T15 c), so a relay certificate that an allow-list
    /// also happens to match (a shared subject, a shared pin) is still no peer.
    /// </summary>
    /// <param name="options">The allow-lists.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="refused">The identities never accepted (thumbprints and full subjects), or null.</param>
    public MeshPeerCertificatePolicy(ClusterOptions options, TimeProvider timeProvider, PeerIdentityList? refused)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _timeProvider = timeProvider;
        _thumbprints = Thumbprints(options.AllowedPeerThumbprints);
        _subjects = Subjects(options.AllowedPeerSubjects);
        _refusedThumbprints = Thumbprints(refused?.Thumbprints ?? []);
        _refusedSubjects = Subjects(refused?.Subjects ?? []);
    }

    /// <summary>True for the two accepting verdicts.</summary>
    public static bool IsAccepted(MeshPeerVerdict verdict) =>
        verdict is MeshPeerVerdict.AcceptedByThumbprint or MeshPeerVerdict.AcceptedBySubject;

    /// <summary>Judges the certificate a peer presented in a TLS handshake.</summary>
    /// <param name="certificate">The peer certificate, or null when none was sent.</param>
    /// <param name="chain">The chain the TLS layer built, or null to build one here (with online revocation).</param>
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

        if (_refusedThumbprints.Contains(certificate.Thumbprint) ||
            (_refusedSubjects.Count > 0 && _refusedSubjects.Contains(NormalizeSubject(certificate.Subject))))
        {
            return MeshPeerVerdict.RelayIdentity;
        }

        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
        {
            return MeshPeerVerdict.Expired;
        }

        if (!HasUsage(certificate, purpose))
        {
            return MeshPeerVerdict.WrongUsage;
        }

        bool pinned = _thumbprints.Contains(certificate.Thumbprint);
        bool named = !pinned && _subjects.Contains(NormalizeSubject(certificate.Subject));
        if (!pinned && !named)
        {
            return MeshPeerVerdict.NotAllowed;
        }

        X509ChainStatusFlags status = ChainStatus(certificate, chain, purpose, now);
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
    /// <see cref="Evaluate"/> for a TLS callback: true when the peer is accepted; a refusal is logged on
    /// <paramref name="logger"/> (purpose, verdict, thumbprint).
    /// </summary>
    public bool Accept(
        X509Certificate2? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        MeshCertificatePurpose purpose,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        MeshPeerVerdict verdict = Evaluate(certificate, chain, errors, purpose);
        if (IsAccepted(verdict))
        {
            return true;
        }

        MeshLog.PeerCertificateRefused(logger, purpose, verdict, certificate?.Thumbprint ?? "-");
        return false;
    }

    /// <summary>
    /// TLS options for dialling a peer's mesh port: <paramref name="certificate"/> as this node's client certificate,
    /// revocation checked online, and the listening peer judged by this policy as
    /// <see cref="MeshCertificatePurpose.Server"/> (a name mismatch alone is no refusal: the allow-list is the
    /// identity, not the address). Each call returns a new instance.
    /// </summary>
    public SslClientAuthenticationOptions CreateClientOptions(X509Certificate2 certificate, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(logger);

        return new SslClientAuthenticationOptions
        {
            ClientCertificates = [certificate],
            CertificateRevocationCheckMode = X509RevocationMode.Online,
            RemoteCertificateValidationCallback = (_, peer, chain, errors) =>
                Accept(peer as X509Certificate2, chain, errors, MeshCertificatePurpose.Server, logger),
        };
    }

    /// <summary>
    /// True when <paramref name="certificate"/> names <paramref name="purpose"/> in its extended key usage and its key
    /// usage (if present) allows a TLS handshake. Also used for this node's own certificate.
    /// </summary>
    public static bool HasUsage(X509Certificate2 certificate, MeshCertificatePurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(certificate);

        string wanted = purpose == MeshCertificatePurpose.Client ? ClientAuthenticationOid : ServerAuthenticationOid;
        bool hasEku = false;
        foreach (X509Extension extension in certificate.Extensions)
        {
            switch (extension)
            {
                case X509EnhancedKeyUsageExtension eku:
                    if (!eku.EnhancedKeyUsages.Cast<Oid>().Any(oid => string.Equals(oid.Value, wanted, StringComparison.Ordinal)))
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

    /// <summary>True when <paramref name="subject"/> and <paramref name="other"/> name the same distinguished name (spacing and attribute case aside).</summary>
    public static bool SameSubject(string subject, string other)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(NormalizeSubject(subject), NormalizeSubject(other), StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> Thumbprints(IEnumerable<string> values) =>
        new(
            values
                .Select(static value => ValidateServerOptions.NormalizeThumbprint(value ?? string.Empty))
                .Where(static value => value.Length > 0),
            StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> Subjects(IEnumerable<string> values) =>
        new(
            values
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(NormalizeSubject),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Canonical form of a distinguished name for comparison: encoded and decoded again, so spacing and the case of
    /// attribute names do not matter (the constructor alone keeps the string as written).
    /// </summary>
    private static string NormalizeSubject(string subject)
    {
        try
        {
            return new X500DistinguishedName(new X500DistinguishedName(subject.Trim()).RawData).Name;
        }
        catch (CryptographicException)
        {
            // An entry the platform cannot parse can never equal a real certificate subject.
            return "\0" + subject;
        }
    }

    private static X509ChainStatusFlags ChainStatus(X509Certificate2 certificate, X509Chain? chain, MeshCertificatePurpose purpose, DateTime now)
    {
        if (chain is not null && chain.ChainElements.Count > 0)
        {
            return Flags(chain);
        }

        // No chain from the TLS layer (the check of an accepted stream): build one with the policy the layer uses.
        using var built = new X509Chain();
        built.ChainPolicy.RevocationMode = X509RevocationMode.Online;
        built.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        built.ChainPolicy.UrlRetrievalTimeout = RevocationFetchTimeout;
        built.ChainPolicy.VerificationTime = now;
        built.ChainPolicy.ApplicationPolicy.Add(new Oid(
            purpose == MeshCertificatePurpose.Client ? ClientAuthenticationOid : ServerAuthenticationOid));
        built.Build(certificate);
        return Flags(built);
    }

    private static X509ChainStatusFlags Flags(X509Chain chain)
    {
        X509ChainStatusFlags flags = X509ChainStatusFlags.NoError;
        foreach (X509ChainStatus status in chain.ChainStatus)
        {
            flags |= status.Status;
        }

        foreach (X509ChainElement element in chain.ChainElements)
        {
            foreach (X509ChainStatus status in element.ChainElementStatus)
            {
                flags |= status.Status;
            }
        }

        return flags;
    }
}
