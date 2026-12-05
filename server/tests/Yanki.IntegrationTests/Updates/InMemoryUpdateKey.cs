using System.Security.Cryptography;
using Yanki.Server.Cli.Updates;

namespace Yanki.IntegrationTests.Updates;

/// <summary>
/// The tests' implementation of the signing key seam: an ECDSA P-256 key made in memory per test, never written anywhere
/// (no key, test key or certificate file exists in the repository; no certificate store is touched).
/// </summary>
internal sealed class InMemoryUpdateKey : IUpdateSigningKey
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public InMemoryUpdateKey() => SubjectPublicKeyInfo = _key.ExportSubjectPublicKeyInfo();

    /// <inheritdoc />
    public byte[] SubjectPublicKeyInfo { get; }

    /// <summary>The envelope's <c>keyId</c> of this key.</summary>
    public string KeyId => UpdateEnvelopeFile.KeyIdOf(SubjectPublicKeyInfo);

    /// <inheritdoc />
    public byte[] Sign(byte[] data) =>
        _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>A view that the sign command may dispose without disposing this key (one key signs several envelopes in a test).</summary>
    public IUpdateSigningKey Borrow() => new Borrowed(this);

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();

    private sealed class Borrowed(InMemoryUpdateKey key) : IUpdateSigningKey
    {
        public byte[] SubjectPublicKeyInfo => key.SubjectPublicKeyInfo;

        public byte[] Sign(byte[] data) => key.Sign(data);

        public void Dispose()
        {
        }
    }
}
