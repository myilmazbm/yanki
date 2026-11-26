using System.Collections.Immutable;
using System.DirectoryServices.Protocols;
using System.Net;

namespace Yanki.Identity.Directory.Ldap;

/// <summary>
/// The LDAP wire, on <c>System.DirectoryServices.Protocols</c>: applies a <see cref="LdapConnectionPlan"/>,
/// binds, and sends one paged search request at a time. Deliberately thin, so the lab can check it
/// line by line; everything that decides anything lives above <see cref="ILdapConnector"/>.
/// </summary>
/// <remarks>
/// The library is synchronous; each call runs on the thread pool with the plan's timeout set both on
/// the connection and on the request. The server certificate of LDAPS is validated by Windows against
/// the machine's trust store (no override). Windows only, like production.
/// </remarks>
internal sealed class ProtocolsLdapConnector : ILdapConnector
{
    public async ValueTask<ILdapConnection> ConnectAsync(LdapConnectionPlan plan, LdapCredential credential, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(credential);

        LdapConnection connection = CreateConnection(plan, credential);
        try
        {
            await Task.Run(connection.Bind, cancellationToken).WaitAsync(plan.Timeout, cancellationToken);
            return new Connection(connection, plan.Timeout);
        }
        catch (Exception ex) when (Translate(ex) is { } translated)
        {
            connection.Dispose();
            throw translated;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds the unbound connection with every option the security rules require. Separate so a
    /// test can read the options back without a server.
    /// </summary>
    internal static LdapConnection CreateConnection(LdapConnectionPlan plan, LdapCredential credential)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The directory connector runs on Windows only.");
        }

        LdapBindMethod method = plan.BindMethodFor(credential);
        if (method == LdapBindMethod.Simple && !plan.UseSsl)
        {
            // LdapConnectionPlan never produces this; checked again where the password would leave.
            throw new InvalidOperationException("A simple bind is only allowed over TLS.");
        }

        NetworkCredential? network = credential switch
        {
            LdapCredential.AccountCredential account when string.IsNullOrEmpty(account.Password) =>
                throw new InvalidOperationException("An empty password is never sent to a directory."),
            LdapCredential.AccountCredential account => new NetworkCredential(account.UserName, account.Password),
            _ => null,
        };

        var identifier = new LdapDirectoryIdentifier([.. plan.Servers], plan.Port, fullyQualifiedDnsHostName: true, connectionless: false);
        var connection = new LdapConnection(identifier, network, method == LdapBindMethod.Simple ? AuthType.Basic : AuthType.Negotiate)
        {
            AutoBind = false,
            Timeout = plan.Timeout,
        };

        LdapSessionOptions session = connection.SessionOptions;
        session.ProtocolVersion = 3;
        session.ReferralChasing = ReferralChasingOptions.None;
        session.SecureSocketLayer = plan.UseSsl;
        if (plan.SignAndSeal)
        {
            session.Signing = true;
            session.Sealing = true;
        }

        return connection;
    }

    /// <summary>Maps the library's exceptions to <see cref="LdapOperationException"/>; null for anything else.</summary>
    internal static LdapOperationException? Translate(Exception exception) => exception switch
    {
        LdapOperationException => null,
        LdapException ldap => LdapErrorMapper.Map(ldap.ErrorCode, ldap.ServerErrorMessage, ldap),
        DirectoryOperationException operation when operation.Response is { } response =>
            LdapErrorMapper.Map((int)response.ResultCode, response.ErrorMessage, operation),
        TimeoutException timeout => new LdapOperationException(LdapFailure.Unavailable, 85, null, timeout),
        DirectoryException directory => new LdapOperationException(LdapFailure.Unavailable, 0, null, directory),
        _ => null,
    };

    /// <summary>
    /// Refuses a search result that is not <see cref="ResultCode.Success"/>. With referral chasing off the
    /// library returns a referral (10) as an empty response without a paging cookie instead of throwing;
    /// taken as complete, that would read as "no users" and a sync would disable everyone.
    /// </summary>
    internal static void EnsureSuccess(ResultCode resultCode)
    {
        if (resultCode != ResultCode.Success)
        {
            throw new LdapOperationException(LdapFailure.Refused, (int)resultCode, null);
        }
    }

    private sealed class Connection(LdapConnection connection, TimeSpan timeout) : ILdapConnection
    {
        public async ValueTask<LdapPage> SearchPageAsync(LdapSearch search, ImmutableArray<byte>? cookie, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(search);

            var request = new SearchRequest(search.BaseDn, search.Filter.ToString(), SearchScope.Subtree, [.. search.Attributes])
            {
                TimeLimit = timeout,
            };
            var paging = new PageResultRequestControl(search.PageSize) { IsCritical = false };
            if (cookie is { IsDefaultOrEmpty: false } next)
            {
                paging.Cookie = [.. next];
            }

            request.Controls.Add(paging);

            SearchResponse response;
            try
            {
                response = (SearchResponse)await Task.Run(() => connection.SendRequest(request, timeout), cancellationToken)
                    .WaitAsync(timeout, cancellationToken);
            }
            catch (Exception ex) when (Translate(ex) is { } translated)
            {
                throw translated;
            }

            EnsureSuccess(response.ResultCode);
            var entries = new List<LdapEntry>(response.Entries.Count);
            foreach (SearchResultEntry entry in response.Entries)
            {
                var attributes = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase);
                foreach (string name in entry.Attributes.AttributeNames)
                {
                    attributes[name] = [.. entry.Attributes[name].GetValues(typeof(byte[])).Cast<byte[]>()];
                }

                entries.Add(new LdapEntry(entry.DistinguishedName, attributes));
            }

            byte[]? nextCookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie;
            return new LdapPage(entries, nextCookie is { Length: > 0 } ? [.. nextCookie] : null);
        }

        public ValueTask DisposeAsync()
        {
            connection.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
