using System.Data.Common;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Data.FileDownloads;
using Yanki.Files;
using Yanki.Files.Scanning;
using Yanki.Identity;
using Yanki.Server.Endpoints.Chat;
using Yanki.Server.Logging;

namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// M4 (T11): the download and preview bodies, m4-files-download's (routes and metadata: <c>FileEndpoints.cs</c>). Order
/// of answers: docs/protocol.md "İndirme ve önizleme (T11)".
/// </summary>
public static partial class FileEndpoints
{
    // Kept as // comments: a handler's XML summary is its OpenAPI summary, and that document is frozen.
    //
    // Order (docs/protocol.md "İndirme ve önizleme (T11)"), every request, nothing cached but the policy reader's own:
    //  1. one SQL read (SqlAttachmentDownloadReader) that returns a row only for a member who may see a bound file of a
    //     live message at or above the visibility bound (and, for the preview, a clean or not-scanned thumbnail of a file
    //     that is neither harmful nor unscannable) -> otherwise 404, the same body and the same work for every reason;
    //     a not-scanned thumbnail is then served only while the policy allows unscanned downloads, else the same 404;
    //  2. the file's state (download only): clean, or not scanned while the policy allows it (K5, read now), and its
    //     content present -> otherwise 409 file_unavailable;
    //  3. the share -> 503 (down, not configured, the object busy or any other share error at the open);
    //  4. the object matches its row (present, same length) -> otherwise 409 file_unavailable for the file, 404 for the
    //     preview (the contract gives the preview no 409);
    //  5. the object, streamed by FileStreamHttpResult (64 KiB copies, Range, If-Range by ETag, 416), never buffered.
    // Nothing is written to the response before step 5, so a refusal carries only the problem body and the pipeline's
    // headers, whatever the reason.

    private const string DownloadSite = "GET /api/v1/conversations/{id}/attachments/{attachmentId}";
    private const string PreviewSite = "GET /api/v1/conversations/{id}/attachments/{attachmentId}/preview";

    /// <summary>Attachments never change (protocol): a year, private, immutable.</summary>
    internal const string DownloadCacheControl = "private, max-age=31536000, immutable";

    /// <summary>The ASCII stand-in of a name that has no character the fallback keeps.</summary>
    internal const string FallbackFileName = "file";

    private const string Nosniff = "nosniff";

    /// <summary>The file of a visible message.</summary>
    // M4 (T11): 200, 206, 416.
    internal static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> DownloadAsync(
        string id,
        string attachmentId,
        HttpContext context,
        [FromServices] DownloadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId) || !ChatHttp.TryParseId(attachmentId, out Guid fileId))
        {
            return ChatProblems.NotFound();
        }

        AttachmentDownloadRow? row;
        try
        {
            row = await services.Reader.ReadFileAsync(conversationId, fileId, principal.UserId, cancellationToken);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable(DownloadSite, ex);
        }

        if (row is null)
        {
            return ChatProblems.NotFound();
        }

        bool allowed;
        try
        {
            allowed = await MayDownloadAsync(row, services.Policy, cancellationToken);
        }
        catch (DbException ex)
        {
            return services.Unavailable(DownloadSite, new DataUnavailableException(DataUnavailableException.DefaultMessage, ex));
        }
        catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Pool exhaustion is raised this way; ChatSql maps it to the same 503 for every other read.
            return services.Unavailable(DownloadSite, new DataUnavailableException(DataUnavailableException.DefaultMessage, ex));
        }

        if (!allowed)
        {
            return FileUnavailable();
        }

        return await ServeAsync(
            context,
            services,
            DownloadSite,
            fileId,
            row,
            FileContract.ServedMediaTypes.Contains(row.MediaType) ? row.MediaType : OctetStream,
            AttachmentDisposition(row.FileName ?? string.Empty),
            preview: false,
            cancellationToken);
    }

    /// <summary>The thumbnail of a visible message's file.</summary>
    // M4 (T9, T11): 200, 206, 416.
    internal static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> PreviewAsync(
        string id,
        string attachmentId,
        HttpContext context,
        [FromServices] DownloadEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return ChatProblems.Unauthenticated();
        }

        if (!ChatHttp.TryParseId(id, out Guid conversationId) || !ChatHttp.TryParseId(attachmentId, out Guid fileId))
        {
            return ChatProblems.NotFound();
        }

        AttachmentDownloadRow? row;
        try
        {
            row = await services.Reader.ReadPreviewAsync(conversationId, fileId, principal.UserId, cancellationToken);
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable(PreviewSite, ex);
        }

        // No usable, stored thumbnail of a visible file: the same 404 as every other reason (protocol: hasPreview false).
        // A not-scanned thumbnail follows K5 as a file does (m4-files-integration B3): served only while the policy allows
        // unscanned downloads; otherwise the same 404 (the contract gives the preview no 409).
        bool allowed;
        try
        {
            allowed = row is not null && await MayDownloadAsync(row, services.Policy, cancellationToken);
        }
        catch (DbException ex)
        {
            return services.Unavailable(PreviewSite, new DataUnavailableException(DataUnavailableException.DefaultMessage, ex));
        }
        catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return services.Unavailable(PreviewSite, new DataUnavailableException(DataUnavailableException.DefaultMessage, ex));
        }

        if (!allowed)
        {
            return ChatProblems.NotFound();
        }

        return await ServeAsync(
            context,
            services,
            PreviewSite,
            fileId,
            row!,
            FileContract.ThumbnailMediaTypes.Contains(row!.MediaType) ? row.MediaType : OctetStream,
            "inline",
            preview: true,
            cancellationToken);
    }

    /// <summary>
    /// Whether the file's state lets it out (docs/protocol.md "Durumların anlamı"): clean; or not scanned while the policy
    /// allows unscanned downloads (K5, read only for such a file, through <see cref="FilePolicyReader"/>'s cache). Pending,
    /// harmful and failed never; nor a file without its content or its digest.
    /// </summary>
    internal static async ValueTask<bool> MayDownloadAsync(AttachmentDownloadRow row, FilePolicyReader policy, CancellationToken cancellationToken)
    {
        if (!row.ContentPresent || row.Sha256 is not { Length: 32 })
        {
            return false;
        }

        return row.State switch
        {
            ScanStatus.Clean => true,
            ScanStatus.Skipped => (await policy.GetAsync(cancellationToken)).AllowUnscannedDownload,
            _ => false,
        };
    }

    private static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> ServeAsync(
        HttpContext context,
        DownloadEndpointServices services,
        string site,
        Guid fileId,
        AttachmentDownloadRow row,
        string contentType,
        string disposition,
        bool preview,
        CancellationToken cancellationToken)
    {
        if (!services.Share.IsAvailable)
        {
            return services.ShareUnavailable(site, services.Share.State == FileShareState.NotConfigured ? "not configured" : "known down");
        }

        // An object that does not match its row: the file answers 409 file_unavailable; the preview has no 409 in the
        // contract, so it answers the protocol's "no preview" 404.
        ProblemHttpResult ContentFault(string fault)
        {
            services.ContentFault(site, fileId, fault, preview ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict);
            return preview ? ChatProblems.NotFound() : FileUnavailable();
        }

        Stream? stream = null;
        long length;
        try
        {
            stream = await services.Blobs.OpenReadAsync(row.ObjectKey, cancellationToken);

            // Disposed with the response whatever happens to the result (FileStreamHttpResult disposes it too; twice is harmless).
            context.Response.RegisterForDisposeAsync(stream);
            length = stream.Length;
        }
        catch (BlobStoreUnavailableException)
        {
            // The store has already told the share status (IBlobStore's contract).
            return services.ShareUnavailable(site, "open failed");
        }
        catch (BlobNotFoundException)
        {
            return ContentFault("missing");
        }
        catch (BlobInfectedException ex) when (services.Loss is { } loss && ObjectOf(row.ObjectKey) is { } objectId)
        {
            // The server's real-time protection refused the stored object (m4-files-av (d) 1): the file (or the thumbnail)
            // ends harmful by the documented path, and the answer is what its new state gives: the file's 409, the
            // preview's 404.
            await loss.EndInfectedAsync(objectId, preview ? FileContentLoss.Sites.Preview : FileContentLoss.Sites.Download, ex.WindowsError, cancellationToken);
            return preview ? ChatProblems.NotFound() : FileUnavailable();
        }
        catch (BlobBusyException)
        {
            // A sharing or lock violation, or access denied (the object pending deletion, or the account lost its rights).
            return services.ShareUnavailable(site, "busy");
        }
        catch (IOException) when (!cancellationToken.IsCancellationRequested)
        {
            // Any other share error at the open (BlobStoreException), or the connection lost before the length was read.
            return services.ShareUnavailable(site, stream is null ? "open error" : "read error");
        }

        if (length != row.SizeBytes)
        {
            return ContentFault("length");
        }

        IHeaderDictionary headers = context.Response.Headers;
        headers.XContentTypeOptions = Nosniff;
        headers.CacheControl = DownloadCacheControl;
        headers.ContentDisposition = disposition;

        return TypedResults.Stream(
            stream,
            contentType,
            fileDownloadName: null,
            lastModified: null,
            entityTag: new EntityTagHeaderValue("\"" + Convert.ToHexStringLower(row.Sha256!) + "\""),
            enableRangeProcessing: true);
    }

    /// <summary>
    /// Wraps a download endpoint's request delegate (a <c>Finally</c> convention, after the delegate exists; the route, its
    /// handler and its metadata are unchanged) so that a send the file system refuses as infected after
    /// <see cref="FileStreamHttpResult"/> began copying (m4-files-av, the lead's decision 4) ends the object harmful. The
    /// bytes go exactly as before (the same stream, the same result); the wrapper only awaits the delegate and acts when
    /// it throws.
    /// </summary>
    internal static void WatchRefusedSend(EndpointBuilder builder, bool preview)
    {
        RequestDelegate send = builder.RequestDelegate
            ?? throw new InvalidOperationException("The download endpoint has no request delegate to watch.");
        builder.RequestDelegate = context => SendWatchedAsync(context, send, preview);
    }

    /// <summary>
    /// The download's delegate, and what happens when its send fails with the file system's "infected" answer (the object
    /// opened, then a read refused: the stream is the file system's own, so the code arrives untranslated): the object
    /// ends harmful by the same path as everywhere else (<see cref="FileContentLoss.EndInfectedAsync"/>: the next request
    /// is refused), and a response already started is cut (<see cref="HttpContext.Abort"/>), so no client can take the
    /// shortened body for the whole file. The exception then goes on as before (the server logs it; a response not yet
    /// started is the framework's 500). A send whose source the store reports unavailable ends quietly
    /// (<see cref="EndUnavailableSendAsync"/>). Any other failure is untouched.
    /// </summary>
    private static async Task SendWatchedAsync(HttpContext context, RequestDelegate send, bool preview)
    {
        try
        {
            await send(context);
        }
        catch (IOException ex) when (BlobInfectedException.IsInfected(ex))
        {
            try
            {
                await EndRefusedSendAsync(context, preview, BlobInfectedException.ErrorOf(ex));
            }
            finally
            {
                // Cut even when the verdict could not be written (SQL away): the body must never look whole.
                if (context.Response.HasStarted)
                {
                    context.Abort();
                }
            }

            throw;
        }
        catch (BlobStoreUnavailableException)
        {
            await EndUnavailableSendAsync(context, preview);
        }
    }

    /// <summary>
    /// The send's source failed with the store's "unavailable" (a read over its limit on a silent share, or the share found
    /// gone): an outage the node already knows about (the store marked the share and wrote its own event), not an unhandled
    /// exception (m4-share-outage-polish, the lead's decision 1). A response already started is cut
    /// (<see cref="HttpContext.Abort"/>: the shortened body must never look whole) and counted through the endpoints' 503
    /// gate (event 4040, one line per second); its request line is marked as cut and written at Warning, its status as sent
    /// (<see cref="YankiRequestLogging.MarkCut"/>, m4-closing-debts). Nothing else is logged for it, and the request ends
    /// without an exception, so neither the exception handler nor the web server writes a line. A response not started yet (the first read failed)
    /// answers the same <c>503 unavailable</c> as an open that failed; the headers the file's answer had set (its length,
    /// its cache rule) are cleared first. Any other failure of the send is untouched (it goes on to the server as before).
    /// </summary>
    private static async Task EndUnavailableSendAsync(HttpContext context, bool preview)
    {
        DownloadEndpointServices services = context.RequestServices.GetRequiredService<DownloadEndpointServices>();
        string site = preview ? PreviewSite : DownloadSite;
        if (context.Response.HasStarted)
        {
            services.ShareCut(site);
            YankiRequestLogging.MarkCut(context, YankiRequestLogging.CutShareUnavailable);
            context.Abort();
            return;
        }

        context.Response.Clear();
        await services.ShareUnavailable(site, "read failed").ExecuteAsync(context);
    }

    /// <summary>
    /// Finds the object the failed send was reading (the file, or the preview's thumbnail, read again as the request read
    /// it) and ends it harmful at <c>download</c> or <c>preview</c>. Runs only after a refused send; the request's own token
    /// is not used (the client may be gone), every statement has its command time-out.
    /// </summary>
    private static async Task EndRefusedSendAsync(HttpContext context, bool preview, int windowsError)
    {
        DownloadEndpointServices services = context.RequestServices.GetRequiredService<DownloadEndpointServices>();
        if (services.Loss is not { } loss
            || context.GetSessionPrincipal() is not { } principal
            || !ChatHttp.TryParseId(context.Request.RouteValues["id"] as string, out Guid conversationId)
            || !ChatHttp.TryParseId(context.Request.RouteValues["attachmentId"] as string, out Guid fileId))
        {
            return;
        }

        AttachmentDownloadRow? row = preview
            ? await services.Reader.ReadPreviewAsync(conversationId, fileId, principal.UserId, CancellationToken.None)
            : await services.Reader.ReadFileAsync(conversationId, fileId, principal.UserId, CancellationToken.None);
        if (row is not null && ObjectOf(row.ObjectKey) is { } objectId)
        {
            await loss.EndInfectedAsync(objectId, preview ? FileContentLoss.Sites.Preview : FileContentLoss.Sites.Download, windowsError, CancellationToken.None);
        }
    }

    /// <summary>The attachment whose final key <paramref name="key"/> is (the key is made from its id only), or null.</summary>
    private static Guid? ObjectOf(string key)
    {
        int slash = key.LastIndexOf('/');
        return slash >= 0
            && Guid.TryParseExact(key.AsSpan(slash + 1), "N", out Guid id)
            && string.Equals(BlobKeys.Final(id), key, StringComparison.Ordinal)
                ? id
                : null;
    }

    /// <summary><c>409 file_unavailable</c>: the file's state does not let it out (the client shows the message's state).</summary>
    private static ProblemHttpResult FileUnavailable() =>
        ChatProblems.Create(StatusCodes.Status409Conflict, ChatProblems.Codes.FileUnavailable, "Conflict");

    /// <summary>
    /// <c>attachment; filename="&lt;ASCII&gt;"; filename*=UTF-8''&lt;percent-encoded&gt;</c> (protocol; RFC 6266, RFC 8187).
    /// The name is the uploader's and treated as hostile: the quoted fallback keeps only letters, digits and a few
    /// punctuation marks that mean nothing to a header or a file system (everything else, quotes, backslashes, percent
    /// signs, separators and controls included, becomes <c>_</c>); the extended value percent-encodes every UTF-8 byte
    /// outside RFC 8187's <c>attr-char</c>. The header is ASCII whatever the name.
    /// </summary>
    internal static string AttachmentDisposition(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);

        var builder = new StringBuilder("attachment; filename=\"", 48 + (fileName.Length * 4));
        bool kept = false;
        foreach (char c in fileName)
        {
            bool keep = char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')' or '+' or ',' or '=' or '@' or '[' or ']' or '!' or '#' or '$' or '&' or '\'' or '~';
            builder.Append(keep ? c : '_');
            kept |= keep && c is not ' ' and not '.' and not '_';
        }

        if (!kept)
        {
            // Nothing meaningful survived (a name of another script, or only dots and spaces): a neutral stand-in.
            builder.Length -= fileName.Length;
            builder.Append(FallbackFileName);
        }

        builder.Append("\"; filename*=UTF-8''");
        foreach (byte b in new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetBytes(WithoutFormatCharacters(fileName)))
        {
            if (IsAttrChar(b))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(Convert.ToHexString([b]));
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The name with every Unicode format character (category Cf: direction overrides and isolates, zero-width joiners,
    /// tag characters) replaced by <c>_</c> (m4-files-integration B3): a saved name like <c>"report‮fdp.exe"</c> must
    /// not show one extension and carry another.
    /// </summary>
    internal static string WithoutFormatCharacters(string fileName)
    {
        var builder = new StringBuilder(fileName.Length);
        foreach (Rune rune in fileName.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.Format)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    // RFC 8187 attr-char: ALPHA / DIGIT / "!" / "#" / "$" / "&" / "+" / "-" / "." / "^" / "_" / "`" / "|" / "~".
    private static bool IsAttrChar(byte b) =>
        char.IsAsciiLetterOrDigit((char)b) || b is (byte)'!' or (byte)'#' or (byte)'$' or (byte)'&' or (byte)'+' or (byte)'-'
            or (byte)'.' or (byte)'^' or (byte)'_' or (byte)'`' or (byte)'|' or (byte)'~';
}
