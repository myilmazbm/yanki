using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Data;
using Yanki.Data.Updates;
using Yanki.Server.Cli.Updates;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Updates;

/// <summary>
/// M4 (T5, T6): response of <c>GET /updates/desktop/manifest</c>: the stored signed envelope with the highest
/// <c>sequence</c> (a withdrawal publishes a new one; docs/protocol.md "Güncellemeler (M4)"). The shell verifies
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
/// <see cref="UpdateEndpointServices"/> are m4-updates-server's (the release rows live in SQL, <c>desktop_releases</c>,
/// and the envelopes in <c>desktop_update_envelopes</c>; <see cref="IDesktopUpdateStore"/>). Mapped on <c>api</c> nodes
/// only, like every client route.
/// </summary>
/// <remarks>
/// What one request costs: the manifest is one clustered-key backward seek (<c>TOP (1) … ORDER BY sequence DESC</c>) on a
/// table of a few rows; the package is one key seek on <c>desktop_releases</c> without the package column, and the bytes
/// of an offered version come from the node's cache of the package (filled from SQL once per version and node; see
/// <see cref="SqlDesktopUpdateStore"/> for why such a request does not stream from SQL, and for the gated stream every
/// other version gets).
/// </remarks>
public static class UpdateEndpoints
{
    /// <summary>OpenAPI tag of the update endpoints.</summary>
    public const string Tag = "updates";

    /// <summary>Route prefix of the desktop updates (outside <c>/api/v1</c>: the shell reads it before any session).</summary>
    public const string RoutePrefix = "/updates/desktop";

    /// <summary>
    /// The package's media type: no installer type (T5 (a); docs/spike-desktop.md: WebView2 holds a download it takes for
    /// an installer at 100 % and never finishes it). The shell names the file when it installs.
    /// </summary>
    public const string PackageMediaType = "application/octet-stream";

    /// <summary>
    /// The file name of a package's <c>Content-Disposition: attachment</c> (T5 (a)): no <c>.msi</c> or <c>.exe</c>
    /// extension, for the same reason as <see cref="PackageMediaType"/>.
    /// </summary>
    /// <param name="version">The release's <c>MAJOR.MINOR.BUILD</c>.</param>
    public static string PackageFileName(string version) => $"yanki-desktop-{version}.bin";

    /// <summary>The manifest's <c>Cache-Control</c>: every check asks the node again.</summary>
    public const string ManifestCacheControl = "no-cache";

    /// <summary>The package's <c>Cache-Control</c>: a version's bytes never change.</summary>
    public const string PackageCacheControl = "public, max-age=31536000, immutable";

    /// <summary>
    /// Registers <see cref="UpdateEndpointServices"/> and <see cref="IDesktopUpdateStore"/> (m4-updates-server's one
    /// registration: the routes and <c>yanki updates publish | withdraw | list</c> resolve the same store); called from
    /// <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c> (m4-contracts: <c>Modules.cs</c> is the lead's, who may move
    /// the call there). Also binds <see cref="UpdatesOptions"/> from <c>Yanki:Updates</c> with startup validation (the
    /// commands read it; <c>yanki config validate</c> shows and checks it).
    /// </summary>
    public static IServiceCollection AddYankiUpdateEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!services.Any(static d => d.ServiceType == typeof(IValidateOptions<UpdatesOptions>)))
        {
            // Bound once: a second Bind would append the list's items again.
            services.AddSingleton<IValidateOptions<UpdatesOptions>, ValidateUpdatesOptions>();
            services.AddOptions<UpdatesOptions>()
                .BindConfiguration(UpdatesOptions.SectionName)
                .ValidateOnStart();
        }

        services.TryAddSingleton<IDesktopUpdateStore>(static sp => ActivatorUtilities.CreateInstance<SqlDesktopUpdateStore>(sp));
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
            .WithSummary("M4: the signed manifest with the highest sequence (no-cache).")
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

    /// <summary>The signed manifest with the highest sequence.</summary>
    // M4 (T5, T6): the stored envelope with the highest sequence (a withdrawal's too), its bytes exactly as stored; 404 when
    // none is stored; 503 when SQL cannot be reached. No-cache on every answer, so no proxy keeps a 404 or an old envelope.
    internal static async Task<Results<Ok<UpdateManifestEnvelope>, ProblemHttpResult>> GetManifestAsync(
        HttpContext context,
        [FromServices] UpdateEndpointServices services,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = ManifestCacheControl;
        StoredUpdateEnvelope? envelope;
        try
        {
            envelope = await services.Store.ReadLatestEnvelopeAsync(cancellationToken);
        }
        catch (DataUnavailableException ex)
        {
            services.Unavailable("GET /updates/desktop/manifest", ex);
            return ChatProblems.Unavailable();
        }

        if (envelope is null)
        {
            return ChatProblems.NotFound();
        }

        return TypedResults.Ok(new UpdateManifestEnvelope(
            1,
            envelope.KeyId,
            Convert.ToBase64String(envelope.Manifest),
            Convert.ToBase64String(envelope.Signature)));
    }

    /// <summary>The package of a published desktop release.</summary>
    // M4 (T5, T6): 404 for a version not published, withdrawn or not in canonical form; 503 when SQL cannot be reached
    // (or, for a version the two highest envelopes do not offer, when the node's stream gate is full). Always 200 with the
    // whole package (no Range, no conditional answer). An offered version is the node's cached copy, written from one
    // shared buffer: no copy per request, and no SQL connection held while a slow client reads.
    internal static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> GetPackageAsync(
        string version,
        HttpContext context,
        [FromServices] UpdateEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (!DesktopVersion.TryParse(version, out DesktopVersion parsed))
        {
            return ChatProblems.NotFound();
        }

        DesktopPackage? package;
        try
        {
            package = await services.Store.GetPackageAsync(parsed, cancellationToken);
        }
        catch (DataUnavailableException ex)
        {
            services.Unavailable("GET /updates/desktop/packages", ex);
            return ChatProblems.Unavailable();
        }

        if (package is null)
        {
            return ChatProblems.NotFound();
        }

        // The response disposes the content when the request ends, also when it ends before the body is written: a
        // streamed package holds a SQL connection and a slot of the node's stream gate until then.
        context.Response.RegisterForDisposeAsync(package.Content);
        IHeaderDictionary headers = context.Response.Headers;
        headers.ContentDisposition = $"attachment; filename=\"{PackageFileName(package.Version.ToString())}\"";
        headers.ETag = $"\"{Convert.ToHexStringLower(package.Sha256)}\"";
        headers.CacheControl = PackageCacheControl;
        headers.XContentTypeOptions = "nosniff";
        context.Response.ContentLength = package.Size;

        // No entity tag or date is handed to the result: it would answer If-None-Match or If-Range itself, and the protocol
        // says always 200.
        return TypedResults.File(package.Content, PackageMediaType, enableRangeProcessing: false);
    }
}

/// <summary>
/// Everything the update handler bodies depend on, injected as one parameter so that adding a dependency never changes a
/// frozen handler signature. m4-updates-server owns this file. Singleton, registered by
/// <see cref="UpdateEndpoints.AddYankiUpdateEndpoints"/>.
/// </summary>
public sealed class UpdateEndpointServices(
    TimeProvider time,
    ILogger<UpdateEndpointServices> logger,
    IDesktopUpdateStore store)
{
    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the update endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The release and envelope rows.</summary>
    public IDesktopUpdateStore Store { get; } = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>One line per second at most for the routes' 503 answers.</summary>
    public LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>Logs a 503 answer through <see cref="UnavailableGate"/>.</summary>
    public void Unavailable(string site, DataUnavailableException exception) =>
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
}
