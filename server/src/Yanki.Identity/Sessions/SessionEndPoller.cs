using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Sessions;

/// <summary>
/// The end poll of decision K4. Every <see cref="SessionOptions.EndPollInterval"/> each node reads
/// from SQL, in one statement, the sessions revoked since its previous poll and those whose expiry
/// passed since then, drops them from its cache and closes their connections. Correctness rests on
/// SQL alone; the mesh of M2 will only make this faster.
/// </summary>
/// <remarks>
/// <para>Windows only move forward after a successful poll, so a failed poll loses nothing: the next
/// one reads the whole gap. Revocations are read against the database clock with an overlap
/// (<see cref="SessionOptions.EndPollOverlap"/>) for statements that committed after the previous
/// snapshot although their timestamp is older; expiries are read on the node clock, the clock the
/// authenticator judges them on.</para>
/// <para>The first poll starts the revocation window at the database's now minus the overlap and the
/// expiry window at the node's start. Nothing that ended earlier can be live here: the cache starts
/// empty, and <see cref="SessionAuthenticator"/> accepts no session from SQL (so no connection is
/// opened) until this first poll has succeeded, so every session the node accepts was read after the
/// first window began.</para>
/// </remarks>
internal sealed class SessionEndPoller(
    SqlSessionStore store,
    SessionCache cache,
    SessionEndDispatcher dispatcher,
    IOptions<SessionOptions> options,
    TimeProvider timeProvider,
    ILogger<SessionEndPoller> logger,
    SessionLookupMetrics? metrics = null) : BackgroundService
{
    /// <summary>Polls between two cache prunes (about a minute at the default interval).</summary>
    private const int PrunePeriod = 240;

    private readonly SessionOptions _options = options.Value;
    private DateTime? _revokedAfter;
    private DateTime _expiredAfter = IdentitySql.Truncate(timeProvider.GetUtcNow());
    private int _failures;
    private int _polls;

    /// <summary>One poll. Throws when SQL fails; the windows then stay where they were.</summary>
    internal async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        DateTime now = IdentitySql.Truncate(timeProvider.GetUtcNow());

        // The cache's trust is measured from here, before SQL is read: the poll's data is this old.
        long startedAt = timeProvider.GetTimestamp();

        // A poll that hangs must not hold the windows (and the cache's trust) forever.
        using var timeout = new CancellationTokenSource(_options.LookupTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        EndPollResult result;
        try
        {
            result = await store.PollEndedAsync(_revokedAfter, _options.EndPollOverlap, _expiredAfter, now, linked.Token);
        }
        catch (Exception) when (metrics is not null)
        {
            metrics.EndPollFinished(timeProvider.GetElapsedTime(startedAt), succeeded: false);
            throw;
        }

        metrics?.EndPollFinished(timeProvider.GetElapsedTime(startedAt), succeeded: true);

        // Drop and close before the cache is trusted again for this round.
        int revoked = dispatcher.DispatchRevoked(result.Revoked, result.RevocationFrom);
        int expired = dispatcher.DispatchExpired(result.Expired);
        if (revoked + expired > 0)
        {
            SessionsLog.EndPollReported(logger, revoked, expired);
        }

        _revokedAfter = result.DatabaseNow - _options.EndPollOverlap;
        _expiredAfter = now;
        cache.MarkPollSucceeded(startedAt);

        if (++_polls % PrunePeriod == 0)
        {
            cache.Prune(now);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "The poll must survive any SQL failure; it is logged once per failure streak and retried at the next tick.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.EndPollInterval, timeProvider);
        try
        {
            do
            {
                try
                {
                    await PollOnceAsync(stoppingToken);
                    if (_failures > 0)
                    {
                        SessionsLog.EndPollRecovered(logger, _failures);
                        _failures = 0;
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    if (_failures++ == 0)
                    {
                        SessionsLog.EndPollFailed(logger, ex);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is stopping.
        }
    }
}
