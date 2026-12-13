using System.Data.Common;
using System.DirectoryServices.Protocols;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Yanki.Identity.Directory;
using Yanki.Identity.Directory.Ldap;
using Yanki.Identity.Sessions;

namespace Yanki.Identity;

/// <summary>
/// Tells an exception a place expects from its dependency (the directory and its transport, SQL and its client, a time-out,
/// a cancellation) from one it does not (m4-closing-debts, the lead's decision D1). The places that answer 503 after
/// catching broadly (the LDAP and the Negotiate sign-in, the session lookup) keep their answer; their own line is Warning
/// for an expected exception and Error, with the exception, for any other: the request line of a 503 is Warning, so a
/// programming defect there would otherwise leave no Error line at all.
/// </summary>
/// <remarks>
/// An explicit list, not a guess. <see cref="InvalidOperationException"/> is on the expected side only when SqlClient threw
/// it (its <see cref="Exception.Source"/> is SqlClient's assembly: the pool exhausted, a connection broken under a command)
/// or when it is the session lookup's own "not checked yet" (<see cref="SessionLookupUnavailableException"/>); one thrown by
/// any other code is a defect. A type not on the list is unexpected even when a dependency threw it.
/// </remarks>
internal static class DependencyFailures
{
    private static readonly string SqlClientAssembly = typeof(SqlConnection).Assembly.GetName().Name!;

    /// <summary>
    /// True for what SQL and its client, a time-out or a cancellation throw: <see cref="DbException"/> (and so
    /// <see cref="SqlException"/>), <see cref="TimeoutException"/>, <see cref="OperationCanceledException"/>, an
    /// <see cref="InvalidOperationException"/> SqlClient threw, and <see cref="SessionLookupUnavailableException"/>.
    /// </summary>
    /// <param name="exception">The exception caught.</param>
    public static bool IsExpectedFromSql(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception is DbException or TimeoutException or OperationCanceledException or SessionLookupUnavailableException ||
               (exception is InvalidOperationException && string.Equals(exception.Source, SqlClientAssembly, StringComparison.Ordinal));
    }

    /// <summary>
    /// True for what <see cref="IsExpectedFromSql"/> takes and what the directory and its transport throw:
    /// <see cref="LdapOperationException"/>, <see cref="DirectoryUnavailableException"/> and
    /// <see cref="DirectoryException"/> (LDAP's own exceptions, should one pass the connector's translation).
    /// </summary>
    /// <param name="exception">The exception caught.</param>
    public static bool IsExpectedFromDirectory(Exception exception) =>
        IsExpectedFromSql(exception) ||
        exception is LdapOperationException or DirectoryUnavailableException or DirectoryException;

    /// <summary>The level of a place's own line: Warning for an expected exception, Error for any other.</summary>
    /// <param name="expected">Whether the exception is one the place expects.</param>
    public static LogLevel LevelOf(bool expected) => expected ? LogLevel.Warning : LogLevel.Error;

    /// <summary>
    /// What a sign-in logs of an unexpected exception: its type and stack trace, and those of its inner exceptions, without
    /// any message. The call it was caught around carried the user's name and, for LDAP, the password; a message of any
    /// code below it may hold them, and neither is ever logged.
    /// </summary>
    /// <param name="exception">The exception caught.</param>
    public static Exception WithoutMessages(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new MessageWithheldException(exception);
    }
}

/// <summary>
/// An exception's type and stack trace (and its inner exceptions', the same way) without its message
/// (<see cref="DependencyFailures.WithoutMessages"/>). Only ever logged, never thrown.
/// </summary>
internal sealed class MessageWithheldException : Exception
{
    private const string Withheld = "(message withheld: it may carry a user name or a password)";

    private readonly string? _stackTrace;
    private readonly string _typeName = typeof(Exception).FullName!;

    public MessageWithheldException()
        : base(Withheld)
    {
    }

    public MessageWithheldException(string message)
        : base(message)
    {
    }

    public MessageWithheldException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal MessageWithheldException(Exception original)
        : base(Withheld, original.InnerException is { } inner ? new MessageWithheldException(inner) : null)
    {
        _typeName = original.GetType().FullName ?? original.GetType().Name;
        _stackTrace = original.StackTrace;
    }

    public override string? StackTrace => _stackTrace;

    public override string ToString()
    {
        var text = new System.Text.StringBuilder(_typeName).Append(": ").Append(Message);
        if (InnerException is { } inner)
        {
            text.Append(" ---> ").Append(inner).AppendLine().Append("   --- End of inner exception stack trace ---");
        }

        if (_stackTrace is not null)
        {
            text.AppendLine().Append(_stackTrace);
        }

        return text.ToString();
    }
}
