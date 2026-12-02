using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yanki.Seed;

/// <summary>
/// Everything that decides what a seed run writes. Stored in the seed state at the first run; a resumed run must
/// pass the same values (the distributions are documented in <c>docs/load-tools.md</c>, "Yanki.Seed").
/// </summary>
internal sealed record SeedParameters
{
    /// <summary>Run seed of every generator.</summary>
    public ulong Seed { get; init; } = 1;

    public int Users { get; init; } = 1_000;

    /// <summary>DM partners per user: bounded Pareto on [DmMin, DmMax] with shape DmAlpha.</summary>
    public int DmMin { get; init; } = 5;

    public int DmMax { get; init; } = 200;

    public double DmAlpha { get; init; } = 1.2;

    public int Groups { get; init; } = 500;

    /// <summary>Group size: bounded Pareto on [3, GroupMax] with shape 1.5 (K9's default cap is 250).</summary>
    public int GroupMax { get; init; } = 250;

    /// <summary>Channels with a bounded Pareto size on [20, ChannelMax], shape 1.2.</summary>
    public int Channels { get; init; } = 5;

    public int ChannelMax { get; init; } = 1_000;

    /// <summary>Channels with exactly 1,000 members (titled <c>load-1k-&lt;n&gt;</c>).</summary>
    public int Channels1k { get; init; } = 1;

    /// <summary>Channels with exactly 5,000 members (titled <c>load-5k-&lt;n&gt;</c>).</summary>
    public int Channels5k { get; init; }

    public long Messages { get; init; } = 1_000_000;

    /// <summary>Exponent of the Zipf weights that spread messages over conversations (rank order is random).</summary>
    public double Zipf { get; init; } = 0.9;

    public int MaxPerConversation { get; init; } = 200_000;

    /// <summary>History span; messages are timed uniformly inside it.</summary>
    public int Days { get; init; } = 180;

    /// <summary>The last days of the history, written with interleaved inserts after the bulk load.</summary>
    public double TailDays { get; init; } = 2;

    /// <summary>Median body length in UTF-16 units of the log-normal body length distribution.</summary>
    public int BodyMedian { get; init; } = 40;

    public double BodySigma { get; init; } = 1.0;

    /// <summary>Fraction of messages that carry a small metadata object.</summary>
    public double MetadataFraction { get; init; } = 0.03;

    /// <summary>Fraction of memberships with unread messages (the rest have read everything).</summary>
    public double UnreadFraction { get; init; } = 0.2;

    /// <summary>
    /// The M3 extreme shape (docs/m3-plan.md P20 (ag)): every message carries an incomplete reaction summary (two
    /// reactors, one listed) backed by its two <c>reactions</c> rows, so every history row costs the "my reaction"
    /// lookup; two of three messages (seq not 1 mod 3) are replies to the conversation's latest root, and every root
    /// with replies has its <c>thread_meta</c> row. Left out of the stored form when off, so an M2-shaped seed's
    /// stored parameters are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool M3Shape { get; init; }

    /// <summary>
    /// The search measurement's population (docs/m3-plan.md section 6, m3-measure): identities, sessions, conversations
    /// with their <c>last_seq</c> at the planned message counts and memberships, but no <c>messages</c> row. The messages
    /// exist only in the search index, which <c>yanki-seed index</c> builds through the product's own rebuild from the
    /// same plan (Express LocalDB caps a database at 50 GB; the index holds the 500M messages, SQL what authorization
    /// reads). Left out of the stored form when off.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IndexOnly { get; init; }

    /// <summary>
    /// Users with <see cref="HeavyMin"/> to <see cref="HeavyMax"/> memberships (evenly spaced, both ends included), the
    /// last ordinals before <see cref="OverLimitUsers"/>. Their memberships are distinct groups and channels drawn
    /// uniformly; they are in no DM and in nothing the regular users' draw gave them.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int HeavyUsers { get; init; }

    /// <summary>Users with <see cref="HeavyMax"/> + 1 memberships (the search scope limit's 422), the last ordinals.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OverLimitUsers { get; init; }

    /// <summary>Fewest memberships of a heavy user.</summary>
    public const int HeavyMin = 10_000;

    /// <summary>Most memberships of a heavy user: the search scope limit (P10).</summary>
    public const int HeavyMax = 20_000;

    /// <summary>Users that take part in the ordinary draw (DMs, groups, channels).</summary>
    [JsonIgnore]
    public int RegularUsers => Users - HeavyUsers - OverLimitUsers;

    /// <summary>The membership count of heavy or over-limit user <paramref name="ordinal"/>, or 0 for a regular user.</summary>
    public int HeavyMemberships(int ordinal)
    {
        int h = ordinal - RegularUsers;
        if (h < 0)
        {
            return 0;
        }

        if (h >= HeavyUsers)
        {
            return HeavyMax + 1;
        }

        return HeavyUsers == 1 ? HeavyMax : HeavyMin + (int)((long)(HeavyMax - HeavyMin) * h / (HeavyUsers - 1));
    }

    /// <summary>Serialized form stored in the seed state and compared on resume.</summary>
    public string ToCanonicalJson() => JsonSerializer.Serialize(this, SeedJson.Default.SeedParameters);

    public static SeedParameters FromJson(string json) =>
        JsonSerializer.Deserialize(json, SeedJson.Default.SeedParameters)
        ?? throw new InvalidOperationException("The stored seed parameters are empty.");

    /// <summary>Null when the parameters are usable, otherwise why not.</summary>
    public string? Validate()
    {
        if (Users < 2)
        {
            return "--users must be at least 2.";
        }

        if (HeavyUsers < 0 || OverLimitUsers < 0 || RegularUsers < 2)
        {
            return "--heavy-users and --over-limit-users must not be negative and leave at least 2 regular users.";
        }

        if (HeavyUsers + OverLimitUsers > 0 && Groups + Channels + Channels1k + Channels5k <= HeavyMax)
        {
            return "Heavy users need more than 20,000 groups and channels.";
        }

        if (IndexOnly && M3Shape)
        {
            return "--index-only writes no message, so it does not combine with --m3-shape.";
        }

        if (DmMin < 0 || DmMax < DmMin || DmAlpha <= 0)
        {
            return "--dm-min/--dm-max/--dm-alpha are inconsistent.";
        }

        if (Groups < 0 || GroupMax < 3 || Channels < 0 || ChannelMax < 20 || Channels1k < 0 || Channels5k < 0)
        {
            return "Conversation counts must not be negative; --group-max is at least 3 and --channel-max at least 20.";
        }

        if (Messages < 0 || MaxPerConversation < 1 || Zipf < 0)
        {
            return "--messages, --max-per-conversation or --zipf is out of range.";
        }

        if (Days < 1 || TailDays < 0 || TailDays >= Days)
        {
            return "--days must be at least 1 and --tail-days below it.";
        }

        if (BodyMedian < 1 || BodyMedian > 4_000 || BodySigma < 0 || MetadataFraction is < 0 or > 1 || UnreadFraction is < 0 or > 1)
        {
            return "Body or fraction parameters are out of range.";
        }

        return null;
    }
}

[JsonSerializable(typeof(SeedParameters))]
[JsonSerializable(typeof(Ledger))]
[JsonSerializable(typeof(Guid[]))]
[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SeedJson : JsonSerializerContext;
