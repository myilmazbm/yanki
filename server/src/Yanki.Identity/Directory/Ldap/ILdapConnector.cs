using System.Collections.Immutable;

namespace Yanki.Identity.Directory.Ldap;

/// <summary>
/// The one seam between the directory code and the LDAP wire. Everything above it (paging, mapping,
/// sync, renames, nested groups, collisions) is tested against an in-memory directory; the wire
/// implementation (<see cref="ProtocolsLdapConnector"/>) only applies a <see cref="LdapConnectionPlan"/>,
/// binds, and sends one search page at a time, so it is small enough to be checked in the lab.
/// </summary>
internal interface ILdapConnector
{
    /// <summary>
    /// Opens a connection to one of <paramref name="plan"/>'s servers and binds with
    /// <paramref name="credential"/>.
    /// </summary>
    /// <exception cref="LdapOperationException">The bind was refused or the server could not be reached.</exception>
    ValueTask<ILdapConnection> ConnectAsync(LdapConnectionPlan plan, LdapCredential credential, CancellationToken cancellationToken);
}

/// <summary>A bound LDAP connection.</summary>
internal interface ILdapConnection : IAsyncDisposable
{
    /// <summary>
    /// Returns one page of <paramref name="search"/>. Pass the previous page's
    /// <see cref="LdapPage.Cookie"/> to continue; null starts the search.
    /// </summary>
    /// <exception cref="LdapOperationException">The search failed or timed out.</exception>
    ValueTask<LdapPage> SearchPageAsync(LdapSearch search, ImmutableArray<byte>? cookie, CancellationToken cancellationToken);
}

/// <summary>A subtree search.</summary>
/// <param name="BaseDn">Search base, from the source configuration (never built from parts).</param>
/// <param name="Filter">The filter tree.</param>
/// <param name="Attributes">Attributes to return.</param>
/// <param name="PageSize">Entries per page (simple paged results control, RFC 2696).</param>
internal sealed record LdapSearch(string BaseDn, LdapFilter Filter, ImmutableArray<string> Attributes, int PageSize);

/// <summary>One page of results.</summary>
/// <param name="Entries">The entries of this page.</param>
/// <param name="Cookie">Continuation cookie; null when this was the last page.</param>
internal sealed record LdapPage(IReadOnlyList<LdapEntry> Entries, ImmutableArray<byte>? Cookie);

/// <summary>One directory entry. Attribute names are compared case-insensitively; every value is raw bytes.</summary>
/// <param name="DistinguishedName">The entry's DN (informational; never parsed or concatenated).</param>
/// <param name="Attributes">Attribute values.</param>
internal sealed record LdapEntry(string DistinguishedName, IReadOnlyDictionary<string, IReadOnlyList<byte[]>> Attributes)
{
    /// <summary>Prints the attribute names only; values are personal data.</summary>
    public override string ToString() => $"LdapEntry {{ Attributes = {string.Join(",", Attributes.Keys)} }}";
}

/// <summary>Who binds.</summary>
internal abstract record LdapCredential
{
    private LdapCredential()
    {
    }

    /// <summary>The process identity (gMSA in production), with Negotiate.</summary>
    public static LdapCredential ServiceIdentity { get; } = new ServiceIdentityCredential();

    /// <summary>
    /// An explicit account: a user signing in, or the bind account of an untrusted forest (K6).
    /// </summary>
    /// <exception cref="ArgumentException">The password is empty: such a bind is an anonymous bind and "succeeds".</exception>
    public static LdapCredential Account(string userName, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("An empty password is never sent to a directory.", nameof(password));
        }

        return new AccountCredential(userName, password);
    }

    /// <summary>The process identity.</summary>
    internal sealed record ServiceIdentityCredential : LdapCredential
    {
        public override string ToString() => "ServiceIdentity";
    }

    /// <summary>A user name and password.</summary>
    internal sealed record AccountCredential(string UserName, string Password) : LdapCredential
    {
        /// <summary>Never prints the name or the password.</summary>
        public override string ToString() => "Account { <redacted> }";
    }
}

/// <summary>How an LDAP operation failed, as far as the caller needs to know.</summary>
internal enum LdapFailure
{
    /// <summary>Wrong user or password (or the user does not exist).</summary>
    InvalidCredentials,

    /// <summary>The account is disabled or expired.</summary>
    AccountDisabled,

    /// <summary>The account is locked out.</summary>
    AccountLocked,

    /// <summary>The password expired or must be changed.</summary>
    PasswordExpired,

    /// <summary>The server could not be reached, was busy, or did not answer in time.</summary>
    Unavailable,

    /// <summary>The server refused the operation for another reason (configuration, rights).</summary>
    Refused,
}

/// <summary>
/// A failed LDAP operation. The message carries the result code and the Active Directory sub-code only:
/// never a credential, a DN or a server diagnostic text.
/// </summary>
internal sealed class LdapOperationException : Exception
{
    public LdapOperationException(LdapFailure failure, int resultCode, string? subCode, Exception? innerException = null)
        : base(Describe(failure, resultCode, subCode), innerException)
    {
        Failure = failure;
        ResultCode = resultCode;
        SubCode = subCode;
    }

    public LdapOperationException()
        : this(LdapFailure.Refused, 0, null)
    {
    }

    public LdapOperationException(string message)
        : base(message)
    {
    }

    public LdapOperationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>What went wrong.</summary>
    public LdapFailure Failure { get; }

    /// <summary>LDAP result code (RFC 4511), 0 when not applicable.</summary>
    public int ResultCode { get; }

    /// <summary>Active Directory's <c>data xxx</c> sub-code of a bind failure, when present.</summary>
    public string? SubCode { get; }

    private static string Describe(LdapFailure failure, int resultCode, string? subCode) =>
        subCode is null
            ? $"LDAP operation failed: {failure} (result {resultCode})."
            : $"LDAP operation failed: {failure} (result {resultCode}, data {subCode}).";
}
