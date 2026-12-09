using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Hosting;

namespace Yanki.Server.Endpoints;

/// <summary>Liveness response of <c>GET /healthz</c>.</summary>
/// <param name="Status">Always <c>ok</c>; the endpoint answers as long as the process can serve.</param>
public sealed record LivenessResponse(string Status);

/// <summary>Response of <c>GET /api/v1/ping</c>.</summary>
/// <param name="Version">Informational version of yanki.exe.</param>
/// <param name="NodeId">Id of the node that answered.</param>
/// <param name="Roles">Roles the node runs, e.g. <c>["api","worker"]</c>.</param>
/// <param name="ServerTime">Server clock, used by clients to detect skew.</param>
/// <param name="PublicOrigin">
/// M4 (T1 (a)): the origin (<c>scheme://host[:port]</c>, the default port omitted) of <c>Yanki:Server:PublicUrl</c>;
/// omitted when no public url is configured. The desktop shell pins its bridge to an origin only when this value, fetched
/// by the shell itself from that origin, equals it (docs/protocol.md "Düğümün kendi kökeni (M4)").
/// </param>
public sealed record PingResponse(
    string Version,
    string NodeId,
    IReadOnlyList<string> Roles,
    DateTimeOffset ServerTime,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublicOrigin = null);

/// <summary>
/// The endpoints owned by the host itself. Module endpoints are mapped from
/// <see cref="Modules.MapModules(WebApplication)"/>.
/// </summary>
internal static class YankiEndpoints
{
    /// <summary>Liveness probe: is the process alive at all.</summary>
    public const string LivenessPath = "/healthz";

    /// <summary>Readiness probe: may the load balancer route traffic here.</summary>
    public const string ReadinessPath = "/readyz";

    /// <summary>Cheap authenticated-free identity endpoint used by operators and smoke tests.</summary>
    public const string PingPath = "/api/v1/ping";

    /// <summary>Tag every readiness health check must carry to be included in <see cref="ReadinessPath"/>.</summary>
    public const string ReadyTag = "ready";

    /// <summary>Maps the host endpoints.</summary>
    /// <param name="app">The built application.</param>
    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Liveness runs no checks on purpose: it answers "the process is up", nothing else.
        // A failing dependency must never make the service watchdog restart a healthy process.
        app.MapGet(LivenessPath, () => TypedResults.Ok(new LivenessResponse("ok")))
            .WithName("Liveness")
            .ExcludeFromDescription();

        // Exception messages can carry SQL logins and host names; anonymous callers only get them
        // on a development machine. The node logs a change of its readiness (ReadinessLog), not every failing probe.
        var includeErrors = app.Environment.IsDevelopment();

        // M4 (m4-lab2-findings): a probe's answer is not an event; the node writes a line when its readiness changes
        // (ReadinessLog), and neither the request line of a probe nor the framework's per-check line reaches Warning.
        var readiness = new ReadinessLog(
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ReadinessLog).FullName!),
            app.Services.GetRequiredService<TimeProvider>(),
            app.Services.GetRequiredService<INodeInfo>().StartedAt);
        app.MapHealthChecks(ReadinessPath, new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(ReadyTag),
            ResponseWriter = (context, report) =>
            {
                readiness.Observe(report);
                return WriteReadinessAsync(context, report, includeErrors);
            },
            AllowCachingResponses = false,
        });

        // Anonymous on every role. The public origin is read once: PublicUrl is not reloaded while the node runs.
        var publicOrigin = PublicOriginOf(app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.PublicUrl);
        app.MapGet(PingPath, (INodeInfo node, TimeProvider time) => TypedResults.Ok(new PingResponse(
            node.Version,
            node.NodeId,
            NodeRoles.Split(node.Roles),
            time.GetUtcNow(),
            publicOrigin)))
            .WithName("Ping");

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }
    }

    /// <summary>
    /// The serialized origin (RFC 6454) of an absolute http or https url: lower-case scheme and host, the port only when it
    /// is not the scheme's default, no trailing slash; null when the url is missing or not such a url.
    /// </summary>
    internal static string? PublicOriginOf(string? publicUrl)
    {
        if (string.IsNullOrWhiteSpace(publicUrl) ||
            !Uri.TryCreate(publicUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        string host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{host}"
            : string.Create(CultureInfo.InvariantCulture, $"{uri.Scheme}://{host}:{uri.Port}");
    }

    private static async Task WriteReadinessAsync(HttpContext context, HealthReport report, bool includeErrors)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 3),
            checks = report.Entries.Select(entry => includeErrors
                ? (object)new
                {
                    name = entry.Key,
                    status = entry.Value.Status.ToString(),
                    description = entry.Value.Description,
                    durationMs = Math.Round(entry.Value.Duration.TotalMilliseconds, 3),
                    error = entry.Value.Exception?.Message,
                }
                : new
                {
                    name = entry.Key,
                    status = entry.Value.Status.ToString(),
                    description = entry.Value.Description,
                    durationMs = Math.Round(entry.Value.Duration.TotalMilliseconds, 3),
                }),
        };

        await context.Response.WriteAsync(
            JsonSerializer.Serialize(payload, JsonSerializerOptions.Web),
            context.RequestAborted);
    }
}
