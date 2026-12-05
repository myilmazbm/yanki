using Microsoft.Extensions.Options;

namespace Yanki.Server.Cli.Updates;

/// <summary>
/// <c>Yanki:Updates</c> (M4, m4-updates-server): what <c>yanki updates publish</c> and <c>withdraw</c> need to know on a node.
/// Documented in docs/configuration.md "<c>Yanki:Updates</c>" and docs/operations.md 14.1. Bound and validated by
/// <see cref="Endpoints.Updates.UpdateEndpoints.AddYankiUpdateEndpoints"/> (<see cref="ValidateUpdatesOptions"/>).
/// </summary>
/// <remarks>
/// <c>sign</c> does not read it (it runs where the key is, without the node's configuration), and the routes do not check
/// it (they serve what was stored).
/// </remarks>
public sealed class UpdatesOptions
{
    /// <summary>Configuration section these options are bound from.</summary>
    public const string SectionName = "Yanki:Updates";

    /// <summary>The full key of <see cref="TrustedKeyIds"/>, as messages name it.</summary>
    public const string TrustedKeyIdsKey = SectionName + ":" + nameof(TrustedKeyIds);

    /// <summary>
    /// The key ids (16 lower-case hexadecimal digits each, the envelope's <c>keyId</c>) of the keys built into the desktop
    /// shell. <c>publish</c> and <c>withdraw</c> refuse, before they store anything, an envelope whose key id is not here;
    /// an empty list refuses every envelope.
    /// </summary>
    public List<string> TrustedKeyIds { get; set; } = [];

    /// <summary>Whether <paramref name="keyId"/> is one of <see cref="TrustedKeyIds"/> (ordinal: key ids are lower case).</summary>
    public bool Trusts(string keyId) => TrustedKeyIds.Contains(keyId, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="value"/> has the form of a key id: 16 lower-case hexadecimal digits.</summary>
    public static bool IsKeyId(string? value) =>
        value is { Length: 16 } && value.All(static c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}

/// <summary>Validates <c>Yanki:Updates</c>: every trusted key id has the protocol's form.</summary>
public sealed class ValidateUpdatesOptions : IValidateOptions<UpdatesOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, UpdatesOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();
        for (int i = 0; i < options.TrustedKeyIds.Count; i++)
        {
            if (!UpdatesOptions.IsKeyId(options.TrustedKeyIds[i]))
            {
                failures.Add($"{UpdatesOptions.TrustedKeyIdsKey}:{i} must be a key id: 16 lower-case hexadecimal digits, as 'yanki updates sign' prints it.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
