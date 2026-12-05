using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Yanki.Server.Endpoints.Files;

/// <summary>
/// M4 (T11): the download and preview bodies, m4-files-download's (routes and metadata: <c>FileEndpoints.cs</c>). Order
/// of answers: docs/protocol.md "İndirme ve önizleme (T11)".
/// </summary>
public static partial class FileEndpoints
{
    /// <summary>The file of a visible message.</summary>
    // M4 (T11): 200, 206, 416; the body is m4-files-download's.
    internal static Task<Results<FileStreamHttpResult, ProblemHttpResult>> DownloadAsync(
        string id,
        string attachmentId,
        HttpContext context,
        [FromServices] DownloadEndpointServices services,
        CancellationToken cancellationToken) => Pending<FileStreamHttpResult>();

    /// <summary>The thumbnail of a visible message's file.</summary>
    // M4 (T9, T11): 200, 206, 416; the body is m4-files-download's.
    internal static Task<Results<FileStreamHttpResult, ProblemHttpResult>> PreviewAsync(
        string id,
        string attachmentId,
        HttpContext context,
        [FromServices] DownloadEndpointServices services,
        CancellationToken cancellationToken) => Pending<FileStreamHttpResult>();
}
