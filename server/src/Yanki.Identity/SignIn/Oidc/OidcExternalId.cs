using System.Globalization;

namespace Yanki.Identity.SignIn.Oidc;

/// <summary>
/// Reads the immutable user claim (<c>userIdClaim</c>) as a directory key. An Active Directory
/// <c>objectGUID</c> arrives either as GUID text (a claim rule that formats it) or, ADFS's default,
/// as the base64 of its 16 bytes; the directory accepts only the text, so the base64 form is
/// turned into it here.
/// </summary>
internal static class OidcExternalId
{
    private const int GuidByteCount = 16;

    /// <summary>
    /// The claim as the directory reads it: GUID text unchanged; base64 of exactly 16 bytes as the
    /// GUID they encode in AD's byte order (the layout of <see cref="Guid(ReadOnlySpan{byte})"/>),
    /// formatted <c>D</c>, lower case; anything else unchanged, so the directory refuses it as an
    /// unknown user and a non-directory source still sees its own identifier.
    /// </summary>
    /// <param name="claim">The claim value, already checked to be non-empty and bounded.</param>
    /// <returns>The external id to look up.</returns>
    public static string Normalize(string claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (Guid.TryParse(claim, CultureInfo.InvariantCulture, out _))
        {
            return claim;
        }

        // Base64 of 16 bytes is 24 characters ending in "==".
        Span<byte> bytes = stackalloc byte[GuidByteCount + 2];
        if (claim.Length == 24 &&
            Convert.TryFromBase64String(claim, bytes, out int written) &&
            written == GuidByteCount)
        {
            return new Guid(bytes[..GuidByteCount]).ToString("D", CultureInfo.InvariantCulture);
        }

        return claim;
    }
}
