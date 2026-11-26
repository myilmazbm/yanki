using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Secrets;

/// <summary>How this node's key ring is set up; decided once from configuration and environment.</summary>
internal enum KeyRingMode
{
    /// <summary>Key ring in SQL, encrypted with DPAPI-NG to the configured descriptor.</summary>
    Protected = 0,

    /// <summary>Development without a descriptor: key ring in SQL, not encrypted. Logged as a warning.</summary>
    DevelopmentUnprotected = 1,

    /// <summary>No descriptor outside Development: the framework's default node-local key ring, no secret protection.</summary>
    NotConfigured = 2,

    /// <summary>A descriptor is configured but DPAPI-NG needs Windows.</summary>
    UnsupportedPlatform = 3,
}

/// <summary>The resolved key ring setup, shared by the registration, the secret protector, the doctor check and the startup log.</summary>
internal sealed class KeyRingState
{
    public KeyRingState(IOptions<KeyRingOptions> options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        string? descriptor = options.Value.ProtectionDescriptor?.Trim();
        Descriptor = string.IsNullOrEmpty(descriptor) ? null : descriptor;
        Mode = Descriptor is not null
            ? (OperatingSystem.IsWindows() ? KeyRingMode.Protected : KeyRingMode.UnsupportedPlatform)
            : (environment.IsDevelopment() ? KeyRingMode.DevelopmentUnprotected : KeyRingMode.NotConfigured);
    }

    public KeyRingMode Mode { get; }

    /// <summary>The DPAPI-NG descriptor; not secret (a group SID), but specific to an environment.</summary>
    public string? Descriptor { get; }

    /// <summary>Whether the key ring lives in SQL and secrets can be protected.</summary>
    public bool UsesClusterKeyRing => Mode is KeyRingMode.Protected or KeyRingMode.DevelopmentUnprotected;

    /// <summary>The configuration error to report when secrets cannot be protected, otherwise null.</summary>
    public string? Problem => Mode switch
    {
        KeyRingMode.NotConfigured =>
            $"{KeyRingOptions.SectionName}:ProtectionDescriptor is not set; identity secrets cannot be protected or read on this node. " +
            "Set it to the DPAPI-NG descriptor of the nodes' group (SID=...).",
        KeyRingMode.UnsupportedPlatform =>
            $"{KeyRingOptions.SectionName}:ProtectionDescriptor is set, but DPAPI-NG is only available on Windows.",
        _ => null,
    };
}
