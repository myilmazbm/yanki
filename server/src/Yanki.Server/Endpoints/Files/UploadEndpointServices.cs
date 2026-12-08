using Microsoft.AspNetCore.Http.HttpResults;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Ids;
using Yanki.Data;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.Files.Uploads;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// Everything the upload handler bodies depend on, injected as one parameter so that adding a dependency never
/// changes a frozen handler signature. m4-files-upload owns this file. Singleton, registered by
/// <see cref="FileEndpoints.AddYankiFileEndpoints"/>; it composes the upload protocol (<see cref="FileUploads"/>) from
/// services the data layer and the files module already register, so the host needs no registration of its own for it.
/// <see cref="FileContentLoss"/> (the scanning module's; m4-files-av) ends an upload whose content the file system refused
/// or lost; without it (a host without the scanning module) those uploads keep the old answer, 503.
/// </summary>
public sealed class UploadEndpointServices
{
    /// <summary>Composes the upload path.</summary>
    public UploadEndpointServices(
        SqlConnectionSource connections,
        IBlobStore blobs,
        IFileShareStatus share,
        FilePolicyReader policy,
        IJobQueue jobs,
        UuidV7 ids,
        TimeProvider time,
        ILoggerFactory loggers,
        FileContentLoss? loss = null)
    {
        ArgumentNullException.ThrowIfNull(loggers);
        Time = time ?? throw new ArgumentNullException(nameof(time));
        Logger = loggers.CreateLogger<UploadEndpointServices>();
        Uploads = new FileUploads(new UploadStore(connections), blobs, share, policy, jobs, ids, time, loggers.CreateLogger<FileUploads>(), loss);
        UnavailableGate = new LogRateGate(DataFailureLog.Interval, time);
    }

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>The log of these endpoints (the reason of a 503; never a file name).</summary>
    public ILogger Logger { get; }

    /// <summary>The upload protocol.</summary>
    public FileUploads Uploads { get; }

    /// <summary>One line per second for the 503s of a database failure on these endpoints.</summary>
    public LogRateGate UnavailableGate { get; }
}

/// <summary>
/// How the upload handlers answer (docs/protocol.md "Yükleme (T8)", "Dosya hata kodları (M4)"): the wire objects of an
/// upload and one chat problem per refusal. The titles are fixed English text, one per code.
/// </summary>
internal static class UploadAnswers
{
    /// <summary>The <c>Location</c> of a created upload (its state route).</summary>
    public static string Location(Guid id) => $"{ChatEndpoints.RoutePrefix}{FileEndpoints.UploadsPath}/{id:D}";

    /// <summary>The problem of <paramref name="refusal"/>.</summary>
    public static ProblemHttpResult Problem(UploadRefusal refusal) => refusal switch
    {
        UploadRefusal.BadRequest => ChatProblems.BadRequest(),
        UploadRefusal.BodyTooLarge => ChatProblems.BodyTooLarge(),
        UploadRefusal.NotFound => ChatProblems.NotFound(),
        UploadRefusal.Expired => ChatProblems.Create(StatusCodes.Status410Gone, ChatProblems.Codes.UploadExpired, "Upload Expired"),
        UploadRefusal.Forbidden => ChatProblems.Forbidden(),
        UploadRefusal.LimitExceeded => ChatProblems.LimitExceeded(),
        UploadRefusal.TypeBlocked => ChatProblems.Create(StatusCodes.Status422UnprocessableEntity, ChatProblems.Codes.FileTypeBlocked, "File Type Blocked"),
        UploadRefusal.DigestMismatch => ChatProblems.Create(StatusCodes.Status422UnprocessableEntity, ChatProblems.Codes.PartDigestMismatch, "Part Digest Mismatch"),
        UploadRefusal.Conflict => ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.Conflict, "Conflict"),
        UploadRefusal.PartsMissing => ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.PartsMissing, "Parts Missing"),
        UploadRefusal.Unavailable => ChatProblems.Unavailable(),
        _ => throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "Not a refusal."),
    };

    /// <summary>A database failure: logged (rate-limited, no personal data) and answered 503.</summary>
    public static ProblemHttpResult Unavailable(UploadEndpointServices services, string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(services.Logger, services.UnavailableGate, site, exception, "answered 503");
        return ChatProblems.Unavailable();
    }

    /// <summary>The wire object of an upload.</summary>
    public static UploadStateDto ToDto(UploadView upload) => new(
        upload.Id,
        upload.ConversationId,
        upload.MediaType,
        upload.Size,
        upload.PartBytes,
        upload.ReceivedParts,
        upload.ExpiresAt,
        upload.Name,
        upload.PreviewOf,
        upload.Completed,
        upload.Bound,
        upload.Attachment is { } attachment
            ? new AttachmentDto(
                attachment.Id,
                attachment.Name,
                attachment.MediaType,
                attachment.Size,
                attachment.Width ?? 0,
                attachment.Height ?? 0,
                attachment.Placeholder,
                State(attachment.ScanStatus),
                attachment.HasPreview)
            : null,
        upload.Unavailable);

    /// <summary>The wire state of a stored scan status (the numbers are the wire's).</summary>
    public static AttachmentState State(ScanStatus status) => status switch
    {
        ScanStatus.Clean => AttachmentState.Clean,
        ScanStatus.Infected => AttachmentState.Harmful,
        ScanStatus.Failed => AttachmentState.Failed,
        ScanStatus.Skipped => AttachmentState.NotScanned,
        _ => AttachmentState.Scanning,
    };
}
