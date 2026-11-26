using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Yanki.Identity.Secrets;

/// <summary>Says once at startup how the key ring is set up, so an unprotected one is never silent.</summary>
internal sealed partial class KeyRingStartupLog(KeyRingState state, ILogger<KeyRingStartupLog> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        switch (state.Mode)
        {
            case KeyRingMode.Protected:
                LogProtected(logger);
                break;
            case KeyRingMode.DevelopmentUnprotected:
                LogUnprotected(logger);
                break;
            default:
                LogUnavailable(logger, state.Problem ?? string.Empty);
                break;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information,
        Message = "Key ring: shared in SQL, protected with DPAPI-NG.")]
    private static partial void LogProtected(ILogger logger);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Warning,
        Message = "Key ring: shared in SQL WITHOUT encryption (Development, no Yanki:Identity:KeyRing:ProtectionDescriptor). Never use this outside development.")]
    private static partial void LogUnprotected(ILogger logger);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Information,
        Message = "Key ring: not configured; identity secrets are unavailable on this node. {Problem}")]
    private static partial void LogUnavailable(ILogger logger, string problem);
}
