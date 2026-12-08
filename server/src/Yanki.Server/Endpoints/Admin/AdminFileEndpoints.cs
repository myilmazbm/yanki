using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Diagnostics;
using Yanki.Core.Files;
using Yanki.Core.Identity;
using Yanki.Data;
using Yanki.Files;
using Yanki.Identity;
using Yanki.Identity.Authorization;
using Yanki.Server.AdminFiles;
using Yanki.Server.Endpoints.Chat;
using Yanki.Server.Endpoints.Files;

namespace Yanki.Server.Endpoints.Admin;

/// <summary>
/// M4 (K5, K7, T13; docs/protocol.md "Dosya yönetimi (M4)"): the file policy and the lists of harmful, unscannable and
/// not scanned files under <c>/api/v1/admin/files</c>, mapped on the admin group of <see cref="AdminM3Endpoints"/> (session,
/// an <see cref="AuthzAction"/>, the admin API's problem body). Ownership: routes, signatures and metadata frozen by
/// m4-contracts with the OpenAPI document; the bodies and <see cref="AdminFileEndpointServices"/> are m4-admin-files'
/// (wave 2); a host without a database answers <c>501</c>. K11 (a): no answer carries a file's name or content.
/// </summary>
public static class AdminFileEndpoints
{
    private const string ConflictContentType = "application/problem+json";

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
            .WithSummary("M4: replaces the file policy (audited); refused with 409 when the stored policy is not the revision the write names.")
            .Accepts<FilePolicyDto>("application/json")
            .Produces<FilePolicyConflictDto>(StatusCodes.Status409Conflict, ConflictContentType)
            .Problems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.FilesPolicyWrite);

        group.MapGet("/files", ListFilesAsync)
            .WithName("AdminListFiles")
            .WithSummary("M4: files in one state (harmful, failed or not scanned), newest first, paged; never a name, content, conversation or message.")
            .Problems(StatusCodes.Status400BadRequest)
            .RequireAuthz(AuthzAction.FilesRead);

        group.MapGet("/files/scanners", ListScannersAsync)
            .WithName("AdminListFileScanners")
            .WithSummary("M4: the scanner's state per worker node, as SQL holds it (proof, its age and size, last heartbeat).")
            .Problems()
            .RequireAuthz(AuthzAction.FilesRead);

        return group;
    }

    /// <summary>The file policy.</summary>
    // Read from SQL, not through FilePolicyReader's cache: the panel shows what is stored (what every node applies within
    // FilePolicyReader.CacheFor), and an administrator compares it before a write (see SetPolicyAsync).
    internal static async Task<Results<Ok<FilePolicyDto>, ProblemHttpResult>> GetPolicyAsync(
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            return TypedResults.Ok(ToDto(await store.ReadPolicyAsync(cancellationToken)));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/files/policy", ex);
        }
    }

    /// <summary>Replaces the file policy.</summary>
    // Answers the stored policy. The whole object or nothing (docs/protocol.md "Dosya yönetimi (M4)"): every field
    // present and valid, the revision the write is based on included, else 400 and nothing is written. When the stored
    // policy's revision is not that one (compared under the write's lock), 409 with the stored policy and nothing is
    // written. The write and its audit row (who, from what, to what) are one transaction; a write that changes nothing
    // writes no row. This node's policy cache is dropped, but a read already in flight can store the old row again, so the
    // bound is the same on every node, this one included: the row is read again within FilePolicyReader.CacheFor (30 s),
    // and a client's Welcome carries it at its first connection after that (at most 60 s, PolicyWelcomeFileLimits).
    internal static async Task<Results<Ok<FilePolicyDto>, JsonHttpResult<FilePolicyConflictDto>, ProblemHttpResult>> SetPolicyAsync(
        HttpContext context,
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (context.GetSessionPrincipal() is not { } principal)
        {
            return AdminM3Http.NotFound();
        }

        AdminFilePolicyWriteRequest? request;
        ChatHttp.RequestBody body = await ChatHttp.ReadObjectAsync(context.Request, cancellationToken);
        using (body.Document)
        {
            if (body.Document is not { } document || (request = AdminFilePolicyParser.Parse(document.RootElement)) is null)
            {
                return AdminM3Http.BadRequest(AdminFilePolicyParser.Rule);
            }
        }

        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AdminPolicyWrite written = await store.WritePolicyAsync(
                request.Policy,
                request.BasedOn,
                new AdminFileActor(principal.UserId, context.Connection.RemoteIpAddress?.ToString()),
                cancellationToken);
            switch (written.Outcome)
            {
                case AdminPolicyWriteOutcome.Conflict:
                    services.Logger.FilePolicyWritten("refused (stale revision)");
                    return TypedResults.Json(
                        new FilePolicyConflictDto(
                            "Conflict",
                            StatusCodes.Status409Conflict,
                            "The stored file policy is not the revision this write is based on; nothing was written. Read it again.",
                            ToDto(written.Stored)),
                        contentType: ConflictContentType,
                        statusCode: StatusCodes.Status409Conflict);
                case AdminPolicyWriteOutcome.Changed:
                    services.Policy?.Invalidate();
                    services.Logger.FilePolicyWritten("changed");
                    break;
                default:
                    services.Logger.FilePolicyWritten("unchanged");
                    break;
            }

            return TypedResults.Ok(ToDto(written.Stored));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("PUT /api/v1/admin/files/policy", ex);
        }
    }

    /// <summary>Query: <c>state</c> (<c>harmful</c>, <c>failed</c> or <c>not-scanned</c>), <c>limit</c>, <c>cursor</c>.</summary>
    // limit 1–500, default 100. Newest first by completion (created_at, then id); the cursor is bound to its state (a
    // cursor of another state's list is 400). Files only: a thumbnail has no row here (its harmful verdict is the
    // file.harmful audit row with kind "thumbnail"). Never a name (K11 a): the store does not read the column.
    internal static async Task<Results<Ok<AdminFilesResponse>, ProblemHttpResult>> ListFilesAsync(
        string? state,
        string? limit,
        string? cursor,
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (!AdminFileCursor.TryParseState(state, out AdminFileListState listState))
        {
            return AdminM3Http.BadRequest("state: harmful, failed or not-scanned.");
        }

        if (!AdminM3Http.TryParseLimit(limit, AdminM3Http.DefaultPage, AdminM3Http.MaxPage, out int pageSize))
        {
            return AdminM3Http.BadRequest("limit: 1 to 500.");
        }

        if (!AdminFileCursor.TryDecode(cursor, listState, out AdminFilePosition? after))
        {
            return AdminM3Http.BadRequest("cursor: not a cursor of this list.");
        }

        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AdminFilePage page = await store.ListAsync(listState, after, pageSize, cancellationToken);
            return TypedResults.Ok(new AdminFilesResponse(
                page.Rows.Select(ToDto).ToList(),
                page.Next is { } next ? AdminFileCursor.Encode(listState, next) : null));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/files", ex);
        }
    }

    /// <summary>The scanner's state per worker node.</summary>
    // One round trip (AdminFileStore.ReadScannersAsync): the stored limit and the worker nodes of cluster_nodes with their
    // scanner_proofs rows. The expiry is computed here with this node's Yanki:Files:ScannerProofMaxAgeDays (the answer
    // names it), on the server clock as the check job judges it. "Holds" is what SQL can say: detected, not expired. The
    // proof no longer depends on the file limit (m4-files-av (a): the sample alone proves the provider answers detections;
    // the limit is bound by the scannable size, T13 (a)), so coversLimit is true for every row: the frozen field stays,
    // its meaning "the proof covers the file limit" holds for any proof. The provider registered on the node now,
    // Defender's status and whether scanning is switched on are the node's own; yanki doctor on the node shows them.
    internal static async Task<Results<Ok<AdminFileScannersResponse>, ProblemHttpResult>> ListScannersAsync(
        [FromServices] AdminFileEndpointServices services,
        CancellationToken cancellationToken)
    {
        if (services.Store is not { } store)
        {
            return AdminM3Http.NotImplemented();
        }

        try
        {
            AdminScannerState state = await store.ReadScannersAsync(IClusterNodeRegistry.DefaultMaxAge, cancellationToken);
            DateTime now = services.Time.GetUtcNow().UtcDateTime;
            int maxAgeDays = services.ProofMaxAgeDays;
            TimeSpan maxAge = TimeSpan.FromDays(maxAgeDays);
            var nodes = state.Nodes.Select(node =>
            {
                AdminScannerProofDto? proof = null;
                bool holds = false;
                if (node.Proof is { } p)
                {
                    DateTime expiresAt = p.CheckedAt + maxAge;
                    bool expired = now > expiresAt;
                    const bool covers = true;
                    holds = p.Detected && !expired;
                    proof = new AdminScannerProofDto(
                        p.Detected, p.Provider, p.ProviderVersion, p.ProvenBytes, Utc(p.CheckedAt), Utc(expiresAt), expired, covers);
                }

                return new AdminFileScannerNodeDto(node.NodeId, node.Alive, Utc(node.LastSeenAt), holds, proof);
            }).ToList();
            return TypedResults.Ok(new AdminFileScannersResponse(state.FileLimitBytes, maxAgeDays, nodes));
        }
        catch (DataUnavailableException ex)
        {
            return services.Unavailable("GET /api/v1/admin/files/scanners", ex);
        }
    }

    private static FilePolicyDto ToDto(AdminFilePolicy policy) =>
        new(policy.MaxFileBytes, policy.BlockedExtensions, policy.UnscannedDownloadAllowed, policy.Revision);

    // K11 (a): each list carries only what its purpose needs (the store reads nothing else).
    private static AdminFileDto ToDto(AdminFileRow row) => new(
        row.Id,
        row.MediaType,
        row.SizeBytes,
        UploadAnswers.State(row.State),
        Utc(row.CreatedAt),
        row.ScannedAt is { } scanned ? Utc(scanned) : null,
        UploaderId: row.UploaderId,
        Sha256: row.Sha256 is { Length: 32 } sha ? Convert.ToHexStringLower(sha) : null,
        ContentDeleted: row.ContentDeletedAt is not null,
        Detail: row.Detail is { } detail ? DetailName(detail) : null,
        Node: row.ScannedBy);

    /// <summary>The wire's name of a <see cref="Yanki.Core.Domain.ScanDetail"/>.</summary>
    internal static string? DetailName(Yanki.Core.Domain.ScanDetail detail) => detail switch
    {
        Yanki.Core.Domain.ScanDetail.PartMismatch => "part-mismatch",
        Yanki.Core.Domain.ScanDetail.ScannerError => "scanner-error",
        Yanki.Core.Domain.ScanDetail.TimedOut => "timed-out",
        Yanki.Core.Domain.ScanDetail.DeadLettered => "dead-lettered",
        Yanki.Core.Domain.ScanDetail.NoProof => "no-proof",
        Yanki.Core.Domain.ScanDetail.ScanningOff => "scanning-off",
        Yanki.Core.Domain.ScanDetail.ContentMissing => "content-missing",
        _ => null,
    };

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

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
/// <see cref="AdminFileEndpoints.AddYankiAdminFileEndpoints"/>. The SQL source and the policy reader are optional: a host
/// without them (no database) starts, and the routes answer <c>501</c> after their own 400 checks, never a 500.
/// </summary>
public sealed class AdminFileEndpointServices(
    TimeProvider time,
    ILogger<AdminFileEndpointServices> logger,
    IOptions<FilesOptions> files,
    SqlConnectionSource? connections = null,
    FilePolicyReader? policy = null)
{
    /// <summary>This node's <c>Yanki:Files:ScannerProofMaxAgeDays</c> (the scanner read's expiry times).</summary>
    public int ProofMaxAgeDays { get; } = (files ?? throw new ArgumentNullException(nameof(files))).Value.ScannerProofMaxAgeDays;

    /// <summary>The server clock.</summary>
    public TimeProvider Time { get; } = time ?? throw new ArgumentNullException(nameof(time));

    /// <summary>The log of the admin file endpoints.</summary>
    public ILogger Logger { get; } = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>The policy row and the lists; null without a database.</summary>
    public AdminFileStore? Store { get; } = connections is null ? null : new AdminFileStore(connections, time);

    /// <summary>This node's policy cache, dropped after a write here.</summary>
    public FilePolicyReader? Policy { get; } = policy;

    /// <summary>One line per second for the 503s of these routes.</summary>
    public LogRateGate UnavailableGate { get; } = new(DataFailureLog.Interval, time);

    /// <summary>Answers a transient backend failure: logs why (rate-limited; ids and values never) and returns <c>503</c>.</summary>
    internal ProblemHttpResult Unavailable(string site, DataUnavailableException exception)
    {
        DataFailureLog.Unavailable(Logger, UnavailableGate, site, exception, "answered 503");
        return AdminM3Http.Unavailable();
    }
}

/// <summary>A parsed policy write: the new policy and the revision of the stored policy it was based on.</summary>
internal sealed record AdminFilePolicyWriteRequest(AdminFilePolicy Policy, string BasedOn);

/// <summary>
/// The body of <c>PUT /api/v1/admin/files/policy</c>: the whole object or nothing (docs/protocol.md "Dosya yönetimi
/// (M4)"). <c>maxFileBytes</c> an int64 (a decimal string, or a JSON integer) from 1 to 128 MiB
/// (<see cref="FileContract.MaxFileBytesCeiling"/>, whether scanning is on or off: T13); <c>blockedExtensions</c> at
/// most 200 distinct entries of <see cref="FileContract.IsValidBlockedExtension"/> (no normalisation: an upper-case or
/// dotted entry is refused, not corrected); <c>unscannedDownloadAllowed</c> a boolean; <c>revision</c> the revision of
/// the policy the write is based on, 32 lower-case hex digits (required: a script cannot skip the check). Other members
/// are ignored.
/// </summary>
internal static class AdminFilePolicyParser
{
    /// <summary>The fixed text of every 400 (never an echo of the request).</summary>
    public const string Rule =
        "Body: {\"maxFileBytes\": \"1 to 134217728\", \"blockedExtensions\": [at most 200 distinct lower-case extensions without the dot, 1-32 of a-z 0-9 - _, the first a-z 0-9], \"unscannedDownloadAllowed\": true | false, \"revision\": \"the revision of the policy read (32 lower-case hex digits)\"}.";

    /// <summary>The write, or null when any field is missing or invalid.</summary>
    public static AdminFilePolicyWriteRequest? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("revision", out JsonElement revision)
            || revision.ValueKind != JsonValueKind.String
            || revision.GetString() is not { Length: AdminFilePolicy.RevisionBytes * 2 } basedOn
            || !basedOn.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            || !root.TryGetProperty("maxFileBytes", out JsonElement max)
            || !root.TryGetProperty("blockedExtensions", out JsonElement blocked)
            || !root.TryGetProperty("unscannedDownloadAllowed", out JsonElement allow)
            || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !TryInt64(max, out long maxFileBytes)
            || maxFileBytes < 1
            || maxFileBytes > FileContract.MaxFileBytesCeiling
            || blocked.ValueKind != JsonValueKind.Array
            || blocked.GetArrayLength() > FileContract.MaxBlockedExtensions)
        {
            return null;
        }

        var extensions = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in blocked.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || item.GetString() is not { } extension
                || !FileContract.IsValidBlockedExtension(extension)
                || !extensions.Add(extension))
            {
                return null;
            }
        }

        return new AdminFilePolicyWriteRequest(
            new AdminFilePolicy(maxFileBytes, AdminFilePolicy.Sorted(extensions), allow.GetBoolean()),
            basedOn);
    }

    // The wire writes an int64 as a decimal string; a JSON integer is read too (as the DTO's LongAsString reads it).
    private static bool TryInt64(JsonElement value, out long result)
    {
        result = 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out result),
            JsonValueKind.String => value.GetString() is { Length: > 0 and <= 19 } text
                && text.All(char.IsAsciiDigit)
                && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out result),
            _ => false,
        };
    }
}

/// <summary>
/// The cursor of <c>GET /api/v1/admin/files</c>: unpadded base64url of <c>f|&lt;state&gt;|&lt;ticks&gt;|&lt;id&gt;</c>
/// (the last row's completion time and id), opaque to the panel and bound to its state.
/// </summary>
internal static class AdminFileCursor
{
    private const char Kind = 'f';

    /// <summary>The wire's state names.</summary>
    public static bool TryParseState(string? text, out AdminFileListState state)
    {
        (bool ok, state) = text switch
        {
            "harmful" => (true, AdminFileListState.Harmful),
            "failed" => (true, AdminFileListState.Failed),
            "not-scanned" => (true, AdminFileListState.NotScanned),
            _ => (false, default(AdminFileListState)),
        };
        return ok;
    }

    public static string Encode(AdminFileListState state, AdminFilePosition position)
    {
        string text = string.Join(
            '|',
            Kind.ToString(),
            ((byte)state).ToString(CultureInfo.InvariantCulture),
            DateTime.SpecifyKind(position.CreatedAt, DateTimeKind.Utc).Ticks.ToString(CultureInfo.InvariantCulture),
            position.Id.ToString("D"));
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>True for no cursor (<paramref name="position"/> null) or a cursor of <paramref name="state"/>'s list.</summary>
    public static bool TryDecode(string? text, AdminFileListState state, out AdminFilePosition? position)
    {
        position = null;
        if (text is null)
        {
            return true;
        }

        if (text.Length == 0 || text.Length > AdminM3Http.MaxCursorLength || !Base64Url.IsValid(text))
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(Base64Url.DecodeFromChars(text));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        string[] fields = decoded.Split('|');
        if (fields.Length != 4
            || fields[0] != Kind.ToString()
            || fields[1] != ((byte)state).ToString(CultureInfo.InvariantCulture)
            || !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
            || ticks > DateTime.MaxValue.Ticks
            || !ChatHttp.TryParseId(fields[3], out Guid id))
        {
            return false;
        }

        position = new AdminFilePosition(new DateTime(ticks, DateTimeKind.Utc), id);
        return true;
    }
}

/// <summary>The log lines of the admin file endpoints (in the admin range, 3900–3999). No id, value or name.</summary>
internal static partial class AdminFileLog
{
    [LoggerMessage(EventId = YankiLogEventIds.AdminFirst + 10, Level = LogLevel.Information,
        Message = "Admin file policy write: {Outcome} (the audit log holds who, from what and to what).")]
    public static partial void FilePolicyWritten(this ILogger logger, string outcome);
}
