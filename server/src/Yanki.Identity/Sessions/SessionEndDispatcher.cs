using Yanki.Core.Sessions;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Turns "these sessions ended" into the node's two reactions, in this order: drop them from the
/// node-local cache, then hand them to <see cref="ISessionConnectionCloser"/>. Every ended session is
/// passed on, whether or not this node holds a connection for it: the closer also records it for
/// handshakes that are still authenticating.
/// </summary>
/// <remarks>
/// The end poll reads revocations with an overlap, so it sees each revocation in several polls; the
/// dispatcher remembers what it already passed on (by session and database revocation time) until
/// the revocation falls out of the poll window, and passes each one on once. The local revoker
/// reports its own revocations here too, so the node that revokes closes at once instead of at its
/// next poll.
/// </remarks>
internal sealed class SessionEndDispatcher(SessionCache cache, IEnumerable<ISessionConnectionCloser> closers)
{
    private readonly ISessionConnectionCloser[] _closers = [.. closers];
    private readonly Dictionary<Guid, DateTime> _reported = [];
    private readonly Lock _gate = new();

    /// <summary>Number of revocations currently remembered (tests).</summary>
    internal int RememberedCount
    {
        get
        {
            lock (_gate)
            {
                return _reported.Count;
            }
        }
    }

    /// <summary>
    /// Passes on the revocations of one poll that were not passed on before, and forgets those that
    /// are older than <paramref name="windowFrom"/>, the lower bound of that poll's window.
    /// </summary>
    /// <returns>The number of sessions passed on.</returns>
    public int DispatchRevoked(IReadOnlyList<RevokedSession> revoked, DateTime windowFrom)
    {
        HashSet<Guid>? fresh = null;
        lock (_gate)
        {
            if (_reported.Count > 0)
            {
                foreach (KeyValuePair<Guid, DateTime> entry in _reported)
                {
                    if (entry.Value <= windowFrom)
                    {
                        _reported.Remove(entry.Key);
                    }
                }
            }

            foreach (RevokedSession session in revoked)
            {
                if (_reported.TryAdd(session.SessionId, session.RevokedAt))
                {
                    (fresh ??= []).Add(session.SessionId);
                }
            }
        }

        return fresh is null ? 0 : End(fresh, SessionEndReason.Revoked);
    }

    /// <summary>Passes on revocations this node made itself (<see cref="SessionRevoker"/>).</summary>
    public void DispatchLocalRevocations(IReadOnlyList<RevokedSession> revoked)
    {
        var fresh = new HashSet<Guid>();
        lock (_gate)
        {
            foreach (RevokedSession session in revoked)
            {
                if (_reported.TryAdd(session.SessionId, session.RevokedAt))
                {
                    fresh.Add(session.SessionId);
                }
            }
        }

        End(fresh, SessionEndReason.Revoked);
    }

    /// <summary>Passes on sessions whose expiry the poll found; expiry windows do not overlap.</summary>
    public int DispatchExpired(IReadOnlyList<Guid> expired) =>
        expired.Count == 0 ? 0 : End([.. expired], SessionEndReason.Expired);

    private int End(HashSet<Guid> sessionIds, SessionEndReason reason)
    {
        if (sessionIds.Count == 0)
        {
            return 0;
        }

        cache.Drop(sessionIds);
        foreach (ISessionConnectionCloser closer in _closers)
        {
            closer.CloseSessions(sessionIds, reason);
        }

        return sessionIds.Count;
    }
}
