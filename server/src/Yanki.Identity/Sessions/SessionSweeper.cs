using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Deletes sessions that ended (expired or revoked) more than
/// <see cref="SessionOptions.EndedSessionRetention"/> ago. Idempotent batched deletes on the expiry
/// and revocation indexes, so every node may run it; no leader is needed.
/// </summary>
internal sealed class SessionSweeper(
    SqlSessionStore store,
    IOptions<SessionOptions> options,
    TimeProvider timeProvider,
    ILogger<SessionSweeper> logger) : BackgroundService
{
    private readonly SessionOptions _options = options.Value;

    /// <summary>One sweep.</summary>
    /// <returns>The number of sessions deleted.</returns>
    internal async Task<int> SweepOnceAsync(CancellationToken cancellationToken)
    {
        DateTime cutoff = SqlSessionStore.Truncate(timeProvider.GetUtcNow() - _options.EndedSessionRetention);
        int deleted = await store.SweepAsync(cutoff, cancellationToken);
        if (deleted > 0)
        {
            SessionsLog.SweepCompleted(logger, deleted);
        }

        return deleted;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed sweep is retried at the next interval; it must not stop the host.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.SweepInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SweepOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    SessionsLog.SweepFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is stopping.
        }
    }
}
