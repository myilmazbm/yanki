using Yanki.Core.Domain;

namespace Yanki.Seed;

/// <summary>
/// The whole seed in memory, before a row is written: users, conversations with their members, and how many
/// messages each conversation gets in the bulk part and in the interleaved tail. Built deterministically from
/// <see cref="SeedParameters"/>, so every command (run, resume, report) sees the same plan.
/// </summary>
/// <remarks>
/// Conversation ordinals: channels of 5,000 members first, then of 1,000, then the other channels, the groups and
/// the DMs. Members are stored per conversation as sorted user ordinals (compressed rows), which is also the
/// clustered order of <c>conversation_members</c>.
/// </remarks>
internal sealed class SeedPlan
{
    private SeedPlan(
        SeedParameters parameters,
        ConversationType[] types,
        string?[] titles,
        int[] memberOffsets,
        int[] members,
        int[] bulkCounts,
        int[] tailCounts,
        int clamped5k)
    {
        Parameters = parameters;
        Types = types;
        Titles = titles;
        MemberOffsets = memberOffsets;
        Members = members;
        BulkCounts = bulkCounts;
        TailCounts = tailCounts;
        Clamped5k = clamped5k;
    }

    public SeedParameters Parameters { get; }

    public int ConversationCount => Types.Length;

    public ConversationType[] Types { get; }

    /// <summary>Channel and group titles; null for DMs. Channel titles double as their slug.</summary>
    public string?[] Titles { get; }

    public int[] MemberOffsets { get; }

    public int[] Members { get; }

    public int[] BulkCounts { get; }

    public int[] TailCounts { get; }

    /// <summary>Size the 5k channels got when there are fewer than 5,000 users (0 when not clamped).</summary>
    public int Clamped5k { get; }

    public ReadOnlySpan<int> MembersOf(int conversation) =>
        Members.AsSpan(MemberOffsets[conversation], MemberOffsets[conversation + 1] - MemberOffsets[conversation]);

    public long MessageCount(int conversation) => (long)BulkCounts[conversation] + TailCounts[conversation];

    public static SeedPlan Build(SeedParameters p)
    {
        var types = new List<ConversationType>();
        var titles = new List<string?>();
        var offsets = new List<int> { 0 };
        var members = new List<int>();
        ulong seed = p.Seed;
        int clamped5k = 0;
        int regular = p.RegularUsers;

        void Add(ConversationType type, string? title, IEnumerable<int> who)
        {
            types.Add(type);
            titles.Add(title);
            int start = members.Count;
            members.AddRange(who);
            members.Sort(start, members.Count - start, Comparer<int>.Default);
            offsets.Add(members.Count);
        }

        for (int i = 0; i < p.Channels5k; i++)
        {
            int size = Math.Min(5_000, regular);
            if (size < 5_000)
            {
                clamped5k = size;
            }

            Add(ConversationType.Channel, $"load-5k-{i}", Sample(SplitMix.For(seed, 1, i), regular, size));
        }

        for (int i = 0; i < p.Channels1k; i++)
        {
            Add(ConversationType.Channel, $"load-1k-{i}", Sample(SplitMix.For(seed, 2, i), regular, Math.Min(1_000, regular)));
        }

        for (int i = 0; i < p.Channels; i++)
        {
            SplitMix rng = SplitMix.For(seed, 3, i);
            int size = (int)Math.Min(regular, rng.NextBoundedPareto(20, p.ChannelMax, 1.2));
            Add(ConversationType.Channel, $"load-ch-{i}", Sample(rng, regular, size));
        }

        for (int i = 0; i < p.Groups; i++)
        {
            SplitMix rng = SplitMix.For(seed, 4, i);
            int size = (int)Math.Min(regular, rng.NextBoundedPareto(3, p.GroupMax, 1.5));
            Add(ConversationType.Group, $"load-group-{i}", Sample(rng, regular, size));
        }

        // DMs: every user asks for a bounded-Pareto number of partners and picks half of them (the other half
        // arrive from the partners' own picks); a pair exists once.
        var pairs = new HashSet<long>();
        for (int user = 0; user < regular; user++)
        {
            SplitMix rng = SplitMix.For(seed, 5, user);
            int degree = (int)Math.Min(regular - 1, rng.NextBoundedPareto(Math.Max(p.DmMin, 0.5), Math.Max(p.DmMax, 1), p.DmAlpha));
            int picks = (degree + 1) / 2;
            for (int k = 0; k < picks; k++)
            {
                int other = rng.NextInt(regular - 1);
                if (other >= user)
                {
                    other++;
                }

                int a = Math.Min(user, other);
                int b = Math.Max(user, other);
                if (pairs.Add(((long)a * regular) + b))
                {
                    Add(ConversationType.Dm, null, [a, b]);
                }
            }
        }

        int count = types.Count;
        int[] memberOffsets = [.. offsets];
        int[] memberList = [.. members];
        if (p.Users > regular)
        {
            (memberOffsets, memberList) = AddHeavy(p, types, memberOffsets, memberList);
        }

        (int[] bulk, int[] tail) = SpreadMessages(p, count);
        return new SeedPlan(p, [.. types], [.. titles], memberOffsets, memberList, bulk, tail, clamped5k);
    }

    /// <summary>
    /// The heavy and over-limit users' memberships: each draws its count of distinct groups and channels uniformly
    /// (a partial Fisher-Yates shuffle). Their ordinals are above every regular user's, so appending keeps each
    /// conversation's member list sorted.
    /// </summary>
    private static (int[] Offsets, int[] Members) AddHeavy(SeedParameters p, List<ConversationType> types, int[] offsets, int[] members)
    {
        int count = types.Count;
        int[] candidates = [.. Enumerable.Range(0, count).Where(c => types[c] != ConversationType.Dm)];
        var extra = new List<int>[count];
        for (int user = p.RegularUsers; user < p.Users; user++)
        {
            int take = p.HeavyMemberships(user);
            SplitMix rng = SplitMix.For(p.Seed, 9, user);
            for (int k = 0; k < take; k++)
            {
                int j = k + rng.NextInt(candidates.Length - k);
                (candidates[k], candidates[j]) = (candidates[j], candidates[k]);
                int c = candidates[k];
                (extra[c] ??= []).Add(user);
            }
        }

        int[] newOffsets = new int[count + 1];
        var newMembers = new int[members.Length + extra.Sum(list => list?.Count ?? 0)];
        int at = 0;
        for (int c = 0; c < count; c++)
        {
            newOffsets[c] = at;
            int length = offsets[c + 1] - offsets[c];
            Array.Copy(members, offsets[c], newMembers, at, length);
            at += length;
            if (extra[c] is { } added)
            {
                added.CopyTo(newMembers, at);
                at += added.Count;
            }
        }

        newOffsets[count] = at;
        return (newOffsets, newMembers);
    }

    /// <summary>
    /// Zipf weights over a random rank order, capped per conversation (the excess goes to the uncapped ones), then
    /// a binomial split of each conversation's messages into the bulk part and the tail.
    /// </summary>
    private static (int[] Bulk, int[] Tail) SpreadMessages(SeedParameters p, int count)
    {
        var bulk = new int[count];
        var tail = new int[count];
        if (count == 0 || p.Messages == 0)
        {
            return (bulk, tail);
        }

        // Random permutation: rank[c] is the popularity rank of conversation c.
        int[] order = new int[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
        }

        SplitMix shuffle = SplitMix.For(p.Seed, 6);
        for (int i = count - 1; i > 0; i--)
        {
            int j = shuffle.NextInt(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }

        double[] weight = new double[count];
        for (int rank = 0; rank < count; rank++)
        {
            weight[order[rank]] = 1.0 / Math.Pow(rank + 1, p.Zipf);
        }

        long cap = p.MaxPerConversation;
        long[] counts = new long[count];
        bool[] capped = new bool[count];
        long remaining = p.Messages;
        for (int round = 0; round < 8 && remaining > 0; round++)
        {
            double total = 0;
            for (int c = 0; c < count; c++)
            {
                if (!capped[c])
                {
                    total += weight[c];
                }
            }

            if (total <= 0)
            {
                break;
            }

            long handed = 0;
            for (int c = 0; c < count; c++)
            {
                if (capped[c])
                {
                    continue;
                }

                long share = (long)Math.Floor(remaining * weight[c] / total);
                long room = cap - counts[c];
                long take = Math.Min(share, room);
                counts[c] += take;
                handed += take;
                if (counts[c] >= cap)
                {
                    capped[c] = true;
                }
            }

            remaining -= handed;
            if (handed == 0)
            {
                break;
            }
        }

        // Rounding remainder: one each to the most popular conversations that still have room.
        while (remaining > 0)
        {
            bool gave = false;
            for (int rank = 0; rank < count && remaining > 0; rank++)
            {
                int c = order[rank];
                if (counts[c] < cap)
                {
                    counts[c]++;
                    remaining--;
                    gave = true;
                }
            }

            if (!gave)
            {
                break;
            }
        }

        double tailShare = p.TailDays / p.Days;
        for (int c = 0; c < count; c++)
        {
            SplitMix rng = SplitMix.For(p.Seed, 7, c);
            long n = counts[c];
            long t = Binomial(ref rng, n, tailShare);
            tail[c] = (int)t;
            bulk[c] = (int)(n - t);
        }

        return (bulk, tail);
    }

    private static long Binomial(ref SplitMix rng, long n, double p)
    {
        if (n == 0 || p <= 0)
        {
            return 0;
        }

        double mean = n * p;
        if (mean > 30)
        {
            double sd = Math.Sqrt(mean * (1 - p));
            return Math.Clamp((long)Math.Round(mean + (sd * rng.NextGaussian())), 0, n);
        }

        // Poisson approximation (Knuth) for a small mean.
        double limit = Math.Exp(-mean);
        double product = rng.NextOpenDouble();
        long k = 0;
        while (product > limit)
        {
            k++;
            product *= rng.NextOpenDouble();
        }

        return Math.Min(k, n);
    }

    /// <summary><paramref name="size"/> distinct user ordinals out of <paramref name="users"/>.</summary>
    private static int[] Sample(SplitMix rng, int users, int size)
    {
        if (size >= users)
        {
            return Enumerable.Range(0, users).ToArray();
        }

        var chosen = new HashSet<int>();
        while (chosen.Count < size)
        {
            chosen.Add(rng.NextInt(users));
        }

        return [.. chosen];
    }

    /// <summary>Memberships per user ordinal.</summary>
    public int[] MembershipsPerUser()
    {
        var perUser = new int[Parameters.Users];
        foreach (int user in Members)
        {
            perUser[user]++;
        }

        return perUser;
    }
}
