using System.Globalization;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;
using Yanki.Server.Hosting;

namespace Yanki.Server.Logging;

/// <summary>
/// Serilog composition. Three sinks, all optional:
/// a human readable console (development), a rolling compact-JSON file (always, when the directory
/// is writable) and the Windows event log for warnings and above, with the node's few closing lines (services; see
/// <see cref="ApplicationLogClosingIds"/>).
/// </summary>
internal static class YankiLogging
{
    private const string ConsoleTemplate =
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";

    /// <summary>The framework's per-request lines ("Request starting HTTP/1.1 GET {url with query}"): never below Warning.</summary>
    internal const string HostingDiagnosticsCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>YARP's categories (the signalling proxy's library, M5): closed at every level (see <see cref="Configure"/>).</summary>
    internal const string ProxyLibraryCategory = "Yarp";

    /// <summary>File name pattern; Serilog inserts the date before the extension.</summary>
    public const string LogFileName = "yanki.log";

    /// <summary>Configures the logger used by the host.</summary>
    /// <param name="configuration">Serilog configuration to fill in.</param>
    /// <param name="options">Bound <c>Yanki:Logging</c> section.</param>
    /// <param name="node">Node identity used for enrichment.</param>
    /// <param name="isDevelopment">True in the Development environment.</param>
    /// <param name="isWindowsService">True when the process runs as a Windows service.</param>
    /// <param name="bindRefusals">
    /// The node's refused binds (M4, m4-bind-refused): an event whose exception is one of them (the host's own "Hosting failed
    /// to start", with the socket exception's stack and its text in the system's language) is dropped, because the start
    /// reports the refusal itself as one line with event 3854. Any other failed start is still logged in full.
    /// </param>
    public static void Configure(
        LoggerConfiguration configuration,
        LoggingOptions options,
        INodeInfo node,
        bool isDevelopment,
        bool isWindowsService,
        ListenerBindRecorder? bindRefusals = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(node);

        configuration
            .MinimumLevel.Is(ParseLevel(options.MinimumLevel))
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.Hosting.Lifetime", LogEventLevel.Information)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            // M5 (m5-media-proxy, T7): the media token travels in the signalling address's query. The framework's
            // "Request starting ..." line writes the query; it is closed by the override above, and named here so that it
            // stays closed if that override ever becomes a setting. YARP's forwarder writes the whole upstream address,
            // query included, at Information ("Proxying to ..."), and exception messages at Information: none of YARP's
            // categories is written at any level the node can be set to (it has no Fatal line). The proxy writes its own
            // lines instead (events 5400-5499: node, route, outcome, duration).
            .MinimumLevel.Override(HostingDiagnosticsCategory, LogEventLevel.Warning)
            .MinimumLevel.Override(ProxyLibraryCategory, LogEventLevel.Fatal)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Application", "yanki")
            .Enrich.WithProperty("MachineName", Environment.MachineName)
            .Enrich.WithProperty("NodeId", node.NodeId)
            // A value the binder cannot convert is reported once, as one line without the value, by the command line
            // (stderr, and as a service the event log and yanki-startup.log). The host's own "Hosting failed to start"
            // entry would carry the binder's message, which holds the raw value (it may be a secret under a wrong key).
            .Filter.ByExcluding(IsConfigurationValueError)
            // M4 (m4-lab2-findings): the health check service's own line per failing check and probe ("Health check sql
            // with status Unhealthy ...", Error) is not written at Warning or above; the node writes one line when its
            // readiness changes (event 3855 and the next two). Its lines below Warning stay.
            .Filter.ByExcluding(IsProbeCheckLine)
            // M5 (m5-media-proxy): with the override above, even a Fatal line of YARP's is not written.
            .Filter.ByExcluding(IsProxyLibraryLine);

        if (bindRefusals is not null)
        {
            // Error and above only: Kestrel's Warning that one loopback family of a localhost url could not be bound (the
            // node still serves on the other) stays in the log.
            configuration.Filter.ByExcluding(logEvent =>
                logEvent.Level >= LogEventLevel.Error && bindRefusals.IsRefusal(logEvent.Exception));
        }

        if (options.Console ?? isDevelopment)
        {
            configuration.WriteTo.Console(
                outputTemplate: ConsoleTemplate,
                formatProvider: CultureInfo.InvariantCulture);
        }

        var directory = ResolveDirectory(options.Directory);
        if (directory is not null)
        {
            configuration.WriteTo.File(
                formatter: new CompactJsonFormatter(),
                path: Path.Combine(directory, LogFileName),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: options.RetainedFileCount,
                rollOnFileSizeLimit: true,
                fileSizeLimitBytes: 256L * 1024 * 1024,
                shared: false);
        }

        if ((options.EventLog ?? isWindowsService) && OperatingSystem.IsWindows())
        {
            WriteToApplicationLog(configuration.WriteTo, WriteToEventLog);
        }
    }

    /// <summary>
    /// The Windows event log sink; what reaches it is decided by <see cref="IsApplicationLogEntry"/> and the level
    /// <see cref="WriteToApplicationLog"/> gives it.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void WriteToEventLog(Serilog.Configuration.LoggerSinkConfiguration sink, LogEventLevel minimumLevel) =>
        sink.EventLog(
            source: LoggingOptions.EventLogSourceName,
            manageEventSource: false,
            formatProvider: CultureInfo.InvariantCulture,
            restrictedToMinimumLevel: minimumLevel,
            eventIdProvider: new NodeEventIdProvider());

    /// <summary>
    /// The node's own Information lines the Application log admits by their id: each closes a Warning of the node's that
    /// went there before it, so a monitoring rule on the Warning can be closed from the same log (m4-lab2-findings, the lead's
    /// decisions): a 3855 of a node is closed by that node's next 3857 (ready), a 4000 by its next 4001 (the share available).
    /// Each is written once per start (the first ready answer, the first passing share check: a process cannot know what
    /// the one before it left open) and after that only after its Warning.
    /// </summary>
    internal static readonly int[] ApplicationLogClosingIds =
    [
        Core.Diagnostics.YankiLogEventIds.ReadinessReady,
        Core.Diagnostics.YankiLogEventIds.FileShareAvailableAgain,
    ];

    /// <summary>
    /// Writes to the Application log's sink what it takes: Warning and above except the request lines that stay in the
    /// node's own log (<see cref="IsNodeLogOnlyRequestLine"/>), and the node's closing lines
    /// (<see cref="ApplicationLogClosingIds"/>) at Information. Tests pass their own sink to see what the log would get.
    /// </summary>
    /// <param name="writeTo">The logger configuration's sinks.</param>
    /// <param name="sink">
    /// Adds the sink (the event log on a node) with the lowest level it may take: Information, so that the closing lines
    /// reach it. A test's sink takes the same level, so a sink restricted to Warning again would show in the test.
    /// </param>
    internal static LoggerConfiguration WriteToApplicationLog(
        Serilog.Configuration.LoggerSinkConfiguration writeTo,
        Action<Serilog.Configuration.LoggerSinkConfiguration, LogEventLevel> sink)
    {
        ArgumentNullException.ThrowIfNull(writeTo);
        ArgumentNullException.ThrowIfNull(sink);
        return writeTo.Logger(applicationLog =>
            sink(applicationLog.Filter.ByIncludingOnly(IsApplicationLogEntry).WriteTo, LogEventLevel.Information));
    }

    /// <summary>True for an event the Application log takes (see <see cref="WriteToApplicationLog"/>).</summary>
    /// <param name="logEvent">The event to test.</param>
    internal static bool IsApplicationLogEntry(LogEvent logEvent) =>
        logEvent.Level >= LogEventLevel.Warning ? !IsNodeLogOnlyRequestLine(logEvent) :
        logEvent.Level == LogEventLevel.Information &&
            NodeEventIdProvider.NodeId(logEvent) is int id &&
            Array.IndexOf(ApplicationLogClosingIds, id) >= 0;

    /// <summary>The category of the request log's lines (Serilog's request logging middleware).</summary>
    internal const string RequestLogCategory = "Serilog.AspNetCore.RequestLoggingMiddleware";

    /// <summary>
    /// True for a request line that stays in the node's own log (m4-closing-debts, the lead's decision D2): the line of a
    /// request answered 503 and the line that carries the cut mark (<see cref="YankiRequestLogging.CutProperty"/>), both
    /// Warning and without an exception. One per request and outside every rate gate, an outage would push everything else
    /// out of the Application log; the places that answered write their own rate-gated lines there. A request line with an
    /// exception, and the line of every other 5xx, still go there.
    /// </summary>
    /// <param name="logEvent">The event to test.</param>
    internal static bool IsNodeLogOnlyRequestLine(LogEvent logEvent) =>
        logEvent.Exception is null &&
        logEvent.Level < LogEventLevel.Error &&
        logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source) &&
        source is ScalarValue { Value: string category } &&
        string.Equals(category, RequestLogCategory, StringComparison.Ordinal) &&
        (logEvent.Properties.ContainsKey(YankiRequestLogging.CutProperty) ||
            (logEvent.Properties.TryGetValue("StatusCode", out LogEventPropertyValue? status) &&
                status is ScalarValue { Value: int code } &&
                (code == StatusCodes.Status503ServiceUnavailable ||
                    (logEvent.Properties.TryGetValue("RequestPath", out LogEventPropertyValue? path) &&
                        path is ScalarValue { Value: string requestPath } &&
                        requestPath.StartsWith('/') &&
                        YankiRequestLogging.IsMediaUpstreamFailure(new PathString(requestPath), code)))));

    /// <summary>Expands environment variables in a configured directory and makes the path absolute.</summary>
    /// <param name="configured">Raw <c>Yanki:Logging:Directory</c> value.</param>
    /// <returns>The absolute directory path.</returns>
    public static string ExpandDirectory(string configured)
    {
        var expanded = Environment.ExpandEnvironmentVariables(configured ?? string.Empty).Trim();
        return expanded.Length == 0
            ? Path.Combine(AppContext.BaseDirectory, "logs")
            : Path.GetFullPath(expanded);
    }

    /// <summary>
    /// Proves that this account can write to <paramref name="directory"/>: creates it if needed, then
    /// creates and deletes a small file. An existing directory is not enough; a gMSA without Modify on
    /// a pre-created directory gets a file sink that silently writes nothing.
    /// </summary>
    /// <param name="directory">Absolute directory path, as returned by <see cref="ExpandDirectory"/>.</param>
    /// <returns>Null when the directory is writable, otherwise the reason it is not.</returns>
    public static string? ProbeWritable(string directory)
    {
        var probe = Path.Combine(directory, ".yanki-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    /// <summary>True for a log event whose exception is (or wraps) the binder's conversion failure.</summary>
    /// <param name="logEvent">The event to test.</param>
    internal static bool IsConfigurationValueError(LogEvent logEvent) =>
        logEvent.Exception is not null && ConfigurationValueError.TryDescribe(logEvent.Exception, out _);

    /// <summary>The health check service's category (the framework's per-check line of every probe).</summary>
    internal const string HealthCheckCategory = "Microsoft.Extensions.Diagnostics.HealthChecks";

    /// <summary>True for a line of the health check service at Warning or above (decided per probe, so never an event).</summary>
    /// <param name="logEvent">The event to test.</param>
    internal static bool IsProbeCheckLine(LogEvent logEvent) =>
        logEvent.Level >= LogEventLevel.Warning &&
        logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source) &&
        source is ScalarValue { Value: string category } &&
        category.StartsWith(HealthCheckCategory, StringComparison.Ordinal);

    /// <summary>True for a line of YARP's (any level): it may carry the signalling address's query (M5, T7).</summary>
    /// <param name="logEvent">The event to test.</param>
    internal static bool IsProxyLibraryLine(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? source) &&
        source is ScalarValue { Value: string category } &&
        category.StartsWith(ProxyLibraryCategory, StringComparison.Ordinal) &&
        (category.Length == ProxyLibraryCategory.Length || category[ProxyLibraryCategory.Length] == '.');

    /// <summary>Parses a Serilog level name, falling back to Information.</summary>
    public static LogEventLevel ParseLevel(string? value) =>
        Enum.TryParse<LogEventLevel>(value, ignoreCase: true, out var level) ? level : LogEventLevel.Information;

    /// <summary>
    /// Creates the log directory if needed. Returns null when it cannot be created, so that a node
    /// with a misconfigured log path still starts and still logs to the other sinks;
    /// <c>yanki serve</c> logs a warning once the logger exists and <c>yanki doctor</c> reports the reason.
    /// </summary>
    private static string? ResolveDirectory(string configured)
    {
        var directory = ExpandDirectory(configured);

        try
        {
            System.IO.Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
