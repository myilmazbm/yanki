using System.Security.Cryptography;
using System.Text;

namespace Yanki.Files.Scanning;

/// <summary>
/// The bytes a scanner proof scans as its whole buffer (M4 plan T13 (b) as corrected by m4-files-av (a), K8). In the
/// product: the industry-standard antivirus test file's 68 ASCII characters (<see cref="StandardScannerTestSample"/>); in
/// tests: a harmless marker a fake scanner recognises.
/// </summary>
public interface IScannerTestSample
{
    /// <summary>Makes the sample's bytes in memory. The caller clears them after use.</summary>
    byte[] CreateBytes();
}

/// <summary>
/// The standard antivirus test string, made only in memory and only for a proof (<c>yanki doctor --prove-scanner</c>, or the
/// worker's automatic renewal, <see cref="ScannerProofRenewal"/>, which is off by default in the Development environment). The source carries it in a form no scanner matches (lower case, cut into pieces
/// stored backwards), so the repository, the build output and the binary on disk never hold the string itself; the bytes
/// exist only for the length of one proof and are checked against the string's published SHA-256 before use.
/// </summary>
/// <remarks>
/// Never constructed by a test: the tests of this package use a fake sample and a fake scanner (no test string on the
/// development machine). The laboratory exercises this class for real (see docs/operations.md, antimalware).
/// </remarks>
public sealed class StandardScannerTestSample : IScannerTestSample
{
    /// <summary>The length of the standard test string.</summary>
    public const int Length = 68;

    // The SHA-256 of the 68-byte standard test file, as antimalware vendors publish it.
    private const string ExpectedSha256 = "275a021bbfb6489e54d471899f7db9d1663fc695ec2fe2a2c4538aabf651fd0f";

    // Pieces in reverse order, lower case. CreateBytes reverses the order, joins and upper-cases them.
    private static readonly string[] Pieces =
    [
        "file!$h+h*",
        "test-",
        "antivirus-",
        "standard-",
        "eicar-",
        @"x5o!p%@ap[4\pzx54(p^)7cc)7}$",
    ];

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The assembled bytes do not match the published SHA-256.</exception>
    public byte[] CreateBytes()
    {
        var builder = new StringBuilder(Length);
        for (int i = Pieces.Length - 1; i >= 0; i--)
        {
            builder.Append(Pieces[i]);
        }

        byte[] bytes = Encoding.ASCII.GetBytes(builder.ToString().ToUpperInvariant());
        builder.Clear();
        if (bytes.Length != Length
            || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), ExpectedSha256, StringComparison.Ordinal))
        {
            Array.Clear(bytes);
            throw new InvalidOperationException("The built-in scanner test sample failed its self-check; no proof was attempted.");
        }

        return bytes;
    }
}
