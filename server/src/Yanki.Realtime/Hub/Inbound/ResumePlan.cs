using Yanki.Core.Data;
using Yanki.Protocol.V1;

namespace Yanki.Realtime.Hub.Inbound;

/// <summary>
/// The resume request of one Hello after canonicalisation (docs/protocol.md "Resume (M2)", "Plan"): keys in
/// canonical form, the smaller value of duplicate keys, negative values clamped to 0.
/// </summary>
internal sealed class ResumeRequest
{
    private ResumeRequest(Dictionary<Guid, long> since, Dictionary<Guid, long> sinceRev, int unionCount, bool named)
    {
        Since = since;
        SinceRev = sinceRev;
        UnionCount = unionCount;
        NamesAnything = named;
        var keys = new HashSet<Guid>(since.Keys);
        keys.UnionWith(sinceRev.Keys);
        Keys = [.. keys.OrderBy(static k => k.ToString("D"), StringComparer.Ordinal)];
    }

    /// <summary><c>since</c> by canonical conversation id.</summary>
    public IReadOnlyDictionary<Guid, long> Since { get; }

    /// <summary><c>sinceRev</c> by canonical conversation id.</summary>
    public IReadOnlyDictionary<Guid, long> SinceRev { get; }

    /// <summary>Distinct entries of <c>since ∪ sinceRev</c>, a key that does not canonicalise counted once by its raw text.</summary>
    public int UnionCount { get; }

    /// <summary>The canonical keys of the union, in canonical string order (invalid keys are not here: they are skipped).</summary>
    public IReadOnlyList<Guid> Keys { get; }

    /// <summary>False when the Hello has neither <c>since</c> nor <c>sinceRev</c> entries: no replay and no <c>ReplayComplete</c>.</summary>
    public bool NamesAnything { get; }

    public static ResumeRequest From(Hello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        var invalid = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<Guid, long> since = Canonicalise(hello.Since, invalid);
        Dictionary<Guid, long> sinceRev = Canonicalise(hello.SinceRev, invalid);

        int union = since.Count + invalid.Count;
        foreach (Guid key in sinceRev.Keys)
        {
            if (!since.ContainsKey(key))
            {
                union++;
            }
        }

        return new ResumeRequest(since, sinceRev, union, hello.Since.Count + hello.SinceRev.Count > 0);
    }

    private static Dictionary<Guid, long> Canonicalise(Google.Protobuf.Collections.MapField<string, long> map, HashSet<string> invalid)
    {
        var result = new Dictionary<Guid, long>(map.Count);
        foreach (KeyValuePair<string, long> entry in map)
        {
            if (!RequestRules.TryParseId(entry.Key, out Guid id))
            {
                invalid.Add(entry.Key);
                continue;
            }

            long value = Math.Max(0, entry.Value);
            result[id] = result.TryGetValue(id, out long existing) ? Math.Min(existing, value) : value;
        }

        return result;
    }
}

/// <summary>One conversation the replay will stream.</summary>
/// <param name="ConversationId">The conversation.</param>
/// <param name="AfterSeq"><c>since[C]</c> when C is in <c>since</c>; null otherwise (no seq stream).</param>
/// <param name="AfterRev"><c>sinceRev[C]</c> when C is in <c>sinceRev</c>; null otherwise (no rev stream).</param>
/// <param name="EstimatedFrames"><c>n(C)</c> of the plan.</param>
internal sealed record PlannedReplay(Guid ConversationId, long? AfterSeq, long? AfterRev, long EstimatedFrames);

/// <summary>
/// The plan of one replay (docs/protocol.md "Resume (M2)", steps 2 to 4), computed from the bounds read of
/// every requested conversation. Pure.
/// </summary>
/// <param name="Replays">Conversations to replay, in plan order (<c>n</c>, then canonical id string, ascending).</param>
/// <param name="Resync">Conversations that get <c>ResyncRequired</c>, in canonical string order.</param>
/// <param name="Skipped">Conversations the read did not return (not a member, no such conversation): no frame at all.</param>
internal sealed record ResumePlan(IReadOnlyList<PlannedReplay> Replays, IReadOnlyList<Guid> Resync, IReadOnlyList<Guid> Skipped)
{
    public static ResumePlan Create(ResumeRequest request, IReadOnlyList<ReplayReadResult> bounds, int maxPerConversation, int maxPerHello)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(bounds);

        var byId = new Dictionary<Guid, ReplayReadResult>(bounds.Count);
        foreach (ReplayReadResult result in bounds)
        {
            byId[result.ConversationId] = result;
        }

        var resync = new List<Guid>();
        var skipped = new List<Guid>();
        var candidates = new List<PlannedReplay>();
        foreach (Guid c in request.Keys)
        {
            if (!byId.TryGetValue(c, out ReplayReadResult? r))
            {
                skipped.Add(c);
                continue;
            }

            long? since = request.Since.TryGetValue(c, out long s) ? s : null;
            long? sinceRev = request.SinceRev.TryGetValue(c, out long sr) ? sr : null;
            if ((since is { } a && a > r.LastSeq) || (sinceRev is { } b && b > r.LastRev))
            {
                resync.Add(c);
                continue;
            }

            long n = 0;
            if (since is { } from)
            {
                n += Math.Max(0, r.LastSeq - Math.Max(from, r.VisibleFromSeq - 1));
            }

            if (sinceRev is { } fromRev)
            {
                n += r.LastRev - fromRev;
            }

            if (n > maxPerConversation)
            {
                resync.Add(c);
                continue;
            }

            candidates.Add(new PlannedReplay(c, since, sinceRev, n));
        }

        candidates.Sort(static (x, y) =>
        {
            int byFrames = x.EstimatedFrames.CompareTo(y.EstimatedFrames);
            return byFrames != 0
                ? byFrames
                : string.CompareOrdinal(x.ConversationId.ToString("D"), y.ConversationId.ToString("D"));
        });

        var replays = new List<PlannedReplay>(candidates.Count);
        long total = 0;
        int index = 0;
        for (; index < candidates.Count; index++)
        {
            if (total + candidates[index].EstimatedFrames > maxPerHello)
            {
                break;
            }

            total += candidates[index].EstimatedFrames;
            replays.Add(candidates[index]);
        }

        for (; index < candidates.Count; index++)
        {
            resync.Add(candidates[index].ConversationId);
        }

        resync.Sort(static (x, y) => string.CompareOrdinal(x.ToString("D"), y.ToString("D")));
        return new ResumePlan(replays, resync, skipped);
    }
}
