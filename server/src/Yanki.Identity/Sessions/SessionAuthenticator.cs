using Microsoft.Extensions.Options;
using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The real <see cref="ISessionAuthenticator"/>: token shape check, node-local cache, one bounded SQL
/// lookup (batched with the lookups waiting at the same moment, <see cref="SessionLookupBatcher"/>). It judges the token only; the caller has already applied the Origin rule to a cookie.
/// </summary>
/// <remarks>
/// <para>Every token that cannot be used takes one of two paths, and neither tells an outsider more
/// than "no". A token that does not have the issuer's exact shape is refused without a lookup or a
/// write. Every well-formed token that is unknown, revoked, expired or belongs to a user who is not
/// active is refused by the same SQL statement returning no row, with no write.</para>
/// <para>A refused token never reaches the cache, the activity queue or a log. On a lookup that does
/// not finish within <see cref="SessionOptions.LookupTimeout"/> or fails in SQL the call throws
/// (temporarily unavailable), it never returns null for it.</para>
/// <para>Until the node's end poll has succeeded once, a well-formed token is not looked up either:
/// the call throws <see cref="SessionLookupUnavailableException"/> (temporarily unavailable). A session
/// accepted before that could be revoked before the poll's first window and never be closed here.</para>
/// <para>Development only: when the realtime module was configured with <c>AllowDevTokens</c> (which
/// the host refuses outside Development), Bearer tokens with the <c>dev:</c> prefix go to the
/// authenticator that module registered. A real token never contains a colon.</para>
/// </remarks>
internal sealed class SessionAuthenticator : ISessionAuthenticator
{
    /// <summary>Prefix of development tokens (<c>Yanki.Realtime.Sessions.DevTokenSessionAuthenticator</c>).</summary>
    internal const string DevelopmentTokenPrefix = "dev:";

    private readonly SessionLookupBatcher _lookups;
    private readonly SessionCache _cache;
    private readonly SessionActivityQueue _activity;
    private readonly SessionOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ISessionAuthenticator? _developmentFallback;
    private readonly SessionLookupMetrics? _metrics;

    public SessionAuthenticator(
        SessionLookupBatcher lookups,
        SessionCache cache,
        SessionActivityQueue activity,
        IOptions<SessionOptions> options,
        TimeProvider timeProvider,
        ISessionAuthenticator? developmentFallback = null,
        SessionLookupMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _lookups = lookups;
        _cache = cache;
        _activity = activity;
        _options = options.Value;
        _timeProvider = timeProvider;
        _developmentFallback = developmentFallback;
        _metrics = metrics;
    }

    /// <inheritdoc />
    public async ValueTask<SessionPrincipal?> AuthenticateAsync(SessionCredential credential, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_developmentFallback is not null &&
            credential.Kind == SessionCredentialKind.Bearer &&
            credential.Token is { } devToken &&
            devToken.StartsWith(DevelopmentTokenPrefix, StringComparison.Ordinal))
        {
            return await _developmentFallback.AuthenticateAsync(credential, cancellationToken);
        }

        if (!SessionToken.TryHash(credential.Token, out TokenHash hash))
        {
            return null;
        }

        DateTime now = IdentitySql.Truncate(_timeProvider.GetUtcNow());

        if (_cache.TryGet(hash, now) is { } cached)
        {
            if (cached.TryClaimActivityWrite(now, _options.LastSeenWriteInterval))
            {
                _activity.TryEnqueue(cached.Principal.SessionId);
            }

            return cached.Principal;
        }

        if (!_cache.PollSucceededOnce)
        {
            throw new SessionLookupUnavailableException("The session end poll has not succeeded yet on this node.");
        }

        _metrics?.CacheMiss(untrusted: !_cache.IsTrusted);
        long epoch = _cache.Epoch;
        ActiveSessionRow? row = await _lookups.FindAsync(hash.ToStoredForm(), cancellationToken);
        if (row is null)
        {
            return null;
        }

        var principal = new SessionPrincipal(row.SessionId, row.UserId, row.HomeDomain, row.DeviceId, row.DisplayName, row.IsOrgAdmin);
        var entry = new CachedSession(principal, row.ExpiresAt, now + _options.CacheEntryLifetime, row.LastSeenAt);
        if (entry.TryClaimActivityWrite(now, _options.LastSeenWriteInterval))
        {
            _activity.TryEnqueue(row.SessionId);
        }

        _cache.Add(hash, entry, epoch);
        return principal;
    }
}
