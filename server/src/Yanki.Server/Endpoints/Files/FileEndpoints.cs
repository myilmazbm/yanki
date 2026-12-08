using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// The M4 file routes (docs/protocol.md "Yükleme (T8)" and "İndirme ve önizleme (T11)"): the upload session (open, part,
/// state, complete, cancel) and the two downloads. Ownership: the routes, handler signatures, result unions and endpoint
/// metadata are frozen by m4-contracts (they produce the committed OpenAPI document). The upload bodies (this file) and
/// <see cref="UploadEndpointServices"/> are m4-files-upload's; the download bodies (<c>FileEndpoints.Download.cs</c>) and
/// <see cref="DownloadEndpointServices"/> are m4-files-download's. Every body answers <c>501 not_implemented</c> until
/// then.
/// </summary>
/// <remarks>
/// <para>As in the chat API: path ids are bound as strings (a malformed id answers like a well-formed unknown one,
/// <c>404 not_found</c>); the part number is bound as a string and parsed in the body (<c>400 bad_request</c>); request
/// bodies are read from <see cref="HttpContext.Request"/> (the open's JSON with <c>ChatHttp.ReadObjectAsync</c>, a part's
/// bytes streamed, never buffered whole); the <c>Accepts</c> metadata documents the body shapes. Errors are chat problems
/// (<see cref="ChatProblems"/>) with the file codes of the protocol; a share that cannot be reached is
/// <c>503 unavailable</c>.</para>
/// <para>A part's request body is limited per endpoint to <c>FileContract.PartBytes</c> (the body sets
/// <c>IHttpMaxRequestBodySizeFeature</c>); the host's default limit applies to every other route.</para>
/// </remarks>
public static partial class FileEndpoints
{
    /// <summary>OpenAPI tag of every upload and download endpoint.</summary>
    public const string Tag = "files";

    /// <summary>The upload routes' prefix (below <see cref="ChatEndpoints.RoutePrefix"/>).</summary>
    public const string UploadsPath = "/uploads";

    /// <summary>The header that carries a part's SHA-256 (RFC 9530): exactly <c>sha-256=:&lt;base64 of 32 bytes&gt;:</c>.</summary>
    public const string PartDigestHeader = "Content-Digest";

    private const string OctetStream = "application/octet-stream";

    /// <summary>
    /// Registers <see cref="UploadEndpointServices"/> and <see cref="DownloadEndpointServices"/> (with <c>TryAdd</c>, so
    /// tests can pre-register fakes); called from <c>ChatEndpointsRegistration.AddYankiChatEndpoints</c> (m4-contracts:
    /// <c>Modules.cs</c> is the lead's, who may move the call there).
    /// </summary>
    public static IServiceCollection AddYankiFileEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<UploadEndpointServices>(sp));
        services.TryAddSingleton(static sp => ActivatorUtilities.CreateInstance<DownloadEndpointServices>(sp));
        return services;
    }

    /// <summary>Maps the upload and download endpoints. Every endpoint requires a session.</summary>
    public static RouteGroupBuilder MapYankiFiles(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        RouteGroupBuilder group = endpoints.MapGroup(ChatEndpoints.RoutePrefix);
        group.RequireSession();
        group.WithTags(Tag);

        group.MapPost(UploadsPath, OpenUploadAsync)
            .WithName("FilesOpenUpload")
            .WithSummary("M4: opens an upload session for a file of a conversation, or for the thumbnail of such a file.")
            .Accepts<OpenUploadRequest>("application/json")
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status403Forbidden,
                StatusCodes.Status404NotFound,
                StatusCodes.Status410Gone,
                StatusCodes.Status422UnprocessableEntity);

        group.MapPut(UploadsPath + "/{id}/parts/{part}", PutPartAsync)
            .WithName("FilesPutPart")
            .WithSummary("M4: stores one numbered part (8 MiB but the last) with its SHA-256 in Content-Digest; a recorded part is answered from SQL.")
            .Accepts<Stream>(OctetStream)
            .ChatProblemResponses(
                StatusCodes.Status400BadRequest,
                StatusCodes.Status404NotFound,
                StatusCodes.Status409Conflict,
                StatusCodes.Status410Gone,
                StatusCodes.Status413PayloadTooLarge,
                StatusCodes.Status422UnprocessableEntity);

        group.MapGet(UploadsPath + "/{id}", GetUploadAsync)
            .WithName("FilesGetUpload")
            .WithSummary("M4: the upload as the server holds it: the recorded parts, completion, binding and the attachment's state.")
            .ChatProblemResponses(StatusCodes.Status404NotFound, StatusCodes.Status410Gone);

        group.MapPost(UploadsPath + "/{id}/complete", CompleteUploadAsync)
            .WithName("FilesCompleteUpload")
            .WithSummary("M4: completes an upload whose every part is recorded; repeatable, a repeat answers the same.")
            .ChatProblemResponses(StatusCodes.Status404NotFound, StatusCodes.Status409Conflict, StatusCodes.Status410Gone);

        group.MapDelete(UploadsPath + "/{id}", CancelUploadAsync)
            .WithName("FilesCancelUpload")
            .WithSummary("M4: cancels an upload that no message carries (open or completed).")
            .ChatProblemResponses(StatusCodes.Status404NotFound, StatusCodes.Status409Conflict);

        group.MapGet("/conversations/{id}/attachments/{attachmentId}", DownloadAsync)
            .WithName("FilesDownload")
            .WithSummary("M4: the file of a visible message, as an attachment download; Range supported.")
            .Produces<Stream>(StatusCodes.Status200OK, OctetStream)
            .Produces<Stream>(StatusCodes.Status206PartialContent, OctetStream)
            .Produces(StatusCodes.Status416RangeNotSatisfiable)
            .ChatProblemResponses(StatusCodes.Status404NotFound, StatusCodes.Status409Conflict)
            .Finally(static builder => WatchRefusedSend(builder, preview: false));

        group.MapGet("/conversations/{id}/attachments/{attachmentId}/preview", PreviewAsync)
            .WithName("FilesPreview")
            .WithSummary("M4: the thumbnail of a visible message's file (clean, or not scanned while the policy allows unscanned downloads), inline; Range supported.")
            .Produces<Stream>(StatusCodes.Status200OK, "image/jpeg", "image/png", "image/webp")
            .Produces<Stream>(StatusCodes.Status206PartialContent, "image/jpeg", "image/png", "image/webp")
            .Produces(StatusCodes.Status416RangeNotSatisfiable)
            .ChatProblemResponses(StatusCodes.Status404NotFound)
            .Finally(static builder => WatchRefusedSend(builder, preview: true));

        return group;
    }

    /// <summary>Opens an upload of a file, or of a file's thumbnail.</summary>
    // M4 (T8, T9): 201; order of answers: docs/protocol.md "Yükleme (T8)". The body is m4-files-upload's.
    internal static async Task<Results<Created<UploadResponse>, ProblemHttpResult>> OpenUploadAsync(
        HttpContext context,
        [FromServices] UploadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using System.Text.Json.JsonDocument? document = body.Document;
        if (body.TooLarge)
        {
            return ChatProblems.BodyTooLarge();
        }

        if (document is null || !Yanki.Files.Uploads.OpenUploadParser.TryParse(document.RootElement, out Yanki.Files.Uploads.OpenUpload? request))
        {
            return ChatProblems.BadRequest();
        }

        try
        {
            Yanki.Files.Uploads.UploadOutcome outcome = await services.Uploads.OpenAsync(principal.UserId, request, cancellationToken);
            return outcome.Upload is { } upload
                ? TypedResults.Created(UploadAnswers.Location(upload.Id), new UploadResponse(UploadAnswers.ToDto(upload)))
                : UploadAnswers.Problem(outcome.Refusal);
        }
        catch (Yanki.Core.Data.DataUnavailableException ex)
        {
            return UploadAnswers.Unavailable(services, "POST /api/v1/uploads", ex);
        }
    }

    /// <summary>Stores one part of an upload.</summary>
    // M4 (T8): 204; the body is m4-files-upload's.
    internal static async Task<Results<NoContent, ProblemHttpResult>> PutPartAsync(
        string id,
        string part,
        HttpContext context,
        [FromServices] UploadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid uploadId))
        {
            return ChatProblems.NotFound();
        }

        // The endpoint's body limit is the part size (Kestrel answers a larger body 413); the body is streamed, never buffered.
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = Yanki.Core.Files.FileContract.PartBytes;
        }

        Microsoft.Extensions.Primitives.StringValues digest = context.Request.Headers[PartDigestHeader];
        try
        {
            Yanki.Files.Uploads.UploadRefusal refusal = await services.Uploads.PutPartAsync(
                principal.UserId,
                uploadId,
                part,
                digest.Count == 1 ? digest[0] : null,
                context.Request.ContentLength,
                context.Request.Body,
                cancellationToken);
            return refusal == Yanki.Files.Uploads.UploadRefusal.None ? TypedResults.NoContent() : UploadAnswers.Problem(refusal);
        }
        catch (BadHttpRequestException ex)
        {
            // The body broke the endpoint's limit or ended early; nothing of it was recorded.
            return ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? ChatProblems.BodyTooLarge() : ChatProblems.BadRequest();
        }
        catch (Yanki.Files.Uploads.UploadPartStalledException)
        {
            // The body brought no byte for FileContract.PartStallTimeout (docs/protocol.md "Durgun parça"). The part's gate
            // was left and nothing was recorded before this point. Aborting ends this request only: on HTTP/1.1 its
            // connection closes, on HTTP/2 only its stream is reset (RST_STREAM), the connection's other requests go on.
            // Nobody reads the answer below.
            context.Abort();
            return ChatProblems.BadRequest();
        }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away mid-body; nobody reads this answer and nothing was recorded.
            return ChatProblems.BadRequest();
        }
        catch (Yanki.Core.Data.DataUnavailableException ex)
        {
            return UploadAnswers.Unavailable(services, "PUT /api/v1/uploads/{id}/parts/{n}", ex);
        }
    }

    /// <summary>The upload as the server holds it.</summary>
    // M4 (T8): the body is m4-files-upload's.
    internal static async Task<Results<Ok<UploadResponse>, ProblemHttpResult>> GetUploadAsync(
        string id,
        HttpContext context,
        [FromServices] UploadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid uploadId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            Yanki.Files.Uploads.UploadOutcome outcome = await services.Uploads.GetAsync(principal.UserId, uploadId, cancellationToken);
            return outcome.Upload is { } upload
                ? TypedResults.Ok(new UploadResponse(UploadAnswers.ToDto(upload)))
                : UploadAnswers.Problem(outcome.Refusal);
        }
        catch (Yanki.Core.Data.DataUnavailableException ex)
        {
            return UploadAnswers.Unavailable(services, "GET /api/v1/uploads/{id}", ex);
        }
    }

    /// <summary>Completes an upload.</summary>
    // M4 (T8): repeatable; the body is m4-files-upload's.
    internal static async Task<Results<Ok<UploadResponse>, ProblemHttpResult>> CompleteUploadAsync(
        string id,
        HttpContext context,
        [FromServices] UploadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid uploadId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            Yanki.Files.Uploads.UploadOutcome outcome = await services.Uploads.CompleteAsync(principal.UserId, uploadId, cancellationToken);
            return outcome.Upload is { } upload
                ? TypedResults.Ok(new UploadResponse(UploadAnswers.ToDto(upload)))
                : UploadAnswers.Problem(outcome.Refusal);
        }
        catch (Yanki.Core.Data.DataUnavailableException ex)
        {
            return UploadAnswers.Unavailable(services, "POST /api/v1/uploads/{id}/complete", ex);
        }
    }

    /// <summary>Cancels an upload no message carries.</summary>
    // M4 (T8, T12): 204; the body is m4-files-upload's.
    internal static async Task<Results<NoContent, ProblemHttpResult>> CancelUploadAsync(
        string id,
        HttpContext context,
        [FromServices] UploadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid uploadId))
        {
            return ChatProblems.NotFound();
        }

        try
        {
            Yanki.Files.Uploads.UploadRefusal refusal = await services.Uploads.CancelAsync(principal.UserId, uploadId, cancellationToken);
            return refusal == Yanki.Files.Uploads.UploadRefusal.None ? TypedResults.NoContent() : UploadAnswers.Problem(refusal);
        }
        catch (Yanki.Core.Data.DataUnavailableException ex)
        {
            return UploadAnswers.Unavailable(services, "DELETE /api/v1/uploads/{id}", ex);
        }
    }

    /// <summary>The wave-0 answer of a body its package has not written yet.</summary>
    private static Task<Results<TOk, ProblemHttpResult>> Pending<TOk>()
        where TOk : IResult =>
        Task.FromResult<Results<TOk, ProblemHttpResult>>(ChatProblems.NotImplemented());
}
