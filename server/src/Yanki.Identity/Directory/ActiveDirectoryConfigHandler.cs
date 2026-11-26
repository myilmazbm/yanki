using System.Text.Json;
using System.Text.Json.Nodes;
using Yanki.Core.Domain;
using Yanki.Core.Identity;

namespace Yanki.Identity.Directory;

/// <summary>
/// <see cref="IIdentitySourceConfigHandler"/> of Active Directory sources: validates what the admin API
/// writes, stores the bind password of an untrusted forest only through <see cref="ISecretProtector"/>
/// (K6), and never lets a read return it.
/// </summary>
internal sealed class ActiveDirectoryConfigHandler(ISecretProtector protector) : IIdentitySourceConfigHandler
{
    public IdentitySourceKind Kind => IdentitySourceKind.ActiveDirectory;

    public async ValueTask<IdentitySourceConfigResult> PrepareAsync(JsonElement input, string? existingConfig, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        ActiveDirectorySourceConfig? config = ActiveDirectorySourceConfig.Read(
            input, ActiveDirectorySourceConfig.ConfigOrigin.Input, errors, out string? password);
        if (config is null)
        {
            return new IdentitySourceConfigResult(null, errors);
        }

        string? protectedPassword = null;
        if (config.BindUser is null)
        {
            if (password is not null)
            {
                errors.Add($"'{ActiveDirectorySourceConfig.Names.BindPassword}' needs '{ActiveDirectorySourceConfig.Names.BindUser}'.");
            }
        }
        else if (password is not null)
        {
            try
            {
                protectedPassword = await protector.ProtectAsync(password, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // The protector's message names the missing setting; the admin gets the doctor check.
                errors.Add("Secrets cannot be stored on this node: secret protection is not configured (see 'yanki doctor keyring').");
            }
        }
        else if (ExistingSecret(existingConfig, config.BindUser) is { } carried)
        {
            protectedPassword = carried;
        }
        else
        {
            errors.Add($"'{ActiveDirectorySourceConfig.Names.BindPassword}' is required when '{ActiveDirectorySourceConfig.Names.BindUser}' is set or changed.");
        }

        return errors.Count > 0
            ? new IdentitySourceConfigResult(null, errors)
            : new IdentitySourceConfigResult((config with { BindPasswordProtected = protectedPassword }).ToStoredJson(), []);
    }

    public string Redact(string storedConfig)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(storedConfig) as JsonObject;
        }
        catch (JsonException)
        {
            root = null;
        }

        if (root is null)
        {
            return "{}";
        }

        bool set = root[ActiveDirectorySourceConfig.Names.BindPasswordProtected] is JsonValue;
        root.Remove(ActiveDirectorySourceConfig.Names.BindPasswordProtected);
        root.Remove(ActiveDirectorySourceConfig.Names.BindPassword);
        root[ActiveDirectorySourceConfig.Names.BindPasswordSet] = set;
        return root.ToJsonString();
    }

    /// <summary>The stored blob, carried over only while the bind account stays the same.</summary>
    private static string? ExistingSecret(string? existingConfig, string bindUser)
    {
        if (existingConfig is null)
        {
            return null;
        }

        try
        {
            ActiveDirectorySourceConfig existing = ActiveDirectorySourceConfig.Parse(existingConfig);
            return string.Equals(existing.BindUser, bindUser, StringComparison.OrdinalIgnoreCase) ? existing.BindPasswordProtected : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }
}
