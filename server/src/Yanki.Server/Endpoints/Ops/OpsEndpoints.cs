using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Operations;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Ops;

/// <summary>
/// The M3 client error intake (T11; the loss audit's completion report, T12, P17 c). Ownership: route, signature,
/// result union and metadata frozen by m3-contracts-seams; the body and <see cref="OpsEndpointServices"/> are m3-ops'
/// (scrubbing, <c>IClientErrorSink</c>, <c>ILossAuditRecorder.Completed</c> for <c>audit_completed</c>, the bucket
/// <see cref="ChatRateBucket.ClientError"/>). The body answers <c>501 not_implemented</c> until then.
/// </summary>
public static class OpsEndpoints
{
    /// <summary>OpenAPI tag of the operations endpoints.</summary>
    public const string Tag = "ops";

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
    internal static Task<Results<NoContent, ProblemHttpResult>> ReportAsync(
        HttpContext context,
        [FromServices] OpsEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<NoContent, ProblemHttpResult>>(ChatProblems.NotImplemented());
}

/// <summary>
/// Everything the intake body depends on (one parameter). m3-ops owns this class and adds what the body needs. Singleton.
/// </summary>
public sealed class OpsEndpointServices(
    IOptions<OperationsOptions> options,
    ILossAuditRecorder lossAudit,
    TimeProvider time,
    ILogger<OpsEndpointServices> logger)
{
    /// <summary>The operations limits.</summary>
    public OperationsOptions Options { get; } = (options ?? throw new ArgumentNullException(nameof(options))).Value;

    /// <summary>Where completion reports go when the loss audit is on.</summary>
    public ILossAuditRecorder LossAudit { get; } = lossAudit ?? throw new ArgumentNullException(nameof(lossAudit));

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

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
