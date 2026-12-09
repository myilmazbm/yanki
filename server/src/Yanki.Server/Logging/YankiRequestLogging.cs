using Serilog.Events;
using Yanki.Server.Endpoints;

namespace Yanki.Server.Logging;

/// <summary>
/// Level selection for <c>UseSerilogRequestLogging</c>. Probes are polled every couple of seconds by
/// the load balancer and by the service watchdog; logging them would bury everything else.
/// </summary>
internal static class YankiRequestLogging
{
    /// <summary>Chooses the level a completed request is logged at.</summary>
    /// <param name="context">The request context.</param>
    /// <param name="elapsedMilliseconds">How long the request took.</param>
    /// <param name="exception">The unhandled exception, if any.</param>
    /// <returns>The level; <see cref="LogEventLevel.Verbose"/> effectively drops the entry.</returns>
    public static LogEventLevel GetLevel(HttpContext context, double elapsedMilliseconds, Exception? exception)
    {
        ArgumentNullException.ThrowIfNull(context);

        // M4 (m4-lab2-findings): a probe's request line is never written at Warning or above, whatever it answers: a not
        // ready node answers 503 to every probe, and a load balancer that asks every second would fill the Application log.
        // The node writes a line when its readiness changes instead (Endpoints.ReadinessLog); an exception the request
        // pipeline did not handle is still logged by the exception handler.
        if (IsProbe(context.Request.Path))
        {
            return LogEventLevel.Verbose;
        }

        return exception is not null || context.Response.StatusCode >= 500 ? LogEventLevel.Error : LogEventLevel.Information;
    }

    private static bool IsProbe(PathString path) =>
        path.Equals(YankiEndpoints.LivenessPath, StringComparison.OrdinalIgnoreCase) ||
        path.Equals(YankiEndpoints.ReadinessPath, StringComparison.OrdinalIgnoreCase);
}
