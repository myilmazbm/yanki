using System.Text.Json;
using System.Text.Json.Serialization;
using Yanki.Core.Domain;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.Server.Endpoints.Ops;

// The wire shape of the M3 client error intake (T11, T12; the operations contract). Frozen by m3-contracts-seams with
// the OpenAPI document. The intake requires a session (errors before sign-in are not collected in v1), is size- and
// rate-limited, and scrubs the report: no token, message body or personal data is stored (docs/m3-plan.md T11).

/// <summary>Body of <c>POST /api/v1/client-errors</c>: one report.</summary>
/// <param name="Kind">One of <c>Yanki.Core.Operations.ClientErrorKinds</c> (<c>unhandled</c>, <c>ws_close</c>, <c>operation_failed</c>, <c>audit_mismatch</c>, <c>audit_completed</c>, <c>csp_violation</c>, <c>chunk_load</c>); anything else is 400.</param>
/// <param name="Message">Short technical text without user content (the client keeps message bodies, names and tokens out; the server scrubs again).</param>
/// <param name="OccurredAt">The client's clock (never trusted for order).</param>
/// <param name="Platform"><c>web</c>, <c>windows</c>, <c>mac-os</c>, <c>linux</c>, <c>android</c>, <c>ios</c>; omitted is <c>unknown</c>.</param>
/// <param name="AppVersion">The client version.</param>
/// <param name="Stack">A stack trace, when any.</param>
/// <param name="Context">A JSON object of technical context (conversation ids, seqs, codes; never text a user wrote).</param>
/// <param name="Audit">With <c>audit_completed</c> (required there, refused elsewhere): the audit's counts (T12, P17 c).</param>
public sealed record ClientErrorRequest(
    string Kind,
    string Message,
    [property: JsonConverter(typeof(ChatTimestampConverter))] DateTimeOffset OccurredAt,
    [property: JsonConverter(typeof(ChatEnumConverter<DevicePlatform>)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DevicePlatform? Platform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stack = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Context = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AuditCompletionDto? Audit = null)
{
    /// <summary>Never the message, the stack or the context.</summary>
    public override string ToString() => $"ClientErrorRequest {{ Kind = {Kind} }}";
}

/// <summary>The counts of a finished loss audit (the client's completion report).</summary>
/// <param name="ConversationsChecked">Conversations compared.</param>
/// <param name="Mismatches">Conversations still differing after the one refill (each also reported as <c>audit_mismatch</c>).</param>
/// <param name="FailedOperations">Sends held in a permanent failure (a failed edit, delete or reaction leaves the queue).</param>
public sealed record AuditCompletionDto(
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int ConversationsChecked,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Mismatches,
    [property: JsonNumberHandling(JsonNumberHandling.Strict)] int FailedOperations);
