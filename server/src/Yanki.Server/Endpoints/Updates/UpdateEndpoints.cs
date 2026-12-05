using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Updates;

/// <summary>
/// M4 (T5, T6): response of <c>GET /updates/desktop/manifest</c>: the signed manifest as published. The shell verifies
/// <paramref name="Signature"/> over the bytes of <paramref name="Manifest"/> (base64-decoded) with a key compiled into it
/// before it parses them (docs/protocol.md "Güncellemeler (M4)").
/// </summary>
/// <param name="Format">1.</param>
/// <param name="KeyId">Which compiled-in key signed: 16 lower-case hex digits, the first 8 bytes of the SHA-256 of the public key's SubjectPublicKeyInfo DER.</param>
/// <param name="Manifest">The manifest's UTF-8 JSON bytes, standard base64 with padding.</param>
/// <param name="Signature">ECDSA P-256 with SHA-256 over those bytes, the 64-byte IEEE P1363 form (r ‖ s), standard base64 with padding.</param>
public sealed record UpdateManifestEnvelope(
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Format,
    string KeyId,
    string Manifest,
    string Signature);

/// <summary>
/// M4 (T5, T6): the desktop update routes (docs/protocol.md "Güncellemeler (M4)"): the signed manifest of the published
/// desktop release and its package, anonymous and read-only (both are signed twice and the version is not secret; one
/// channel in M4). Ownership: routes, signatures and metadata frozen by m4-contracts (OpenAPI document); the bodies and
/// <see cref="UpdateEndpointServices"/> are m4-updates-server's (the release rows live in SQL, <c>desktop_releases</c>).
/// Every body answers <c>501 not_implemented</c> until then. Mapped on <c>api</c> nodes only, like every client route.
/// </summary>
public static class UpdateEndpoints
{
    /// <summary>OpenAPI tag of the update endpoints.</summary>
    public const string Tag = "updates";

    /// <summary>Route prefix of the desktop updates (outside <c>/api/v1</c>: the shell reads it before any session).</summary>
    public const string RoutePrefix = "/updates/desktop";

    /// <summary>The package's media type.</summary>
    public const string PackageMediaType = "application/x-msi";

    /// <summary>
    /// Registers <see cref="UpdateEndpointServices"/>; called from <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c>
    /// (m4-contracts: <c>Modules.cs</c> is the lead's, who may move the call there).
    /// </summary>
    public static IServiceCollection AddYankiUpdateEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<UpdateEndpointServices>(sp));
        return services;
    }

    /// <summary>Maps the update endpoints. Anonymous.</summary>
    public static RouteGroupBuilder MapYankiUpdates(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(RoutePrefix);
        group.AllowAnonymous();
        group.WithTags(Tag);

        group.MapGet("/manifest", GetManifestAsync)
            .WithName("UpdatesGetManifest")
            .WithSummary("M4: the signed manifest of the published desktop release (no-cache).")
            .Produces<ChatProblem>(StatusCodes.Status404NotFound, "application/problem+json")
            .Produces<ChatProblem>(StatusCodes.Status503ServiceUnavailable, "application/problem+json");

        group.MapGet("/packages/{version}", GetPackageAsync)
            .WithName("UpdatesGetPackage")
            .WithSummary("M4: the package of a published desktop release (immutable).")
            .Produces<Stream>(StatusCodes.Status200OK, PackageMediaType)
            .Produces<ChatProblem>(StatusCodes.Status404NotFound, "application/problem+json")
            .Produces<ChatProblem>(StatusCodes.Status503ServiceUnavailable, "application/problem+json");

        return group;
    }

    /// <summary>The signed manifest of the published desktop release.</summary>
    // M4 (T5, T6): 404 when no release is published; the body is m4-updates-server's.
    internal static Task<Results<Ok<UpdateManifestEnvelope>, ProblemHttpResult>> GetManifestAsync(
        HttpContext context,
        [FromServices] UpdateEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<Ok<UpdateManifestEnvelope>, ProblemHttpResult>>(ChatProblems.NotImplemented());

    /// <summary>The package of a published desktop release.</summary>
    // M4 (T5, T6): 404 for a version not published; the body is m4-updates-server's. A stream, not a byte array: the
    // package (about 10-15 MB) is read from SQL with sequential access, and a whole copy per request on the large-object
    // heap would cost about 1.5 GB per node at 100 concurrent downloads after a release.
    internal static Task<Results<FileStreamHttpResult, ProblemHttpResult>> GetPackageAsync(
        string version,
        HttpContext context,
        [FromServices] UpdateEndpointServices services,
        CancellationToken cancellationToken) =>
        Task.FromResult<Results<FileStreamHttpResult, ProblemHttpResult>>(ChatProblems.NotImplemented());
}

/// <summary>
/// Everything the update handler bodies depend on, injected as one parameter so that adding a dependency never changes a
/// frozen handler signature. m4-updates-server owns this file. Singleton, registered by
/// <see cref="UpdateEndpoints.AddYankiUpdateEndpoints"/>.
/// </summary>
public sealed class UpdateEndpointServices(TimeProvider time, ILogger<UpdateEndpointServices> logger)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the update endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));
}
