using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Yanki.Identity.Sessions;

/// <summary>
/// Hands session use from the request path to the background writer. Never blocks and never throws:
/// when the queue is full the use is dropped, and the next request of that session after
/// <see cref="SessionOptions.LastSeenWriteInterval"/> queues it again.
/// </summary>
internal sealed class SessionActivityQueue
{
    /// <summary>Sessions waiting for their activity write.</summary>
    internal const int Capacity = 16_384;

    private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    /// <summary>Queues a session for its activity write; false when the queue is full.</summary>
    public bool TryEnqueue(Guid sessionId) => _channel.Writer.TryWrite(sessionId);

    internal ChannelReader<Guid> Reader => _channel.Reader;
}

/// <summary>
/// Writes queued session use to SQL (<c>last_seen_at</c> and the sliding expiry), many sessions per
/// statement, off the request path. A failed write is logged and dropped; the session is queued
/// again on its next use after the write interval.
/// </summary>
internal sealed class SessionActivityWriter(
    SessionActivityQueue queue,
    SqlSessionStore store,
    IOptions<SessionOptions> options,
    TimeProvider timeProvider,
    ILogger<SessionActivityWriter> logger) : BackgroundService
{
    /// <summary>Most sessions one statement updates.</summary>
    internal const int BatchSize = 500;

    private readonly SessionOptions _options = options.Value;

    /// <summary>Writes one batch: everything queued right now, up to <see cref="BatchSize"/>.</summary>
    internal async Task<int> FlushOnceAsync(CancellationToken cancellationToken)
    {
        var batch = new HashSet<Guid>();
        while (batch.Count < BatchSize && queue.Reader.TryRead(out Guid sessionId))
        {
            batch.Add(sessionId);
        }

        if (batch.Count == 0)
        {
            return 0;
        }

        DateTime now = IdentitySql.Truncate(timeProvider.GetUtcNow());
        return await store.TouchAsync(batch, now, _options.SlidingLifetime, _options.AbsoluteLifetime, cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A failed activity write must not stop the writer; it is logged and the next use queues the session again.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await queue.Reader.WaitToReadAsync(stoppingToken))
            {
                try
                {
                    await FlushOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    SessionsLog.ActivityWriteFailed(logger, ex);
                }

                if (_options.ActivityFlushInterval > TimeSpan.Zero)
                {
                    await Task.Delay(_options.ActivityFlushInterval, timeProvider, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is stopping; what is still queued is written on the session's next use.
        }
    }
}
