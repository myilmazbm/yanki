namespace Yanki.Server.Hosting;

/// <summary>
/// Answers whether Kestrel would find a development certificate it can serve with. The host registers
/// <see cref="Store"/>; a test replaces it so the refusal can be checked without depending on the store's content.
/// </summary>
/// <param name="hasUsableCertificate">The check, given the current UTC time.</param>
internal sealed class DevelopmentCertificateProbe(Func<DateTime, bool> hasUsableCertificate)
{
    /// <summary>The probe that reads this account's store (<see cref="CertificateResolver.HasUsableDevelopmentCertificate"/>).</summary>
    public static DevelopmentCertificateProbe Store { get; } = new(CertificateResolver.HasUsableDevelopmentCertificate);

    /// <summary>Whether a usable development certificate exists at <paramref name="utcNow"/>.</summary>
    /// <param name="utcNow">The current time, from the host's <see cref="TimeProvider"/>.</param>
    /// <returns><see langword="true"/> when Kestrel would find one.</returns>
    public bool HasUsableCertificate(DateTime utcNow) => hasUsableCertificate(utcNow);
}
