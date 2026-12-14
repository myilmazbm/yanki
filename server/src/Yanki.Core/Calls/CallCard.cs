using System.Globalization;
using System.Text.Json;
using Yanki.Core.Conversations;
using Yanki.Core.Domain;

namespace Yanki.Core.Calls;

/// <summary>
/// M5 (T10): the card of a <see cref="MessageKind.Call"/> message, the server side of <c>yanki.v1.CallCard</c>: what the
/// call was, never who took part.
/// </summary>
/// <param name="CallId">The call.</param>
/// <param name="Kind">Direct, group or meeting.</param>
/// <param name="Outcome">How it ended (never <see cref="CallOutcome.None"/>).</param>
/// <param name="StartedAt">When the call was started (UTC; kept to the millisecond).</param>
/// <param name="DurationSeconds">Seconds it was active; 0 when it never became active.</param>
public sealed record CallCardRecord(Guid CallId, CallKind Kind, CallOutcome Outcome, DateTime StartedAt, int DurationSeconds);

/// <summary>
/// M5 (T10): the one stored form of a call card. The card lives in its message's own row, in the <c>metadata</c> column
/// (which a call message has no other use for: on the wire it has no metadata), so history, sync, the timeline and every
/// replay read it with the columns they already read: no join, no change to their SQL. The mapping to the wire
/// (<c>ChatFrames</c>, <c>ChatHttp</c>) decodes it behind "kind is call" and never sends the stored text. Pure; no I/O.
/// </summary>
/// <remarks>
/// <para><b>The form</b> is a JSON array (the column's check is <c>ISJSON</c>), ASCII, written by this class only:
/// <c>[1,"&lt;call id, 32 lower-case hex digits&gt;",&lt;kind&gt;,&lt;outcome&gt;,&lt;start, Unix milliseconds&gt;,&lt;duration
/// seconds&gt;]</c>. The first element is the form's version; kind and outcome are the stored numbers of
/// <see cref="CallKind"/> and <see cref="CallOutcome"/> (the wire maps them by name). Example:
/// <c>[1,"0193c8a1b2c3d4e5f60718293a4b5c6d",1,1,1797238800123,754]</c>.</para>
/// <para><b>Its bounds.</b> At most <see cref="MaxLength"/> UTF-16 units and at least <see cref="MinLength"/>. The upper
/// bound keeps the row small; the lower bound is at least <see cref="MessageStateSize.CallCardUnits"/>, so the write
/// batches that measure a message's state as body plus metadata units (a reaction, docs/protocol.md "Reaksiyon") count a
/// card's term without knowing about cards. The unit tests pin both.</para>
/// <para><b>Search</b> does not index it: the indexer reads the body, never the metadata.</para>
/// </remarks>
public static class CallCardForm
{
    /// <summary>The form's version, its first element.</summary>
    public const int Version = 1;

    /// <summary>
    /// The shortest stored card: the id's 32 digits and the five one-digit numbers with their punctuation. Not below
    /// <see cref="MessageStateSize.CallCardUnits"/>.
    /// </summary>
    public const int MinLength = 46;

    /// <summary>The longest stored card: 13 digits of milliseconds (a start before the year 2286) and 10 of seconds.</summary>
    public const int MaxLength = 67;

    // The latest start the form holds in 13 digits (2286-11-20).
    private const long MaxMilliseconds = 9_999_999_999_999;

    /// <summary>The stored text of <paramref name="card"/>, for the <c>metadata</c> column of its message (m5-calls-jobs' card writer).</summary>
    /// <exception cref="ArgumentException">An outcome of <see cref="CallOutcome.None"/>, an unknown kind or outcome, a negative duration, a start before 1970 or after 2286.</exception>
    public static string Encode(CallCardRecord card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!Enum.IsDefined(card.Kind) || !Enum.IsDefined(card.Outcome) || card.Outcome == CallOutcome.None)
        {
            throw new ArgumentException("A call card has a known kind and an outcome.", nameof(card));
        }

        long milliseconds = new DateTimeOffset(DateTime.SpecifyKind(card.StartedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        if (card.DurationSeconds < 0 || milliseconds is < 0 or > MaxMilliseconds)
        {
            throw new ArgumentException("A call card has a start between 1970 and 2286 and a duration of 0 or more.", nameof(card));
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"[{Version},\"{card.CallId:N}\",{(int)card.Kind},{(int)card.Outcome},{milliseconds},{card.DurationSeconds}]");
    }

    /// <summary>
    /// The card in <paramref name="stored"/> (a call message's <c>metadata</c>); null when it is absent (a deleted message)
    /// or not a card of a known version. Strict: anything else than the form above is not a card.
    /// </summary>
    public static CallCardRecord? Decode(string? stored)
    {
        if (stored is null || stored.Length is < MinLength or > MaxLength)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(stored);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 6 ||
                !root[0].TryGetInt32(out int version) || version != Version ||
                root[1].ValueKind != JsonValueKind.String || !Guid.TryParseExact(root[1].GetString(), "N", out Guid callId) ||
                !root[2].TryGetInt32(out int kind) || !Enum.IsDefined((CallKind)kind) ||
                !root[3].TryGetInt32(out int outcome) || !Enum.IsDefined((CallOutcome)outcome) || outcome == (int)CallOutcome.None ||
                !root[4].TryGetInt64(out long milliseconds) || milliseconds is < 0 or > MaxMilliseconds ||
                !root[5].TryGetInt32(out int duration) || duration < 0)
            {
                return null;
            }

            DateTime startedAt = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime;
            return new CallCardRecord(callId, (CallKind)kind, (CallOutcome)outcome, startedAt, duration);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
