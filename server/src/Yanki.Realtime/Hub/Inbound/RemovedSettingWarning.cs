using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Realtime.Configuration;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// M3 (m3-wave): at start, one warning when the configuration still holds M2's <c>Yanki:Realtime:ReplayMaxConcurrentReads</c>.
/// The key was folded into <see cref="RealtimeOptions.CatchUpMaxConcurrentReads"/> and is no longer read, so a node an
/// operator had tuned would otherwise drop to the new default without a sign (docs/configuration.md).
/// </summary>
internal sealed class RemovedSettingWarning(
    IConfiguration configuration,
    IOptions<RealtimeOptions> options,
    ILogger<RemovedSettingWarning> logger) : IHostedService
{
    /// <summary>The removed key, as an operator wrote it.</summary>
    internal const string RemovedKey = RealtimeOptions.SectionName + ":ReplayMaxConcurrentReads";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (configuration[RemovedKey] is not null)
        {
            InboundLog.RemovedReplayReadBound(logger, options.Value.CatchUpMaxConcurrentReads);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
