using Microsoft.Extensions.Options;
using Yanki.Core.Identity;
using Yanki.Identity.Directory.Ldap;

namespace Yanki.Identity.Directory;

/// <summary>
/// Opens the connections of a source: the sync connection (service identity, or the untrusted forest's
/// bind account whose password only <see cref="ISecretProtector"/> can read, K6) and a user's own bind.
/// The server always comes from the source's stored configuration.
/// </summary>
internal sealed class DirectoryConnections(ILdapConnector connector, ISecretProtector protector, IOptions<DirectoryOptions> options)
{
    private readonly DirectoryOptions _options = options.Value;

    /// <summary>The page size of paged searches.</summary>
    public int PageSize => _options.PageSize;

    /// <summary>Connects with the source's sync credential.</summary>
    public async ValueTask<ILdapConnection> ConnectForSyncAsync(ActiveDirectorySourceConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        LdapCredential credential = LdapCredential.ServiceIdentity;
        if (config.BindUser is not null)
        {
            if (config.BindPasswordProtected is null)
            {
                throw new FormatException("The source names a bind account but holds no protected password.");
            }

            string password = await protector.UnprotectAsync(config.BindPasswordProtected, cancellationToken);
            credential = LdapCredential.Account(config.BindUser, password);
        }

        return await connector.ConnectAsync(LdapConnectionPlan.For(config, _options.OperationTimeout), credential, cancellationToken);
    }

    /// <summary>Binds as the user (LDAP sign-in). The caller has already refused an empty password.</summary>
    public ValueTask<ILdapConnection> ConnectAsUserAsync(ActiveDirectorySourceConfig config, string userPrincipalName, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        return connector.ConnectAsync(
            LdapConnectionPlan.For(config, _options.OperationTimeout),
            LdapCredential.Account(userPrincipalName, password),
            cancellationToken);
    }
}
