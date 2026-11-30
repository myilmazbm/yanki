using Yanki.Seed;

namespace Yanki.SearchBench;

/// <summary>
/// The access list a query carries (docs/m3-plan.md T10, P18 (f)): the user's conversations, each with its
/// visibility bound (<c>visible_from_seq</c>) and the conversation's last seq when the request was made. A message
/// is visible when bound &lt;= seq &lt;= last; the upper end is what lets the conversation-driven form stop a
/// conversation once it has seen last - bound + 1 live documents (at most one live document per seq). Scopes with
/// no visible message are not in the request (P18 (f): the api node leaves them out); <see cref="Pruned"/> counts
/// them. <see cref="Numbers"/> are the conversations' dense numbers (the corpus index) for the dense-number form.
/// </summary>
internal sealed record AccessProfile(string Name, Guid[] Conversations, int[] Numbers, long[] FromSeq, long[] LastSeq, long VisibleDocuments, int Pruned)
{
    public double Share(int documents) => (double)VisibleDocuments / documents;

    public static AccessProfile Create(string name, Corpus corpus, IEnumerable<(int Conversation, long From)> scopes)
    {
        var numbers = new List<int>();
        var from = new List<long>();
        var last = new List<long>();
        long visible = 0;
        int pruned = 0;
        foreach ((int c, long bound) in scopes)
        {
            long end = corpus.MessageCount[c];
            if (bound > end)
            {
                pruned++;
                continue;
            }

            numbers.Add(c);
            from.Add(bound);
            last.Add(end);
            visible += end - bound + 1;
        }

        return new AccessProfile(name, [.. numbers.Select(c => corpus.ConversationIds[c])], [.. numbers], [.. from], [.. last], visible, pruned);
    }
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
                "thin-20000" => Thin(corpus, name, 20_000, 21),
                "thin-100000" => Thin(corpus, name, 100_000, 22),
                _ => throw new ArgumentException($"Unknown access profile '{name}'."),
            });
        }

        return profiles;
    }

    public static readonly string[] Default = ["member-100", "member-1000", "heavy-1000", "quiet-1000", "member-20000", "member-100000", "quiet-20000", "quiet-100000", "sparse-20000", "sparse-100000", "thin-20000", "thin-100000"];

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
        return Build(corpus, name, QuietConversations(corpus, count), salt);
    }

    private static AccessProfile Sparse(Corpus corpus, string name, int count, long salt)
    {
        // The first step's corner: the 1,000 quietest conversations as in quiet-1000, plus member-weighted others
        // whose bound lies past their last message. Since P18 (f) the api node leaves those out, so the request
        // carries only the quiet ones (Pruned counts the rest); kept to show that.
        int[] quiet = QuietConversations(corpus, 1_000);
        var quietSet = quiet.ToHashSet();
        var rng = SplitMix.For(corpus.Seed, 10, salt);
        int[] others = [.. Enumerable.Range(0, corpus.ConversationIds.Length)
            .Where(c => !quietSet.Contains(c))
            .Select(c => (c, key: Math.Log(rng.NextOpenDouble()) / corpus.Members[c]))
            .OrderByDescending(x => x.key)
            .Take(count - quiet.Length)
            .Select(x => x.c)];
        return AccessProfile.Create(name, corpus, [.. quiet.Select(c => (c, 1L)), .. others.Select(c => (c, (long)corpus.MessageCount[c] + 1))]);
    }

    private static AccessProfile Thin(Corpus corpus, string name, int count, long salt)
    {
        // The sparse corner after P18 (f): many conversations, each with one to three visible messages (joined
        // without history shortly before the query), so every scope is in the request and the visible total is
        // a few per scope. Member-weighted like member-*, so big channels are among them.
        var rng = SplitMix.For(corpus.Seed, 10, salt);
        int[] chosen = [.. Enumerable.Range(0, corpus.ConversationIds.Length)
            .Where(c => corpus.MessageCount[c] > 0)
            .Select(c => (c, key: Math.Log(rng.NextOpenDouble()) / corpus.Members[c]))
            .OrderByDescending(x => x.key)
            .Take(count)
            .Select(x => x.c)];
        var bounds = SplitMix.For(corpus.Seed, 11, salt);
        return AccessProfile.Create(name, corpus, chosen.Select(c => (c, Math.Max(1, corpus.MessageCount[c] - (long)bounds.NextInt(3)))));
    }

    private static int[] QuietConversations(Corpus corpus, int count) => [.. Enumerable.Range(0, corpus.ConversationIds.Length)
        .Where(c => corpus.MessageCount[c] > 0)
        .OrderBy(c => corpus.Weight[c])
        .Take(count)];

    private static AccessProfile Build(Corpus corpus, string name, int[] chosen, long salt)
    {
        var rng = SplitMix.For(corpus.Seed, 11, salt);
        var scopes = new (int, long)[chosen.Length];
        for (int k = 0; k < chosen.Length; k++)
        {
            int c = chosen[k];
            long last = corpus.MessageCount[c];
            long bound = corpus.Kind[c] != 0 && last > 1 && rng.NextDouble() < 0.10 ? 1 + rng.NextInt((int)last) : 1;
            scopes[k] = (c, bound);
        }

        return AccessProfile.Create(name, corpus, scopes);
    }
}
