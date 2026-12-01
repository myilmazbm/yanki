using System.Reflection;
using System.Text.RegularExpressions;

namespace Yanki.Server.Hosting;

/// <summary>
/// Recognises the configuration binder's conversion failure (a value that is not a valid boolean, number, duration or
/// enumeration member for the setting it is bound to) and turns it into one line that names the key and what the key
/// expects, without the value (a value in the wrong key may be a secret). Every value kind fails through the same
/// binder exception, wherever the binding happens (the host's own sections, a module's probe while services are added,
/// the startup validation, a doctor check's constructor), so the command line handles them all in one place.
/// </summary>
internal static partial class ConfigurationValueError
{
    private static readonly string BinderAssembly = typeof(ConfigurationBinder).Assembly.GetName().Name!;

    /// <summary>
    /// Finds a binder conversion failure in <paramref name="exception"/> or anything it wraps and describes it, for
    /// example <c>Yanki:Operations:LossAuditEnabled: the value is not valid; expected true or false.</c>
    /// </summary>
    /// <param name="exception">The exception that ended a command (or a check).</param>
    /// <param name="line">The description; null when no binder failure was found.</param>
    public static bool TryDescribe(Exception? exception, [NotNullWhen(true)] out string? line)
    {
        InvalidOperationException? failure = Find(exception, depth: 0);
        if (failure is null)
        {
            line = null;
            return false;
        }

        Match match = FailedBindingPattern().Match(failure.Message);
        line = match.Success
            ? $"{match.Groups["key"].Value}: the value is not valid; expected {Expected(match.Groups["type"].Value)}."
            : "A configuration value could not be converted to the type of its setting (the binder named no key).";
        return true;
    }

    private static InvalidOperationException? Find(Exception? exception, int depth)
    {
        if (exception is null || depth > 8)
        {
            return null;
        }

        if (exception is InvalidOperationException invalid &&
            string.Equals(invalid.Source, BinderAssembly, StringComparison.Ordinal) &&
            invalid.Message.StartsWith("Failed to convert configuration value", StringComparison.Ordinal))
        {
            return invalid;
        }

        if (exception is AggregateException aggregate)
        {
            foreach (Exception inner in aggregate.InnerExceptions)
            {
                if (Find(inner, depth + 1) is { } found)
                {
                    return found;
                }
            }

            return null;
        }

        return Find(exception.InnerException, depth + 1);
    }

    /// <summary>What a value of the binder's target type looks like.</summary>
    /// <param name="typeName">The type as the binder printed it (<c>System.Boolean</c>, <c>System.Nullable`1[System.Int32]</c>).</param>
    internal static string Expected(string typeName)
    {
        Match nullable = NullablePattern().Match(typeName);
        string name = nullable.Success ? nullable.Groups["inner"].Value : typeName;
        string expected = name switch
        {
            "System.Boolean" => "true or false",
            "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
                or "System.Int64" or "System.UInt64" => "a whole number",
            "System.Single" or "System.Double" or "System.Decimal" => "a number with a dot as the decimal separator, such as 2.5",
            "System.TimeSpan" => "a duration such as 00:05:00 (hh:mm:ss) or 1.00:00:00 (d.hh:mm:ss)",
            "System.Guid" => "a GUID",
            "System.Uri" => "a URI",
            _ => EnumMembers(name) is { } members ? $"one of {members}" : $"a value of type {name}",
        };
        return nullable.Success ? expected + ", or nothing" : expected;
    }

    private static string? EnumMembers(string typeName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetType(typeName, throwOnError: false) is { IsEnum: true } type)
            {
                return string.Join(", ", Enum.GetNames(type));
            }
        }

        return null;
    }

    // The binder's Error_FailedBinding: "Failed to convert configuration value '{value}' at '{path}' to type '{type}'."
    // Matched from the end, so a value that itself holds quotes cannot shift the key.
    [GeneratedRegex(@" at '(?<key>[^']+)' to type '(?<type>[^']+)'\.$", RegexOptions.CultureInvariant)]
    private static partial Regex FailedBindingPattern();

    [GeneratedRegex(@"^System\.Nullable`1\[(?<inner>.+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex NullablePattern();
}
