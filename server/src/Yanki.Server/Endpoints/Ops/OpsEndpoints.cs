using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Chat;
using Yanki.Core.Configuration;
using Yanki.Core.Domain;
using Yanki.Core.Operations;
using Yanki.Data.Operations;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Ops;

/// <summary>
/// The M3 client error intake (T11; the loss audit's completion report, T12, P17 c). Ownership: route, signature,
/// result union and metadata frozen by m3-contracts-seams; the body and <see cref="OpsEndpointServices"/> are m3-ops'
/// (scrubbing, <c>IClientErrorSink</c>, <c>ILossAuditRecorder.Completed</c> for <c>audit_completed</c>, the bucket
/// <see cref="ChatRateBucket.ClientError"/>).
/// </summary>
public static class OpsEndpoints
{
    /// <summary>OpenAPI tag of the operations endpoints.</summary>
    public const string Tag = "ops";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Maps the intake. It requires a session.</summary>
    public static RouteGroupBuilder MapYankiOps(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapPost("/client-errors", ReportAsync)
            .WithName("ClientErrorsReport")
            .WithSummary("M3: one client error report, or the client's loss audit completion report.")
            .Accepts<ClientErrorRequest>("application/json")
            .WithMetadata(new ChatRateLimitMetadata(ChatRateBucket.ClientError))
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status413PayloadTooLarge,
                StatusCodes.Status429TooManyRequests);

        return group;
    }

    /// <summary>Accepts a report (<c>204</c>). Order: body size (413), shape and kind (400), bucket (429), accept.</summary>
    /// <remarks>
    /// A report is scrubbed (<see cref="ClientErrorScrubber"/>) and queued for the batch writer; a full queue answers
    /// <c>503</c>. The completion report (<c>audit_completed</c>) is not stored as an error: its counts go to the loss
    /// audit's row of the session-day (and nowhere while the loss audit is off).
    /// </remarks>
    internal static async Task<Results<NoContent, ProblemHttpResult>> ReportAsync(
        HttpContext context,
        [FromServices] OpsEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        byte[]? body = await ReadBodyAsync(context.Request, services.Options.MaxClientErrorBytes, cancellationToken);
        if (body is null)
        {
            OperationsMetrics.ClientError(null, Refused);
            return ChatProblems.BodyTooLarge();
        }

        if (Parse(body) is not { } request)
        {
            OperationsMetrics.ClientError(null, Refused);
            return ChatProblems.BadRequest();
        }

        if (!services.Bucket.TryTake(principal.UserId, services.Options.ClientErrorsPerMinute / 60d, services.Options.ClientErrorBurst, out TimeSpan retryAfter))
        {
            OperationsMetrics.ClientError(request.Kind, "rate_limited");
            return ChatProblems.RateLimited(context, retryAfter);
        }

        DateTime now = services.Time.GetUtcNow().UtcDateTime;
        DevicePlatform platform = request.Platform ?? DevicePlatform.Unknown;
        string? appVersion = ClientErrorScrubber.AppVersion(request.AppVersion);

        if (request.Kind == ClientErrorKinds.AuditCompleted)
        {
            AuditCompletionDto audit = request.Audit!;
            if (services.LossAudit.Enabled)
            {
                services.LossAudit.Completed(new LossAuditCompletion(
                    new LossAuditSighting(principal.SessionId, principal.UserId, now),
                    platform,
                    appVersion,
                    audit.ConversationsChecked,
                    audit.Mismatches,
                    audit.FailedOperations));
            }

            OperationsMetrics.ClientError(request.Kind, services.LossAudit.Enabled ? "stored" : "dropped");
            return TypedResults.NoContent();
        }

        var report = new ClientErrorReport(
            principal.UserId,
            principal.SessionId,
            request.OccurredAt.UtcDateTime,
            now,
            platform,
            appVersion,
            request.Kind,
            ClientErrorScrubber.Message(request.Message),
            ClientErrorScrubber.Stack(request.Stack),
            ClientErrorScrubber.Context(request.Context));

        // The sink counts a full queue as dropped; the writer counts what it stores.
        return services.Sink.TryAccept(report) ? TypedResults.NoContent() : ChatProblems.Unavailable();
    }

    private const string Refused = "refused";

    /// <summary>The body, or null when it is over <paramref name="maxBytes"/> (413).</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength > maxBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        return buffer.ToArray();
    }

    /// <summary>The request when its shape is valid (kind from the closed set, audit counts exactly with <c>audit_completed</c>); null otherwise (400).</summary>
    internal static ClientErrorRequest? Parse(ReadOnlySpan<byte> body)
    {
        ClientErrorRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<ClientErrorRequest>(body, Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (request is null
            || request.Kind is null
            || request.Message is null
            || request.OccurredAt == default
            || !ClientErrorKinds.All.Contains(request.Kind, StringComparer.Ordinal)
            || request.Context is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
        {
            return null;
        }

        bool completion = request.Kind == ClientErrorKinds.AuditCompleted;
        if (completion != (request.Audit is not null))
        {
            return null;
        }

        if (request.Audit is { } audit && (audit.ConversationsChecked < 0 || audit.Mismatches < 0 || audit.FailedOperations < 0))
        {
            return null;
        }

        return request;
    }
}

/// <summary>
/// Everything the intake body depends on (one parameter). m3-ops owns this class and adds what the body needs. Singleton.
/// </summary>
public sealed class OpsEndpointServices(
    IOptions<OperationsOptions> options,
    ILossAuditRecorder lossAudit,
    IClientErrorSink sink,
    TimeProvider time,
    ILogger<OpsEndpointServices> logger)
{
    /// <summary>The operations limits.</summary>
    public OperationsOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>Where completion reports go when the loss audit is on.</summary>
    public ILossAuditRecorder LossAudit { get; } = lossAudit ?? throw new ArgumentNullException(nameof(lossAudit));

    /// <summary>Where scrubbed reports go (the node's batch writer).</summary>
    public IClientErrorSink Sink { get; } = sink ?? throw new ArgumentNullException(nameof(sink));

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The per-user client error bucket of this node (<see cref="OperationsOptions.ClientErrorsPerMinute"/>, <see cref="OperationsOptions.ClientErrorBurst"/>).</summary>
    public TokenBucketSet<Guid> Bucket { get; } = new(time ?? throw new ArgumentNullException(nameof(time)));

    /// <summary>The log of the intake (never the report's text).</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}

/// <summary>Services of the intake; called once from <c>Modules.AddModules</c>. m3-ops owns the body.</summary>
public static class OpsEndpointsRegistration
{
    /// <summary>Registers <see cref="OpsEndpointServices"/>.</summary>
    public static IServiceCollection AddYankiOpsEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<OpsEndpointServices>(sp));
        return services;
    }
}
