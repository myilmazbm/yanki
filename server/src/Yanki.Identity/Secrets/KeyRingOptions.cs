namespace Yanki.Identity.Secrets;

/// <summary>
/// <c>Yanki:Identity:KeyRing</c> — the cluster's Data Protection key ring (decision K6): stored in SQL,
/// encrypted at rest with DPAPI-NG.
/// </summary>
public sealed class KeyRingOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = IdentityConfigurationSections.Root + ":KeyRing";

    /// <summary>
    /// DPAPI-NG protection descriptor, normally <c>SID=&lt;SID of the group the service accounts of
    /// all nodes belong to&gt;</c>. Every node that runs as a member can decrypt the key ring; nothing
    /// else can. <c>LOCAL=machine</c> or <c>LOCAL=user</c> work for a single node only (tests, labs).
    /// Unset: Development runs with an unprotected key ring, every other environment has no secret
    /// protection (see <c>docs/identity.md</c> "Sırlar ve anahtar halkası").
    /// </summary>
    public string? ProtectionDescriptor { get; set; }
}
