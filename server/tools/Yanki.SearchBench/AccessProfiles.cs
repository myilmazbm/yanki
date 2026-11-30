using Yanki.Seed;

namespace Yanki.SearchBench;

/// <summary>
/// The access list a query carries (docs/m3-plan.md T10): the user's conversations, each with its visibility
/// bound (<c>visible_from_seq</c>: a message is visible when its seq is at least the bound).
/// </summary>
internal sealed record AccessProfile(string Name, Guid[] Conversations, long[] FromSeq, long VisibleDocuments)
{
    public double Share(int documents) => (double)VisibleDocuments / documents;
}

/// <summary>
/// The query users of the measurement. Memberships are drawn in proportion to the conversations' member counts
/// (a user is in a 1,000-member channel 500 times as often as in a given DM); 10 % of a user's group and channel
/// memberships start in the middle of the conversation (a bound above 1).
/// </summary>
internal static class AccessProfiles
{
    public static IReadOnlyList<AccessProfile> Create(Corpus corpus, IReadOnlyCollection<string> names)
    {
        var profiles = new List<AccessProfile>();
        foreach (string name in names)
        {
            profiles.Add(name switch
            {
                "member-100" => ByMembers(corpus, name, 100, 11),
                "member-1000" => ByMembers(corpus, name, 1_000, 12),
                "heavy-1000" => Heavy(corpus, name, 1_000, 13),
                "quiet-1000" => Quiet(corpus, name, 1_000, 14),
                "member-20000" => ByMembers(corpus, name, 20_000, 15),
                "member-100000" => ByMembers(corpus, name, 100_000, 16),
                "quiet-20000" => Quiet(corpus, name, 20_000, 17),
                "quiet-100000" => Quiet(corpus, name, 100_000, 18),
                "sparse-20000" => Sparse(corpus, name, 20_000, 19),
                "sparse-100000" => Sparse(corpus, name, 100_000, 20),
                _ => throw new ArgumentException($"Unknown access profile '{name}'."),
            });
        }

        return profiles;
    }

    public static readonly string[] Default = ["member-100", "member-1000", "heavy-1000", "quiet-1000", "member-20000", "member-100000", "quiet-20000", "quiet-100000", "sparse-20000", "sparse-100000"];

    private static AccessProfile ByMembers(Corpus corpus, string name, int count, long salt)
    {
        // Weighted sampling without replacement (Efraimidis-Spirakis keys).
        var rng = SplitMix.For(corpus.Seed, 10, salt);
        int[] chosen = [.. Enumerable.Range(0, corpus.ConversationIds.Length)
            .Select(c => (c, key: Math.Log(rng.NextOpenDouble()) / corpus.Members[c]))
            .OrderByDescending(x => x.key)
            .Take(count)
            .Select(x => x.c)];
        return Build(corpus, name, chosen, salt);
    }

    private static AccessProfile Heavy(Corpus corpus, string name, int count, long salt)
    {
        // Every large channel (the 22 last conversations, including the hottest) plus member-weighted others.
        int n = corpus.ConversationIds.Length;
        var large = Enumerable.Range(n - 22, 22).ToHashSet();
        var rng = SplitMix.For(corpus.Seed, 10, salt);
        int[] chosen = [.. large.Concat(Enumerable.Range(0, n - 22)
            .Select(c => (c, key: Math.Log(rng.NextOpenDouble()) / corpus.Members[c]))
            .OrderByDescending(x => x.key)
            .Take(count - large.Count)
            .Select(x => x.c))];
        return Build(corpus, name, chosen, salt);
    }

    private static AccessProfile Quiet(Corpus corpus, string name, int count, long salt)
    {
        // The quietest conversations that have at least one message: the worst case for a query driven by the
        // term's postings, since almost no posting belongs to the user. With 20,000 or 100,000 of them (P10 allows
        // up to 100,000 conversations), also the worst case for the filter-driven form.
        int[] chosen = [.. Enumerable.Range(0, corpus.ConversationIds.Length)
            .Where(c => corpus.MessageCount[c] > 0)
            .OrderBy(c => corpus.Weight[c])
            .Take(count)];
        return Build(corpus, name, chosen, salt);
    }

    private static AccessProfile Sparse(Corpus corpus, string name, int count, long salt)
    {
        // Many conversations, almost nothing visible: the 1,000 quietest conversations as in quiet-1000, plus
        // member-weighted others whose bound lies past their last message (joined without history, or empty
        // DMs). The share of quiet-1000 with the conversation count of P10's upper bound: the corner where the
        // postings-driven form reads ~k / share postings and the filter-driven form pays for every conversation.
        AccessProfile quiet = Quiet(corpus, name, 1_000, salt);
        var quietSet = quiet.Conversations.ToHashSet();
        var rng = SplitMix.For(corpus.Seed, 10, salt);
        int[] others = [.. Enumerable.Range(0, corpus.ConversationIds.Length)
            .Where(c => !quietSet.Contains(corpus.ConversationIds[c]))
            .Select(c => (c, key: Math.Log(rng.NextOpenDouble()) / corpus.Members[c]))
            .OrderByDescending(x => x.key)
            .Take(count - quiet.Conversations.Length)
            .Select(x => x.c)];
        Guid[] ids = [.. quiet.Conversations, .. others.Select(c => corpus.ConversationIds[c])];
        long[] from = [.. quiet.FromSeq, .. others.Select(c => (long)corpus.MessageCount[c] + 1)];
        return new AccessProfile(name, ids, from, quiet.VisibleDocuments);
    }

    private static AccessProfile Build(Corpus corpus, string name, int[] chosen, long salt)
    {
        var rng = SplitMix.For(corpus.Seed, 11, salt);
        var ids = new Guid[chosen.Length];
        var from = new long[chosen.Length];
        long visible = 0;
        for (int k = 0; k < chosen.Length; k++)
        {
            int c = chosen[k];
            ids[k] = corpus.ConversationIds[c];
            long last = corpus.MessageCount[c];
            long bound = corpus.Kind[c] != 0 && last > 1 && rng.NextDouble() < 0.10 ? 1 + rng.NextInt((int)last) : 1;
            from[k] = bound;
            visible += Math.Max(0, last - bound + 1);
        }

        return new AccessProfile(name, ids, from, visible);
    }
}
