using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Yanki.Server.Cli.Updates;

/// <summary>
/// The update signing key as <c>yanki updates sign</c> uses it (T5, T6, K3): an ECDSA P-256 key that signs and shows its
/// public half, and never hands out the private half. Two implementations: <see cref="WindowsCertificateSigningKey"/> (a
/// key Windows holds, found by its certificate's thumbprint; the product's) and an in-memory key made per test (the test
/// project's). The signing key never sits on a Yanki node (docs/operations.md "Masaüstü güncellemeleri").
/// </summary>
internal interface IUpdateSigningKey : IDisposable
{
    /// <summary>The public key's SubjectPublicKeyInfo DER (its SHA-256 names the key: the envelope's <c>keyId</c>).</summary>
    byte[] SubjectPublicKeyInfo { get; }

    /// <summary>ECDSA P-256 with SHA-256 over <paramref name="data"/>, in the 64-byte IEEE P1363 form (<c>r || s</c>).</summary>
    byte[] Sign(byte[] data);
}

/// <summary>
/// A signing key held by Windows: the private key of a certificate in a <c>My</c> store, found by thumbprint. The key may
/// live in a software key store provider or in a hardware module behind its CNG key storage provider (a smart card or an
/// HSM): it is used through CNG and never exported; signing may ask for the module's PIN. Only the key matters: the shell
/// compiles in the public key, not the certificate, so the certificate's dates, issuer and chain are not checked and the
/// certificate may be self-issued.
/// </summary>
/// <remarks>
/// Not exercised on the development machine (no certificate store of it is written); the laboratory exercises it
/// (docs/m4-plan.md K3). Everything after the key is found is shared with the in-memory key of the tests.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsCertificateSigningKey : IUpdateSigningKey
{
    private readonly X509Certificate2 _certificate;
    private readonly ECDsa _key;

    private WindowsCertificateSigningKey(X509Certificate2 certificate, ECDsa key, byte[] subjectPublicKeyInfo)
    {
        _certificate = certificate;
        _key = key;
        SubjectPublicKeyInfo = subjectPublicKeyInfo;
    }

    /// <inheritdoc />
    public byte[] SubjectPublicKeyInfo { get; }

    /// <summary>
    /// Finds the certificate with <paramref name="thumbprint"/> in the <c>My</c> store of <paramref name="location"/> and
    /// opens its private key. Throws <see cref="UpdateSigningKeyException"/> with a sentence for the operator when the
    /// certificate is missing, has no private key, or its key is not ECDSA P-256.
    /// </summary>
    public static WindowsCertificateSigningKey Open(string thumbprint, StoreLocation location)
    {
        ArgumentNullException.ThrowIfNull(thumbprint);
        string normalized = thumbprint.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length != 40 || !normalized.All(Uri.IsHexDigit))
        {
            throw new UpdateSigningKeyException("--thumbprint must be the certificate's SHA-1 thumbprint: 40 hexadecimal digits.");
        }

        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        X509Certificate2Collection found = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false);
        try
        {
            if (found.Count != 1)
            {
                throw new UpdateSigningKeyException(
                    $"No certificate with thumbprint {normalized} is in the {location} My store of this machine. Run sign where the key is (certlm.msc or certmgr.msc lists the store).");
            }

            X509Certificate2 certificate = found[0];
            if (!certificate.HasPrivateKey)
            {
                throw new UpdateSigningKeyException($"The certificate {normalized} has no private key on this machine.");
            }

            ECDsa? key;
            try
            {
                key = certificate.GetECDsaPrivateKey();
            }
            catch (CryptographicException ex)
            {
                throw new UpdateSigningKeyException(
                    $"The private key of certificate {normalized} cannot be opened by this account ({ex.Message.Trim()}).");
            }

            if (key is null || !UpdateEnvelopeFile.IsP256(key))
            {
                key?.Dispose();
                throw new UpdateSigningKeyException($"The key of certificate {normalized} is not an ECDSA P-256 key.");
            }

            byte[] subjectPublicKeyInfo = certificate.PublicKey.ExportSubjectPublicKeyInfo();
            found.Remove(certificate);
            return new WindowsCertificateSigningKey(certificate, key, subjectPublicKeyInfo);
        }
        finally
        {
            foreach (X509Certificate2 other in found)
            {
                other.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public byte[] Sign(byte[] data) =>
        _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <inheritdoc />
    public void Dispose()
    {
        _key.Dispose();
        _certificate.Dispose();
    }
}

/// <summary>The signing key could not be used; the message says why, for the operator.</summary>
internal sealed class UpdateSigningKeyException : Exception
{
    public UpdateSigningKeyException()
    {
    }

    public UpdateSigningKeyException(string message)
        : base(message)
    {
    }

    public UpdateSigningKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
