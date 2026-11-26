using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>Transport of an Active Directory source. There is deliberately no unprotected value.</summary>
internal enum LdapTransport
{
    /// <summary>LDAP over TLS (636, or 3269 for the global catalog).</summary>
    Ldaps,

    /// <summary>LDAP on 389 (3268) with a signed and sealed Negotiate bind.</summary>
    Negotiate,
}

/// <summary>
/// The <c>identity_sources.config</c> of an Active Directory source (kind <c>ActiveDirectory</c>). The
/// JSON shape is documented in <c>docs/identity-directory.md</c>; <see cref="ActiveDirectoryConfigHandler"/>
/// validates what an administrator writes, <see cref="Parse"/> reads what is stored.
/// </summary>
internal sealed partial record ActiveDirectorySourceConfig
{
    /// <summary>JSON property names, camelCase as the admin API writes them.</summary>
    internal static class Names
    {
        public const string Domain = "domain";
        public const string Servers = "servers";
        public const string Port = "port";
        public const string Transport = "transport";
        public const string GlobalCatalog = "globalCatalog";
        public const string BaseDn = "baseDn";
        public const string UserFilter = "userFilter";
        public const string UpnSuffixes = "upnSuffixes";
        public const string AdminGroupDn = "adminGroupDn";
        public const string BindUser = "bindUser";
        public const string BindPassword = "bindPassword";
        public const string BindPasswordProtected = "bindPasswordProtected";
        public const string BindPasswordSet = "bindPasswordSet";
        public const string SyncIntervalMinutes = "syncIntervalMinutes";
    }

    /// <summary>Longest DN accepted for the search base or the admin group.</summary>
    internal const int MaxDnLength = 2048;

    internal const int MinSyncIntervalMinutes = 5;

    internal const int MaxSyncIntervalMinutes = 24 * 60;

    /// <summary>DNS name of the domain or forest root (<c>corp.example</c>); also the server when <see cref="Servers"/> is empty.</summary>
    public required string Domain { get; init; }

    /// <summary>Explicit servers; empty means the domain name itself (DC locator through DNS).</summary>
    public ImmutableArray<string> Servers { get; init; } = [];

    /// <summary>Explicit port; null for the default of <see cref="Transport"/> and <see cref="GlobalCatalog"/>.</summary>
    public int? Port { get; init; }

    public LdapTransport Transport { get; init; } = LdapTransport.Ldaps;

    /// <summary>Search the global catalog (3268/3269) instead of a domain partition.</summary>
    public bool GlobalCatalog { get; init; }

    /// <summary>Search base. Passed to the server as written; never assembled from parts.</summary>
    public required string BaseDn { get; init; }

    /// <summary>Administrator's extra filter ANDed to the user filter, e.g. <c>(department=*)</c>.</summary>
    public string? UserFilter { get; init; }

    /// <summary>Lower-cased UPN suffixes that route an LDAP sign-in to this source.</summary>
    public ImmutableArray<string> UpnSuffixes { get; init; } = [];

    /// <summary>DN of the group whose (nested) members are org_admin (decision K9); null for none.</summary>
    public string? AdminGroupDn { get; init; }

    /// <summary>Bind account of an untrusted forest (K6); null binds as the service identity.</summary>
    public string? BindUser { get; init; }

    /// <summary>The bind account's password as an <c>ISecretProtector</c> blob. Never returned by a read.</summary>
    public string? BindPasswordProtected { get; init; }

    /// <summary>Minutes between scheduled syncs; null for <see cref="DirectoryOptions.DefaultSyncInterval"/>.</summary>
    public int? SyncIntervalMinutes { get; init; }

    /// <summary>The port actually used.</summary>
    public int EffectivePort => Port ?? (GlobalCatalog
        ? (Transport == LdapTransport.Ldaps ? 3269 : 3268)
        : (Transport == LdapTransport.Ldaps ? 636 : 389));

    /// <summary>Never prints the configuration (bind account, blob).</summary>
    public override string ToString() => $"ActiveDirectorySourceConfig {{ Transport = {Transport}, GlobalCatalog = {GlobalCatalog} }}";

    /// <summary>Reads a stored configuration.</summary>
    /// <exception cref="FormatException">The stored configuration is not a valid Active Directory configuration.</exception>
    public static ActiveDirectorySourceConfig Parse(string? storedConfig)
    {
        if (string.IsNullOrWhiteSpace(storedConfig))
        {
            throw new FormatException("The identity source has no configuration.");
        }

        using JsonDocument document = JsonDocument.Parse(storedConfig);
        var errors = new List<string>();
        ActiveDirectorySourceConfig? config = Read(document.RootElement, ConfigOrigin.Stored, errors, out _);
        return config ?? throw new FormatException("The stored identity source configuration is invalid: " + string.Join(" ", errors));
    }

    /// <summary>Where a JSON object comes from, which decides which secret field it may hold.</summary>
    internal enum ConfigOrigin
    {
        /// <summary>From the admin API: may hold <c>bindPassword</c>, never a protected blob.</summary>
        Input,

        /// <summary>From <c>identity_sources.config</c>: may hold the protected blob, never a clear password.</summary>
        Stored,
    }

    /// <summary>
    /// Reads and validates <paramref name="element"/>. Returns null and fills <paramref name="errors"/> when
    /// invalid; the clear-text <c>bindPassword</c> of an input is returned through <paramref name="bindPassword"/>.
    /// </summary>
    internal static ActiveDirectorySourceConfig? Read(JsonElement element, ConfigOrigin origin, List<string> errors, out string? bindPassword)
    {
        bindPassword = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            errors.Add("The configuration must be a JSON object.");
            return null;
        }

        string? domain = null, baseDn = null, userFilter = null, adminGroupDn = null, bindUser = null, protectedPassword = null;
        int? port = null, interval = null;
        bool globalCatalog = false;
        LdapTransport transport = LdapTransport.Ldaps;
        var servers = ImmutableArray.CreateBuilder<string>();
        var suffixes = ImmutableArray.CreateBuilder<string>();

        foreach (JsonProperty property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case Names.Domain:
                    domain = ReadString(property, errors);
                    if (domain is not null && !IsDnsName(domain))
                    {
                        errors.Add($"'{Names.Domain}' must be a DNS name such as corp.example.");
                    }

                    break;
                case Names.Servers:
                    foreach (string server in ReadStringArray(property, errors))
                    {
                        if (!IsHostName(server))
                        {
                            errors.Add($"'{Names.Servers}' entries must be host names or IP addresses.");
                        }
                        else
                        {
                            servers.Add(server);
                        }
                    }

                    break;
                case Names.Port:
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int p) || p is < 1 or > 65535)
                    {
                        errors.Add($"'{Names.Port}' must be an integer between 1 and 65535.");
                    }
                    else
                    {
                        port = p;
                    }

                    break;
                case Names.Transport:
                    string? transportName = ReadString(property, errors);
                    if (transportName == "ldaps")
                    {
                        transport = LdapTransport.Ldaps;
                    }
                    else if (transportName == "negotiate")
                    {
                        transport = LdapTransport.Negotiate;
                    }
                    else if (transportName is not null)
                    {
                        errors.Add($"'{Names.Transport}' must be \"ldaps\" or \"negotiate\" (an unprotected transport does not exist).");
                    }

                    break;
                case Names.GlobalCatalog:
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        errors.Add($"'{Names.GlobalCatalog}' must be true or false.");
                    }
                    else
                    {
                        globalCatalog = property.Value.GetBoolean();
                    }

                    break;
                case Names.BaseDn:
                    baseDn = ReadString(property, errors);
                    if (baseDn is not null && !IsDistinguishedName(baseDn))
                    {
                        errors.Add($"'{Names.BaseDn}' must be a distinguished name such as DC=corp,DC=example.");
                    }

                    break;
                case Names.UserFilter:
                    userFilter = ReadOptionalString(property, errors);
                    if (userFilter is not null && !LdapFilter.IsWellFormedRawFilter(userFilter))
                    {
                        errors.Add($"'{Names.UserFilter}' must be one parenthesized LDAP filter with balanced parentheses.");
                    }

                    break;
                case Names.UpnSuffixes:
                    foreach (string suffix in ReadStringArray(property, errors))
                    {
                        string lowered = suffix.ToLowerInvariant();
                        if (!IsDnsName(lowered))
                        {
                            errors.Add($"'{Names.UpnSuffixes}' entries must be DNS names such as corp.example.");
                        }
                        else if (suffixes.Contains(lowered))
                        {
                            errors.Add($"'{Names.UpnSuffixes}' lists a suffix twice.");
                        }
                        else
                        {
                            suffixes.Add(lowered);
                        }
                    }

                    break;
                case Names.AdminGroupDn:
                    adminGroupDn = ReadOptionalString(property, errors);
                    if (adminGroupDn is not null && !IsDistinguishedName(adminGroupDn))
                    {
                        errors.Add($"'{Names.AdminGroupDn}' must be a distinguished name.");
                    }

                    break;
                case Names.BindUser:
                    bindUser = ReadOptionalString(property, errors);
                    if (bindUser is not null && (bindUser.Length > 256 || bindUser.Any(char.IsControl)))
                    {
                        errors.Add($"'{Names.BindUser}' must be a user principal name or DOMAIN\\name of at most 256 characters.");
                    }

                    break;
                case Names.BindPassword when origin == ConfigOrigin.Input:
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: > 0 } secret)
                    {
                        errors.Add($"'{Names.BindPassword}' must be a non-empty string.");
                    }
                    else
                    {
                        bindPassword = secret;
                    }

                    break;
                case Names.BindPasswordProtected when origin == ConfigOrigin.Stored:
                    protectedPassword = ReadOptionalString(property, errors);
                    break;
                case Names.BindPasswordSet when origin == ConfigOrigin.Input:
                    // Echo of a redacted read; informational only, ignored.
                    break;
                case Names.SyncIntervalMinutes:
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int minutes) ||
                        minutes is < MinSyncIntervalMinutes or > MaxSyncIntervalMinutes)
                    {
                        errors.Add(string.Create(
                            CultureInfo.InvariantCulture,
                            $"'{Names.SyncIntervalMinutes}' must be an integer between {MinSyncIntervalMinutes} and {MaxSyncIntervalMinutes}."));
                    }
                    else
                    {
                        interval = minutes;
                    }

                    break;
                default:
                    errors.Add($"Unknown property '{Truncate(property.Name)}'.");
                    break;
            }
        }

        if (domain is null)
        {
            errors.Add($"'{Names.Domain}' is required.");
        }

        if (baseDn is null)
        {
            errors.Add($"'{Names.BaseDn}' is required.");
        }

        if (errors.Count > 0)
        {
            return null;
        }

        return new ActiveDirectorySourceConfig
        {
            Domain = domain!.ToLowerInvariant(),
            Servers = servers.ToImmutable(),
            Port = port,
            Transport = transport,
            GlobalCatalog = globalCatalog,
            BaseDn = baseDn!,
            UserFilter = userFilter,
            UpnSuffixes = suffixes.ToImmutable(),
            AdminGroupDn = adminGroupDn,
            BindUser = bindUser,
            BindPasswordProtected = protectedPassword,
            SyncIntervalMinutes = interval,
        };
    }

    /// <summary>Writes the stored form (with the protected blob, never a clear password).</summary>
    internal string ToStoredJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString(Names.Domain, Domain);
            if (!Servers.IsDefaultOrEmpty)
            {
                writer.WriteStartArray(Names.Servers);
                foreach (string server in Servers)
                {
                    writer.WriteStringValue(server);
                }

                writer.WriteEndArray();
            }

            if (Port is { } port)
            {
                writer.WriteNumber(Names.Port, port);
            }

            writer.WriteString(Names.Transport, Transport == LdapTransport.Ldaps ? "ldaps" : "negotiate");
            writer.WriteBoolean(Names.GlobalCatalog, GlobalCatalog);
            writer.WriteString(Names.BaseDn, BaseDn);
            WriteOptional(writer, Names.UserFilter, UserFilter);
            writer.WriteStartArray(Names.UpnSuffixes);
            foreach (string suffix in UpnSuffixes)
            {
                writer.WriteStringValue(suffix);
            }

            writer.WriteEndArray();
            WriteOptional(writer, Names.AdminGroupDn, AdminGroupDn);
            WriteOptional(writer, Names.BindUser, BindUser);
            WriteOptional(writer, Names.BindPasswordProtected, BindPasswordProtected);
            if (SyncIntervalMinutes is { } interval)
            {
                writer.WriteNumber(Names.SyncIntervalMinutes, interval);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>A DNS name: labels of letters, digits and hyphens, at most 253 characters.</summary>
    internal static bool IsDnsName(string value) => value.Length <= 253 && DnsName().IsMatch(value);

    private static bool IsHostName(string value) =>
        IsDnsName(value) || (System.Net.IPAddress.TryParse(value, out _) && !value.Contains('%', StringComparison.Ordinal));

    /// <summary>A light check for a DN: <c>attr=value</c> pairs, no control characters, bounded length.</summary>
    private static bool IsDistinguishedName(string value) =>
        value.Length <= MaxDnLength && value.Contains('=', StringComparison.Ordinal) && !value.Any(char.IsControl) &&
        char.IsAsciiLetter(value[0]);

    private static string Truncate(string value) => value.Length <= 64 ? value : value[..64];

    private static string? ReadString(JsonProperty property, List<string> errors)
    {
        if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } text || text.Trim().Length == 0)
        {
            errors.Add($"'{property.Name}' must be a non-empty string.");
            return null;
        }

        return text.Trim();
    }

    private static string? ReadOptionalString(JsonProperty property, List<string> errors) =>
        property.Value.ValueKind == JsonValueKind.Null ? null : ReadString(property, errors);

    private static List<string> ReadStringArray(JsonProperty property, List<string> errors)
    {
        var values = new List<string>();
        if (property.Value.ValueKind == JsonValueKind.Null)
        {
            return values;
        }

        if (property.Value.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"'{property.Name}' must be an array of strings.");
            return values;
        }

        foreach (JsonElement item in property.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text || text.Trim().Length == 0)
            {
                errors.Add($"'{property.Name}' must be an array of non-empty strings.");
                continue;
            }

            values.Add(text.Trim());
        }

        return values;
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    [GeneratedRegex(@"^(?=.{1,253}$)([a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(\.[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex DnsName();
}
