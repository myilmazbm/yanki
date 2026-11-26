using Microsoft.AspNetCore.DataProtection;
using Yanki.Core.Identity;

namespace Yanki.Identity.Secrets;

/// <summary>
/// <see cref="ISecretProtector"/> on the cluster key ring, with its own purpose so no other protector
/// of the key ring (OIDC state, cookies) can read or produce these blobs.
/// </summary>
internal sealed class DataProtectionSecretProtector(
    IDataProtectionProvider provider,
    KeyRingState state,
    KeyRingInspector inspector) : ISecretProtector
{
    /// <summary>Data Protection purpose of identity source secrets. Changing it orphans every stored secret.</summary>
    internal const string Purpose = "Yanki.Identity.SourceSecrets.v1";

    /// <summary>Prefix of a stored blob, so the config shows what produced it.</summary>
    internal const string BlobPrefix = "dp1:";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public async ValueTask<string> ProtectAsync(string secret, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        await EnsureUsableAsync(cancellationToken);

        // The first use of a key can call a domain controller (DPAPI-NG); keep it off the caller's thread.
        string payload = await Task.Run(() => _protector.Protect(secret), cancellationToken);
        return BlobPrefix + payload;
    }

    public async ValueTask<string> UnprotectAsync(string protectedSecret, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(protectedSecret);
        await EnsureUsableAsync(cancellationToken);

        if (!protectedSecret.StartsWith(BlobPrefix, StringComparison.Ordinal))
        {
            throw new System.Security.Cryptography.CryptographicException("The value is not a protected identity secret.");
        }

        string payload = protectedSecret[BlobPrefix.Length..];
        return await Task.Run(() => _protector.Unprotect(payload), cancellationToken);
    }

    private async Task EnsureUsableAsync(CancellationToken cancellationToken)
    {
        if (state.Problem is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        // One small query per use; secret use is rare (admin writes, sync binds), never per request.
        if (state.Mode == KeyRingMode.Protected &&
            await inspector.CountUnprotectedKeysAsync(cancellationToken) is var unprotected and > 0)
        {
            throw new InvalidOperationException(KeyRingInspector.UnprotectedKeysProblem(unprotected));
        }
    }
}
