using System.Text.Json.Serialization;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Files;

// The wire shapes of the M4 file routes (docs/protocol.md "M4: dosyalar", normative). Frozen by m4-contracts together
// with the OpenAPI document: field names, types, optionality and the int64-as-string rule change only through the lead.
// Ids are canonical lower-case UUIDs, times the proto3 JSON of a Timestamp, every int64 a JSON string.

/// <summary>
/// M4 (T10): one file of a message, the proto3 JSON of <c>yanki.v1.Attachment</c> (the same object as on the
/// WebSocket; <c>ChatMessageParityTests</c> holds the field names to the proto). Empty fields are omitted.
/// </summary>
/// <param name="Id">The upload's id, also the id of the download route.</param>
/// <param name="Name">The name the sender gave: 1–100 UTF-16 units, no control character.</param>
/// <param name="MediaType"><c>type/subtype</c>, RFC 6838 restricted-name characters, lower case, no parameters, at most 100.</param>
/// <param name="Size">Bytes (an int64 string).</param>
/// <param name="Width">An image's width in pixels (a JSON number); omitted for other files.</param>
/// <param name="Height">An image's height in pixels; omitted when <paramref name="Width"/> is.</param>
/// <param name="Placeholder">The sender's blurhash (base83, at most 64); omitted when none.</param>
/// <param name="State">The check after completion; omitted while scanning (<c>ATTACHMENT_STATE_UNSPECIFIED</c>).</param>
/// <param name="HasPreview">A thumbnail that ended clean or not scanned exists and the file is neither harmful nor failed (the preview route serves a not scanned one only while the policy allows unscanned downloads, K5); omitted when false.</param>
public sealed record AttachmentDto(
    Guid Id,
    string Name,
    string MediaType,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Size,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Width = 0,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Height = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Placeholder = null,
    [property: JsonConverter(typeof(AttachmentStateConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] AttachmentState State = AttachmentState.Scanning,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasPreview = false)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"AttachmentDto {{ Id = {Id}, Size = {Size}, State = {State} }}";
}

/// <summary>M4 (T10, T13, K5): <c>yanki.v1.AttachmentState</c>, written with its proto3 JSON names; scanning is omitted.</summary>
public enum AttachmentState
{
    /// <summary>The check after completion has not ended (<c>ATTACHMENT_STATE_UNSPECIFIED</c>, never written).</summary>
    [JsonStringEnumMemberName("ATTACHMENT_STATE_UNSPECIFIED")]
    Scanning = 0,

    /// <summary>Scanned on a node with a valid scanner proof; downloadable.</summary>
    [JsonStringEnumMemberName("ATTACHMENT_STATE_CLEAN")]
    Clean = 1,

    /// <summary>The scanner found a threat; the content is deleted and never served.</summary>
    [JsonStringEnumMemberName("ATTACHMENT_STATE_HARMFUL")]
    Harmful = 2,

    /// <summary>Could not be scanned (scanner failure or timeout, or a part's bytes did not match their SHA-256); never served.</summary>
    [JsonStringEnumMemberName("ATTACHMENT_STATE_FAILED")]
    Failed = 3,

    /// <summary>Not scanned (no valid scanner proof, or scanning off); served only while the node allows it (K5).</summary>
    [JsonStringEnumMemberName("ATTACHMENT_STATE_NOT_SCANNED")]
    NotScanned = 4,
}

/// <summary>The proto3 JSON names of <see cref="AttachmentState"/>; integers are refused.</summary>
public sealed class AttachmentStateConverter() : JsonStringEnumConverter<AttachmentState>(namingPolicy: null, allowIntegerValues: false);

/// <summary>
/// M4 (T8, T9): body of <c>POST /api/v1/uploads</c>. Two forms: a file (<paramref name="ConversationId"/>,
/// <paramref name="Name"/>, <paramref name="MediaType"/>, <paramref name="Size"/>, optional image fields) or the thumbnail
/// of a file (<paramref name="PreviewOf"/>, <paramref name="MediaType"/>, <paramref name="Size"/> only). Any other
/// combination is <c>400 bad_request</c>.
/// </summary>
/// <param name="MediaType">The media type; for a thumbnail <c>image/jpeg</c>, <c>image/png</c> or <c>image/webp</c>.</param>
/// <param name="Size">Bytes, at least 1 (an int64 string or number).</param>
/// <param name="ConversationId">File form: the conversation the file will be sent in.</param>
/// <param name="Name">File form: the name (the client shortens a longer one in the middle and keeps the extension).</param>
/// <param name="Width">File form, images: width in pixels, 1–65,535; with <paramref name="Height"/> or not at all.</param>
/// <param name="Height">File form, images: height in pixels, 1–65,535.</param>
/// <param name="Placeholder">File form, images: blurhash, base83, 1–64 characters.</param>
/// <param name="PreviewOf">Thumbnail form: the id of the caller's file upload this is the thumbnail of.</param>
public sealed record OpenUploadRequest(
    string MediaType,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Size,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Width = null,
    [property: JsonNumberHandling(JsonNumberHandling.Strict), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Height = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Placeholder = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PreviewOf = null)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"OpenUploadRequest {{ ConversationId = {ConversationId}, Size = {Size}, PreviewOf = {PreviewOf} }}";
}

/// <summary>
/// M4 (T8): an upload as its uploader sees it (<c>GET /api/v1/uploads/{id}</c>, the open and the complete). The server is
/// the source of truth for which parts arrived.
/// </summary>
/// <param name="Id">The upload's id; for a file also the attachment's id (the id a send names).</param>
/// <param name="ConversationId">The conversation (a thumbnail's is its file's).</param>
/// <param name="MediaType">As opened.</param>
/// <param name="Size">Bytes (an int64 string).</param>
/// <param name="PartBytes">Size of every part but the last (8 MiB, a JSON number).</param>
/// <param name="ReceivedParts">The recorded part numbers (1-based), ascending; empty when none.</param>
/// <param name="ExpiresAt">When the upload ends unless it moves on: 24 h after the open, then 7 days after the completion while no message binds it; omitted once bound.</param>
/// <param name="Name">File form: the name; omitted for a thumbnail.</param>
/// <param name="PreviewOf">Thumbnail form: the file this is the thumbnail of; omitted for a file.</param>
/// <param name="Completed">Every part recorded and the completion accepted; omitted when false.</param>
/// <param name="Bound">A message carries this file; omitted when false.</param>
/// <param name="Attachment">File form, once completed: the attachment as a message will carry it (state and preview flag included).</param>
/// <param name="Unavailable">
/// State read only, of an upload not completed: the answering node cannot take file bytes now (its file share is out of
/// reach by the node's last known state), so a part or the completion would be answered <c>503 unavailable</c>. A client
/// that got that answer waits by reading the state and sends again only once this is absent. Omitted when false.
/// </param>
public sealed record UploadStateDto(
    Guid Id,
    Guid ConversationId,
    string MediaType,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Size,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int PartBytes,
    IReadOnlyList<int> ReceivedParts,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PreviewOf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Completed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Bound = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AttachmentDto? Attachment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Unavailable = false)
{
    /// <summary>Never the name.</summary>
    public override string ToString() => $"UploadStateDto {{ Id = {Id}, Size = {Size}, Completed = {Completed} }}";
}

/// <summary>M4 (T8): response of the open (<c>201</c>), the state read and the complete (<c>200</c>).</summary>
/// <param name="Upload">The upload.</param>
public sealed record UploadResponse(UploadStateDto Upload);

/// <summary>
/// M4 (K5, K7, T13): the file policy (<c>/api/v1/admin/files/policy</c>, read and write), one SQL row every node reads.
/// Whether scanning is on is node configuration (<c>Yanki:Files</c>), not part of the policy.
/// </summary>
/// <param name="MaxFileBytes">The file limit in bytes (an int64 string): 1 to 128 MiB (134217728), whether scanning is on or off.</param>
/// <param name="BlockedExtensions">Extensions refused at upload, lower case, without the dot, no duplicate; at most 200, each 1 to 32 characters: a lower-case letter or digit, then letters, digits, - and _.</param>
/// <param name="UnscannedDownloadAllowed">A not scanned file may be downloaded (K5); marked as such everywhere.</param>
/// <param name="Revision">
/// Names the stored policy: 32 lower-case hex digits derived from its three values (the defaults have one too). A read
/// answers it; a write must carry the revision it was based on and is refused with <c>409</c> (the stored policy in the
/// body) when the stored policy is no longer that one, so two writers never overwrite each other silently.
/// </param>
public sealed record FilePolicyDto(
    [property: JsonNumberHandling(ChatJson.LongAsString)] long MaxFileBytes,
    IReadOnlyList<string> BlockedExtensions,
    bool UnscannedDownloadAllowed,
    string Revision);

/// <summary>
/// M4: the <c>409</c> of <c>PUT /api/v1/admin/files/policy</c> (<c>application/problem+json</c>): the stored policy is not
/// the one the write named; nothing was written. <paramref name="Current"/> is the stored policy with its revision.
/// </summary>
/// <param name="Title">"Conflict".</param>
/// <param name="Status">409.</param>
/// <param name="Detail">A fixed English sentence.</param>
/// <param name="Current">The policy stored now.</param>
public sealed record FilePolicyConflictDto(
    string Title,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Status,
    string Detail,
    FilePolicyDto Current);

/// <summary>
/// M4 (K11 a): one file of the admin panel's lists: never its name, content, conversation or message. Each list carries
/// only what its purpose needs: the harmful list is a security record (who sent it, its SHA-256, whether the content is
/// gone); the could-not-be-scanned and not-scanned lists are an operational signal (why, which node), with no sender and
/// no SHA-256. A field a list does not fill is omitted.
/// </summary>
/// <param name="Id">The attachment's id.</param>
/// <param name="MediaType">As opened.</param>
/// <param name="Size">Bytes (an int64 string).</param>
/// <param name="State">The scan result (<c>ATTACHMENT_STATE_HARMFUL</c>, <c>_FAILED</c> or <c>_NOT_SCANNED</c>).</param>
/// <param name="CreatedAt">When the upload completed (<c>attachments.created_at</c>, the completion time); the lists are ordered by it.</param>
/// <param name="ScannedAt">When the state was written; omitted when never.</param>
/// <param name="UploaderId">Harmful list only: who sent it.</param>
/// <param name="Sha256">Harmful list only: lower-case hex SHA-256 of the content, when the check computed it.</param>
/// <param name="ContentDeleted">Harmful list only: the content is gone from the share (K7); omitted when false.</param>
/// <param name="Detail">
/// The other two lists only: why (<c>part-mismatch</c>, <c>scanner-error</c>, <c>timed-out</c>, <c>dead-lettered</c>,
/// <c>no-proof</c>, <c>scanning-off</c>, <c>content-missing</c>); omitted when not recorded.
/// </param>
/// <param name="Node">The other two lists only: the node that wrote the state; omitted when not recorded.</param>
public sealed record AdminFileDto(
    Guid Id,
    string MediaType,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long Size,
    [property: JsonConverter(typeof(AttachmentStateConverter))] AttachmentState State,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset CreatedAt,
    [property: JsonConverter(typeof(ChatTimestampConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ScannedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UploaderId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ContentDeleted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Node = null);

/// <summary>M4: response of <c>GET /api/v1/admin/files</c>.</summary>
/// <param name="Files">Newest first.</param>
/// <param name="NextCursor">Present when another page exists.</param>
public sealed record AdminFilesResponse(
    IReadOnlyList<AdminFileDto> Files,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null);

/// <summary>
/// M4 (T13 (b)): response of <c>GET /api/v1/admin/files/scanners</c>, the scanner's state per worker node as SQL holds it
/// (<c>cluster_nodes</c> and <c>scanner_proofs</c>). What SQL does not hold is not here: whether scanning is switched on
/// in a node's configuration (<c>Yanki:Files:ScanWithAmsi</c>), the provider registered on the node now and Microsoft
/// Defender's own status; <c>yanki doctor</c> on the node shows them.
/// </summary>
/// <param name="FileLimitBytes">The stored policy's file limit (an int64 string). Since M4's correction a proof says nothing about size.</param>
/// <param name="ProofMaxAgeDays">The maximum age the expiry times are computed with (<c>Yanki:Files:ScannerProofMaxAgeDays</c> of the answering node).</param>
/// <param name="Nodes">Every node registered with the worker role (at most 100), by node id.</param>
public sealed record AdminFileScannersResponse(
    [property: JsonNumberHandling(ChatJson.LongAsString)] long FileLimitBytes,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int ProofMaxAgeDays,
    IReadOnlyList<AdminFileScannerNodeDto> Nodes);

/// <summary>M4: one worker node of <see cref="AdminFileScannersResponse"/>.</summary>
/// <param name="NodeId">The node (<c>cluster_nodes.node_id</c>).</param>
/// <param name="Alive">Its heartbeat is recent (the cluster's liveness window, by the SQL Server clock).</param>
/// <param name="LastSeenAt">Its last heartbeat.</param>
/// <param name="ProofHolds">
/// The node's proof holds by what SQL records: the test string was detected and the proof is not older than the maximum
/// age. False: on this node a detection still ends a file harmful, but "no detection" ends it "not scanned".
/// </param>
/// <param name="Proof">The node's last proof attempt; omitted when it never made one.</param>
public sealed record AdminFileScannerNodeDto(
    string NodeId,
    bool Alive,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset LastSeenAt,
    bool ProofHolds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdminScannerProofDto? Proof = null);

/// <summary>M4: a node's scanner proof (<c>scanner_proofs</c>).</summary>
/// <param name="Detected">The scanner detected the test string (a failed attempt is stored too).</param>
/// <param name="Provider">The antimalware provider the proof was made with.</param>
/// <param name="ProviderVersion">Its version then.</param>
/// <param name="ProvenBytes">The size of the buffer the test string was scanned in (an int64 string): the test string alone since M4's correction.</param>
/// <param name="CheckedAt">When the proof was made.</param>
/// <param name="ExpiresAt">When it stops being valid by age.</param>
/// <param name="Expired">It is older than the maximum age now.</param>
/// <param name="CoversLimit">
/// Always true: since M4's correction the proof is the test string alone and says nothing about size, so no limit is left
/// for it to cover. Kept, with its name, for older clients.
/// </param>
public sealed record AdminScannerProofDto(
    bool Detected,
    string Provider,
    string ProviderVersion,
    [property: JsonNumberHandling(ChatJson.LongAsString)] long ProvenBytes,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset CheckedAt,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset ExpiresAt,
    bool Expired,
    bool CoversLimit);
