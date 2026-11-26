using System.Security.Cryptography;
using Yanki.Core.Diagnostics;
using Yanki.Core.Identity;

namespace Yanki.Identity.Secrets;

/// <summary>
/// <c>yanki doctor</c> <c>keyring</c>: protects and unprotects a random probe through the secret
/// protector, which loads (or on a fresh cluster creates) the key ring in SQL and runs DPAPI-NG
/// against the domain controller. Error when not configured, when the protected ring still holds a
/// key stored without encryption, or when the round trip fails.
/// </summary>
internal sealed class KeyRingDoctorCheck(ISecretProtector protector, KeyRingState state) : IDoctorCheck
{
    public string Name => "keyring";

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A doctor check must report every failure instead of throwing.")]
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["mode"] = state.Mode.ToString() };
        if (state.Problem is { } problem)
        {
            return DoctorResult.Error(problem, details);
        }

        try
        {
            string probe = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            string blob = await protector.ProtectAsync(probe, cancellationToken);
            string back = await protector.UnprotectAsync(blob, cancellationToken);
            if (!string.Equals(probe, back, StringComparison.Ordinal))
            {
                return DoctorResult.Error("The key ring round trip returned a different value.", details);
            }
        }
        catch (InvalidOperationException ex)
        {
            // A configuration refusal of the secret protector (unprotected keys in protected mode).
            return DoctorResult.Error(ex.Message, details);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return DoctorResult.Error($"The key ring round trip failed: {ex.GetType().Name}: {ex.Message}", details);
        }

        return state.Mode == KeyRingMode.Protected
            ? DoctorResult.Ok("Key ring in SQL, protected with DPAPI-NG; round trip succeeded.", details)
            : DoctorResult.Warning("Key ring in SQL is NOT encrypted (Development without a protection descriptor).", details);
    }
}
