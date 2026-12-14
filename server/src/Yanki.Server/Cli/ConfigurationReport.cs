using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Data;
using Yanki.Identity;
using Yanki.Identity.Admin;
using Yanki.Identity.Secrets;
using Yanki.Identity.SignIn.Ldap;
using Yanki.Identity.SignIn.Negotiate;
using Yanki.Identity.SignIn.Oidc;
using Yanki.Realtime.Configuration;

namespace Yanki.Server.Cli;

/// <summary>
/// The effective values <c>yanki config validate</c> prints: every option section the node binds (each options type
/// bound from configuration, host and modules alike), resolved through the container exactly as the node reads them
/// (defaults, post-configuration such as <c>--urls</c>), one <c>key  value</c> line per setting. Secrets are not printed:
/// a connection string's password is hidden, and a setting named <c>…Password</c> or <c>…Secret</c> shows only
/// whether it is set.
/// </summary>
internal static class ConfigurationReport
{
    /// <summary>
    /// The sections in the order they are printed, by options type (full name: a module may keep its type internal).
    /// A type that a module binds and that is missing here is still printed, after these, under its type name; the
    /// tests keep this list complete.
    /// </summary>
    private static readonly (string Type, string Section)[] Sections =
    [
        (typeof(NodeOptions).FullName!, YankiConfiguration.NodeSection),
        (typeof(ServerOptions).FullName!, YankiConfiguration.ServerSection),
        (typeof(LoggingOptions).FullName!, YankiConfiguration.LoggingSection),
        (typeof(DatabaseOptions).FullName!, DatabaseOptions.SectionName),
        (typeof(ClusterOptions).FullName!, ClusterOptions.SectionName),
        (typeof(RealtimeOptions).FullName!, RealtimeOptions.SectionName),
        (typeof(ChatOptions).FullName!, ChatOptions.SectionName),
        (typeof(TeamsOptions).FullName!, TeamsOptions.SectionName),
        (typeof(UserDirectoryOptions).FullName!, UserDirectoryOptions.SectionName),
        (typeof(SearchOptions).FullName!, SearchOptions.SectionName),
        (typeof(OperationsOptions).FullName!, OperationsOptions.SectionName),
        (typeof(FilesOptions).FullName!, FilesOptions.SectionName),
        (typeof(MediaOptions).FullName!, MediaOptions.SectionName),
        (typeof(PushOptions).FullName!, PushOptions.SectionName),
        (typeof(Updates.UpdatesOptions).FullName!, Updates.UpdatesOptions.SectionName),
        (typeof(Identity.Sessions.SessionOptions).FullName!, Identity.Sessions.SessionOptions.SectionName),
        ("Yanki.Identity.Directory.DirectoryOptions", IdentityConfigurationSections.Directory),
        (typeof(NegotiateSignInOptions).FullName!, IdentityConfigurationSections.Negotiate),
        (typeof(LdapSignInOptions).FullName!, IdentityConfigurationSections.Ldap),
        (typeof(OidcOptions).FullName!, OidcOptions.SectionName),
        (typeof(AdminOptions).FullName!, IdentityConfigurationSections.Admin),
        (typeof(KeyRingOptions).FullName!, KeyRingOptions.SectionName),
    ];

    private const int MaxDepth = 4;

    /// <summary>The Yanki options types bound from configuration in <paramref name="services"/> (each <c>Bind</c> adds a change token source).</summary>
    public static IReadOnlyList<Type> BoundOptionTypes(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return
        [
            .. services
                .Where(static d => d.ServiceType.IsGenericType &&
                    d.ServiceType.GetGenericTypeDefinition() == typeof(IOptionsChangeTokenSource<>))
                .Select(static d => d.ServiceType.GetGenericArguments()[0])
                .Where(static t => t.Namespace?.StartsWith("Yanki.", StringComparison.Ordinal) == true)
                .Distinct(),
        ];
    }

    /// <summary>The bound types this report has no section for (empty when the list above is complete).</summary>
    public static IReadOnlyList<Type> Unlisted(IReadOnlyList<Type> bound) =>
        [.. bound.Where(type => !Sections.Any(section => section.Type == type.FullName))];

    /// <summary>One <c>(key, value)</c> row per setting of every bound section, in the order of <see cref="Sections"/>.</summary>
    /// <param name="bound">From <see cref="BoundOptionTypes"/>.</param>
    /// <param name="provider">The built container; every options value is read from it.</param>
    public static IReadOnlyList<(string Key, string Value)> Rows(IReadOnlyList<Type> bound, IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(provider);

        var rows = new List<(string Key, string Value)>();
        foreach ((string typeName, string section) in Sections)
        {
            if (bound.FirstOrDefault(type => type.FullName == typeName) is { } type)
            {
                Append(rows, section, Resolve(provider, type), MaxDepth);
            }
        }

        foreach (Type type in Unlisted(bound))
        {
            Append(rows, type.FullName ?? type.Name, Resolve(provider, type), MaxDepth);
        }

        return rows;
    }

    /// <summary>
    /// Reads every bound options type once and collects what makes the configuration invalid: a type's validation
    /// failures and a value the binder cannot convert. The startup validator stops at the first unconvertible value
    /// (only validation failures are gathered), so without this pass an administrator would learn of one failure per
    /// run. Any other exception is not a configuration failure and propagates.
    /// </summary>
    /// <param name="bound">From <see cref="BoundOptionTypes"/>.</param>
    /// <param name="provider">The built container.</param>
    /// <returns>An <see cref="OptionsValidationException"/> or a binder conversion failure per failing type; empty when all are valid.</returns>
    public static IReadOnlyList<Exception> Failures(IReadOnlyList<Type> bound, IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(provider);

        var failures = new List<Exception>();
        foreach (Type type in bound)
        {
            try
            {
                _ = Resolve(provider, type);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is OptionsValidationException validation)
            {
                failures.Add(validation);
            }
            catch (TargetInvocationException ex) when (Hosting.ConfigurationValueError.TryDescribe(ex.InnerException, out _))
            {
                failures.Add(ex.InnerException!);
            }
        }

        return failures;
    }

    /// <summary>Renders rows as aligned lines.</summary>
    public static IEnumerable<string> Render(IReadOnlyList<(string Key, string Value)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        int width = Math.Min(60, rows.Count == 0 ? 0 : rows.Max(static row => row.Key.Length));
        return rows.Select(row => row.Key.PadRight(width) + "  " + row.Value);
    }

    private static object? Resolve(IServiceProvider provider, Type type)
    {
        object options = provider.GetRequiredService(typeof(IOptions<>).MakeGenericType(type));
        return options.GetType().GetProperty(nameof(IOptions<object>.Value))!.GetValue(options);
    }

    private static void Append(List<(string Key, string Value)> rows, string key, object? value, int depth)
    {
        if (value is null || IsScalar(value.GetType()))
        {
            rows.Add((key, Format(value)));
            return;
        }

        if (value is IEnumerable sequence)
        {
            var items = sequence.Cast<object?>().Select(Format).ToList();
            rows.Add((key, items.Count == 0 ? "(none)" : string.Join(", ", items)));
            return;
        }

        if (depth == 0)
        {
            rows.Add((key, value.GetType().Name));
            return;
        }

        foreach (PropertyInfo property in value.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(static p => p.CanRead && p.GetIndexParameters().Length == 0)
            .OrderBy(static p => p.MetadataToken))
        {
            string child = key + ":" + property.Name;
            object? propertyValue = property.GetValue(value);
            if (IsSecret(property.Name))
            {
                rows.Add((child, propertyValue is null or "" ? "(not set)" : "(set; not shown)"));
            }
            else if (property.Name.EndsWith("ConnectionString", StringComparison.Ordinal) && propertyValue is string connection)
            {
                rows.Add((child, MaskConnectionString(connection)));
            }
            else
            {
                Append(rows, child, propertyValue, depth - 1);
            }
        }
    }

    private static bool IsSecret(string name) =>
        name.EndsWith("Password", StringComparison.Ordinal) || name.EndsWith("Secret", StringComparison.Ordinal);

    private static bool IsScalar(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(TimeSpan) ||
            t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(Guid) || t == typeof(Uri);
    }

    private static string Format(object? value) => value switch
    {
        null => "(not set)",
        "" => "(empty)",
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>The connection string with its password hidden; one that does not parse is not shown at all.</summary>
    internal static string MaskConnectionString(string connectionString)
    {
        if (connectionString.Length == 0)
        {
            return "(empty)";
        }

        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            foreach (string key in (string[])["Password", "Pwd"])
            {
                if (builder.ContainsKey(key))
                {
                    builder[key] = "hidden";
                }
            }

            return builder.ConnectionString;
        }
        catch (ArgumentException)
        {
            return "(does not parse as a connection string; not shown)";
        }
    }
}
