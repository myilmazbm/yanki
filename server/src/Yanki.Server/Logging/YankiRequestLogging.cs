using Serilog;
using Serilog.Events;
using Yanki.Server.Endpoints;

namespace Yanki.Server.Logging;

/// <summary>
/// Level selection for <c>UseSerilogRequestLogging</c>, and the mark of a response the node cut on purpose. Probes are
/// polled every couple of seconds by the load balancer and by the service watchdog; logging them would bury everything
/// else.
/// </summary>
/// <remarks>
/// The levels say what happened (m4-closing-debts, the lead's decision): an unhandled exception and every 5xx other than
/// 503 is Error; a 503 is the node's deliberate "try again later" (SQL, the file share, the directory or a search node
/// away, a full queue) and is Warning; a response the node cut on purpose (<see cref="MarkCut"/>) is Warning with its
/// status as sent; everything else is Information.
/// </remarks>
internal static class YankiRequestLogging
{
    /// <summary>
    /// The request line's property that marks a response the node cut on purpose; its value says why. Absent on every other
    /// request line.
    /// </summary>
    public const string CutProperty = "ResponseCut";

    /// <summary>The reason of a download or preview cut because the file share became unavailable under its body.</summary>
    public const string CutShareUnavailable = "file share unavailable";

    private static readonly object CutKey = new();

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

        // An exception first: whatever status the request had set before it threw, an unhandled exception stays Error.
        if (exception is not null)
        {
            return LogEventLevel.Error;
        }

        int status = context.Response.StatusCode;
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            return LogEventLevel.Warning;
        }

        // M5 (m5-media-proxy): a media node that refused or did not answer is the proxy's 502 or 504 to a client that retries
        // every second or so; the proxy writes its own rate-gated line (event 5402), so the request line is Warning and stays
        // in the node's log (YankiLogging.IsNodeLogOnlyRequestLine), like a 503. The line never carries the query.
        if (IsMediaUpstreamFailure(context.Request.Path, status))
        {
            return LogEventLevel.Warning;
        }

        if (status >= 500)
        {
            return LogEventLevel.Error;
        }

        return context.Items.ContainsKey(CutKey) ? LogEventLevel.Warning : LogEventLevel.Information;
    }

    /// <summary>
    /// Marks the request as one whose response the node cut on purpose (<see cref="HttpContext.Abort"/> after the response
    /// started): its request line carries <see cref="CutProperty"/> with <paramref name="reason"/> and is written at Warning
    /// (<see cref="GetLevel"/>), its status as sent. Call it only on the path that cuts.
    /// </summary>
    /// <param name="context">The request context.</param>
    /// <param name="reason">Why the response was cut; a constant of a closed set, never a value of the request.</param>
    public static void MarkCut(HttpContext context, string reason)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[CutKey] = reason;
        context.RequestServices.GetService<IDiagnosticContext>()?.Set(CutProperty, reason);
    }

    /// <summary>The signalling proxy's prefix (M5, T7).</summary>
    internal static readonly PathString MediaPrefix = new("/media");

    /// <summary>True for the proxy's answer to a failed media node: 502 or 504 under <see cref="MediaPrefix"/>.</summary>
    /// <param name="path">The request path (never the query).</param>
    /// <param name="status">The response status.</param>
    internal static bool IsMediaUpstreamFailure(PathString path, int status) =>
        status is StatusCodes.Status502BadGateway or StatusCodes.Status504GatewayTimeout &&
        path.StartsWithSegments(MediaPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsProbe(PathString path) =>
        path.Equals(YankiEndpoints.LivenessPath, StringComparison.OrdinalIgnoreCase) ||
        path.Equals(YankiEndpoints.ReadinessPath, StringComparison.OrdinalIgnoreCase);
}
