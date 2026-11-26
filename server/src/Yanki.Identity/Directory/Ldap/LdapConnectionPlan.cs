using System.Collections.Immutable;

namespace Yanki.Identity.Directory.Ldap;

/// <summary>How a bind authenticates.</summary>
internal enum LdapBindMethod
{
    /// <summary>Negotiate (Kerberos, NTLM fallback); signed and sealed unless the connection is TLS.</summary>
    Negotiate,

    /// <summary>LDAP simple bind; only ever over TLS (LDAPS).</summary>
    Simple,
}

/// <summary>
/// Where and how to connect, decided from the identity source's stored configuration only (never from
/// user input), so the server a sign-in contacts is always one an administrator configured.
/// </summary>
/// <remarks>
/// Invariants (docs/m1-plan.md section 4, LDAP): there is no unprotected transport, so a password
/// never crosses the wire in clear text: either TLS (<see cref="UseSsl"/>) or a Negotiate bind with
/// signing and sealing; a simple bind is chosen only over TLS. Referrals are never followed and every
/// operation has <see cref="Timeout"/> (both applied by the connector).
/// </remarks>
internal sealed record LdapConnectionPlan
{
    public LdapConnectionPlan(ImmutableArray<string> servers, int port, bool useSsl, TimeSpan timeout)
    {
        if (servers.IsDefaultOrEmpty)
        {
            throw new ArgumentException("A connection plan needs at least one configured server.", nameof(servers));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);

        Servers = servers;
        Port = port;
        UseSsl = useSsl;
        Timeout = timeout;
    }

    /// <summary>Configured servers (host names, or the domain's DNS name for the DC locator).</summary>
    public ImmutableArray<string> Servers { get; }

    public int Port { get; }

    /// <summary>LDAPS (TLS from the first byte). When false the bind is Negotiate with signing and sealing.</summary>
    public bool UseSsl { get; }

    /// <summary>Signing and sealing of a Negotiate bind: exactly when the transport is not TLS.</summary>
    public bool SignAndSeal => !UseSsl;

    /// <summary>Client-side limit of every bind and search.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>Builds the plan of a source.</summary>
    public static LdapConnectionPlan For(ActiveDirectorySourceConfig config, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(config);
        ImmutableArray<string> servers = !config.Servers.IsDefaultOrEmpty ? config.Servers : [config.Domain];
        return new LdapConnectionPlan(servers, config.EffectivePort, config.Transport == LdapTransport.Ldaps, timeout);
    }

    /// <summary>
    /// The bind method for <paramref name="credential"/>: the service identity always uses Negotiate; an
    /// explicit account uses a simple bind only over TLS, otherwise a signed and sealed Negotiate bind.
    /// </summary>
    public LdapBindMethod BindMethodFor(LdapCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        return credential is LdapCredential.AccountCredential && UseSsl ? LdapBindMethod.Simple : LdapBindMethod.Negotiate;
    }
}
