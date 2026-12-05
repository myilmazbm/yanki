using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Core.Identity;
using Yanki.Identity.Authorization;
using Yanki.Server.Endpoints.Files;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>
/// M4 (K5, K7, T13; docs/protocol.md "Dosya yönetimi (M4)"): the file policy and the lists of harmful, unscannable and
/// not scanned files under <c>/api/v1/admin/files</c>, mapped on the admin group of <see cref="AdminM3Endpoints"/> (session,
/// an <see cref="AuthzAction"/>, the admin API's problem body). Ownership: routes, signatures and metadata frozen by
/// m4-contracts with the OpenAPI document; the bodies and <see cref="AdminFileEndpointServices"/> are m4-admin-files'
/// (wave 2). Every body answers <c>501 not_implemented</c> until then. K11 (a): no answer carries a file's name or content.
/// </summary>
public static class AdminFileEndpoints
{
    /// <summary>Registers <see cref="AdminFileEndpointServices"/>; called from <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c>.</summary>
    public static IServiceCollection AddYankiAdminFileEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<AdminFileEndpointServices>(sp));
        return services;
    }

    /// <summary>Maps the file routes on the admin group (called at the end of <see cref="AdminM3Endpoints.MapYankiAdminM3"/>).</summary>
    internal static RouteGroupBuilder MapYankiAdminFiles(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.MapGet("/files/policy", GetPolicyAsync)
            .WithName("AdminGetFilePolicy")
            .WithSummary("M4: the file policy every node applies (file limit, blocked extensions, download of not scanned files).")
            .Problems()
            .RequireAuthz(AuthzAction.FilesRead);

        group.MapPut("/files/policy", SetPolicyAsync)
            .WithName("AdminSetFilePolicy")
            .WithSummary("M4: replaces the file policy (audited).")
            .Accepts<FilePolicyDto>("application/json")
            .Problems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.FilesPolicyWrite);

        group.MapGet("/files", ListFilesAsync)
            .WithName("AdminListFiles")
            .WithSummary("M4: files in one state (harmful, failed or not scanned), newest first, paged; never a name or content.")
            .Problems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.FilesRead);

        return group;
    }

    /// <summary>The file policy.</summary>
    // The body is m4-admin-files'.
    internal static Task<Results<Ok<FilePolicyDto>, ProblemHttpResult>> GetPolicyAsync(
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<FilePolicyDto>, ProblemHttpResult>>(AdminM3Http.NotImplemented());

    /// <summary>Replaces the file policy.</summary>
    // Answers the stored policy; the body is m4-admin-files'.
    internal static Task<Results<Ok<FilePolicyDto>, ProblemHttpResult>> SetPolicyAsync(
        HttpContext context,
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<FilePolicyDto>, ProblemHttpResult>>(AdminM3Http.NotImplemented());

    /// <summary>Query: <c>state</c> (<c>harmful</c>, <c>failed</c> or <c>not-scanned</c>), <c>limit</c>, <c>cursor</c>.</summary>
    // limit 1–500, default 100; the body is m4-admin-files'.
    internal static Task<Results<Ok<AdminFilesResponse>, ProblemHttpResult>> ListFilesAsync(
        string? state,
        string? limit,
        string? cursor,
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<AdminFilesResponse>, ProblemHttpResult>>(AdminM3Http.NotImplemented());

    /// <summary>Documents 401 and 403 (every admin endpoint), 503 and <paramref name="statusCodes"/> as admin problem responses.</summary>
    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder builder, params int[] statusCodes)
    {
        builder.ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        foreach (int statusCode in statusCodes)
        {
            builder.ProducesProblem(statusCode);
        }

        return builder.ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }
}

/// <summary>
/// Everything the admin file handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m4-admin-files owns this file. Singleton, registered by
/// <see cref="AdminFileEndpoints.AddYankiAdminFileEndpoints"/>.
/// </summary>
public sealed class AdminFileEndpointServices(TimeProvider time, ILogger<AdminFileEndpointServices> logger)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the admin file endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}
