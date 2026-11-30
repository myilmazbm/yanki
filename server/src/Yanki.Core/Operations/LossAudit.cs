using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Yanki.Core.Data;
using Yanki.Core.Domain;

namespace Yanki.Core.Operations;

/// <summary>
/// M3 (T12, P17 c, P18 a; docs/data-model.md "loss_audits"): where the loss audit's coverage is recorded. Three callers:
/// the <c>/sync</c> endpoint after a successful answer (<see cref="Synced"/>), the digest endpoint
/// (<see cref="DigestRequested"/>) and the client error intake for the client's completion report
/// (<see cref="Completed"/>). Implemented by m3-ops in <c>Yanki.Data/Operations</c> (a writer that coalesces: at most
/// one insert per node per session-day, insert-if-absent, written in batches off the request path); the composition
/// registers <see cref="DisabledLossAuditRecorder"/> until then. Singleton, thread-safe.
/// </summary>
/// <remarks>
/// <para>Every method only enqueues: it never awaits, never does I/O, never throws for a recording problem, and returns
/// in constant time; a full queue drops (the report shows an incomplete day rather than slowing a request).</para>
/// <para>The feature is the option <c>Yanki:Operations:LossAuditEnabled</c>, off by default and on for the pilot. While it
/// is off <see cref="Enabled"/> is false and callers make no call at all (the <c>/sync</c> handler registers nothing on
/// the response), so the feature adds no work to any path.</para>
/// </remarks>
public interface ILossAuditRecorder
{
    /// <summary>Whether the loss audit is on. Read once per request by the callers; constant for the process.</summary>
    bool Enabled { get; }

    /// <summary>
    /// The session answered a <c>/sync</c> successfully (called after the response was sent, never on the reply path).
    /// The first one of a session-day creates the day's row (P17 c); later ones are coalesced away.
    /// </summary>
    void Synced(LossAuditSighting sighting);

    /// <summary>The session asked for a digest (<c>GET …/audit</c>, answered 200): counts <c>requests</c>.</summary>
    void DigestRequested(LossAuditSighting sighting);

    /// <summary>The client reported a finished audit (the completion report of the client error intake).</summary>
    void Completed(LossAuditCompletion completion);
}

/// <summary>A session seen by the server at a moment.</summary>
/// <param name="SessionId">The session (the unit of the report, with the UTC day).</param>
/// <param name="UserId">Its user.</param>
/// <param name="At">The moment, UTC (its UTC date is the row's day).</param>
public readonly record struct LossAuditSighting(Guid SessionId, Guid UserId, DateTime At);

/// <summary>A client's report that it finished an audit (docs/protocol.md "Kayıp denetimi özeti", the client part).</summary>
/// <param name="Sighting">Who and when (server time of the report).</param>
/// <param name="Platform">The client platform.</param>
/// <param name="AppVersion">The client version; null when unknown.</param>
/// <param name="ConversationsChecked">Conversations compared in this audit.</param>
/// <param name="Mismatches">Conversations whose digest still differed after the one refill (each also sent as an error report).</param>
/// <param name="FailedOperations">Operations the client holds in a permanent failure.</param>
public sealed record LossAuditCompletion(
    LossAuditSighting Sighting,
    DevicePlatform Platform,
    string? AppVersion,
    int ConversationsChecked,
    int Mismatches,
    int FailedOperations);

/// <summary>The recorder while the loss audit is off, or before m3-ops: does nothing, costs nothing.</summary>
public sealed class DisabledLossAuditRecorder : ILossAuditRecorder
{
    /// <inheritdoc />
    public bool Enabled => false;

    /// <inheritdoc />
    public void Synced(LossAuditSighting sighting)
    {
    }

    /// <inheritdoc />
    public void DigestRequested(LossAuditSighting sighting)
    {
    }

    /// <inheritdoc />
    public void Completed(LossAuditCompletion completion)
    {
    }
}

/// <summary>
/// The loss-audit digest (docs/protocol.md "Kayıp denetimi özeti (T12)"), its one home on the server: one line
/// <c>"&lt;seq&gt;:&lt;canonical id&gt;:&lt;rev&gt;\n"</c> per visible message of the range, seq ascending, UTF-8, SHA-256, lower-case
/// hex. Pinned by <c>api/fixtures/audit/digest_vectors.json</c>, which every implementation is tested against. Pure,
/// thread-safe.
/// </summary>
public static class LossAuditDigest
{
    /// <summary>The digest of the empty input (a range with no visible message).</summary>
    public const string Empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>The exact input text of <paramref name="rows"/> (tests and diagnostics; never logged: it holds ids).</summary>
    public static string Text(IEnumerable<AuditRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var text = new StringBuilder();
        foreach (AuditRow row in rows)
        {
            text.Append(row.Seq.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(row.MessageId.ToString("D"))
                .Append(':')
                .Append(row.Rev.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        return text.ToString();
    }

    /// <summary>The digest of <paramref name="rows"/>, which the caller gives in seq order.</summary>
    public static string Compute(IEnumerable<AuditRow> rows)
    {
        string text = Text(rows);
        int length = Encoding.UTF8.GetByteCount(text);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            int written = Encoding.UTF8.GetBytes(text, buffer);
            return Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, written)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
