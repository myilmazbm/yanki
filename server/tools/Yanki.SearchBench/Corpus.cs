using Yanki.Seed;

namespace Yanki.SearchBench;

/// <summary>
/// The population and message stream of a search measurement, fully determined by (seed, document count).
/// Conversations follow the M2 schema spike's shape (docs/m2-measurements.md section 1.2): 75 % DMs, 22.5 % groups
/// (3-50 members), 2.5 % channels (20-400 members; 20 of 1,000 and 2 of 5,000), activity weight log-normal
/// (sigma 1.5, channels x3, the hottest channel twice the largest weight). Message <c>i</c> of the stream is the
/// i-th in time: its time grows with i, its conversation is drawn by weight and its <c>seq</c> counts up inside the
/// conversation. The text of message i depends only on (seed, i), so every insertion order indexes the same set.
/// </summary>
internal sealed class Corpus
{
    public const long StartMs = 1_700_000_000_000; // 2023-11-14, arbitrary
    public const long SpanMs = 730L * 24 * 3600 * 1000;

    private Corpus(ulong seed, int documents, int conversations)
    {
        Seed = seed;
        Documents = documents;
        ConversationIds = new Guid[conversations];
        Members = new int[conversations];
        Kind = new byte[conversations];
        Weight = new double[conversations];
        MessageCount = new int[conversations];
        DocConversation = new int[documents];
        DocSeq = new int[documents];
    }

    public ulong Seed { get; }

    public int Documents { get; }

    public int Users { get; private init; }

    public Guid[] ConversationIds { get; }

    public int[] Members { get; }

    /// <summary>0 DM, 1 group, 2 channel.</summary>
    public byte[] Kind { get; }

    public double[] Weight { get; }

    public int[] MessageCount { get; }

    public int[] DocConversation { get; }

    public int[] DocSeq { get; }

    public static Corpus Create(ulong seed, int documents, int conversations = 200_000, int users = 20_000)
    {
        var corpus = new Corpus(seed, documents, conversations) { Users = users };
        int dms = conversations * 3 / 4;
        int groups = conversations * 9 / 40;
        double maxWeight = 0;
        int hottest = -1;
        for (int c = 0; c < conversations; c++)
        {
            SplitMix rng = SplitMix.For(seed, 1, c);
            corpus.ConversationIds[c] = rng.NextGuid();
            byte kind = c < dms ? (byte)0 : c < dms + groups ? (byte)1 : (byte)2;
            corpus.Kind[c] = kind;
            corpus.Members[c] = kind switch
            {
                0 => 2,
                1 => 3 + rng.NextInt(48),
                _ => (int)rng.NextBoundedPareto(20, 400, 1.2),
            };
            double weight = Math.Exp(1.5 * rng.NextGaussian()) * (kind == 2 ? 3 : 1);
            corpus.Weight[c] = weight;
            if (weight > maxWeight)
            {
                maxWeight = weight;
            }
        }

        // The large channels are the last ones; the hottest is the first 5,000-member channel.
        for (int k = 0; k < 22 && k < conversations; k++)
        {
            int c = conversations - 1 - k;
            corpus.Members[c] = k < 2 ? 5_000 : 1_000;
            if (k == 0)
            {
                hottest = c;
            }
        }

        corpus.Weight[hottest] = 2 * maxWeight;

        var alias = new AliasTable(corpus.Weight);
        for (int i = 0; i < documents; i++)
        {
            SplitMix rng = SplitMix.For(seed, 2, i);
            int c = alias.Next(ref rng);
            corpus.DocConversation[i] = c;
            corpus.DocSeq[i] = ++corpus.MessageCount[c];
        }

        return corpus;
    }

    public static long TimeOf(long i, int documents) => StartMs + (long)(i * ((double)SpanMs / documents));

    public long TimeOf(long i) => TimeOf(i, Documents);

    /// <summary>
    /// The time a message carries when the feed is disordered: its stream position moved by up to
    /// <paramref name="jitter"/> positions either way (uniform, fixed per position). The live feed adds documents
    /// in commit order, but <c>created_at</c> is the sending node's clock taken before the row lock
    /// (docs/data-model.md), so commit order and time order differ by clock skew and lock waits. The skew is
    /// expressed in positions, not milliseconds, because the corpus spreads its messages over two years (about
    /// one every 2 s at 30M) while the product's peak is hundreds per second. Zero gives <see cref="TimeOf(long)"/>.
    /// </summary>
    public long FeedTime(long i, double jitter)
    {
        if (jitter <= 0)
        {
            return TimeOf(i);
        }

        double shift = ((SplitMix.For(Seed, 6, i).NextDouble() * 2) - 1) * jitter;
        return StartMs + (long)((i + shift) * ((double)SpanMs / Documents));
    }

    /// <summary>
    /// The earlier position the message at stream position <paramref name="i"/> edits right after it is sent, or
    /// -1 (a share <paramref name="edits"/> of positions edit one). The distance is log-uniform between 1 and i:
    /// most edits are of recent messages, some of old ones. An edit re-adds the edited document with its original
    /// time and seq and a new body.
    /// </summary>
    public long EditOf(long i, double edits)
    {
        if (edits <= 0 || i < 1)
        {
            return -1;
        }

        SplitMix rng = SplitMix.For(Seed, 7, i);
        if (rng.NextDouble() >= edits)
        {
            return -1;
        }

        long lag = Math.Clamp((long)Math.Exp(rng.NextDouble() * Math.Log(i)), 1, i);
        return i - lag;
    }

    /// <summary>The message id of stream position i (random bytes; the index only stores it).</summary>
    public Guid MessageId(long i) => SplitMix.For(Seed, 3, i).NextGuid();

    public int SenderOf(long i) => SplitMix.For(Seed, 4, i).NextInt(Users);

    /// <summary>
    /// The order a rebuild reads SQL in: the clustered key of <c>messages</c> is (conversation_id, seq), so a full
    /// scan yields conversations one after another (in id order) and each in seq order. Only positions below
    /// <paramref name="limit"/> are included.
    /// </summary>
    public int[] ScanOrder(int limit)
    {
        int conversations = ConversationIds.Length;
        int[] byId = [.. Enumerable.Range(0, conversations).OrderBy(c => ConversationIds[c])];
        int[] rankOf = new int[conversations];
        for (int r = 0; r < conversations; r++)
        {
            rankOf[byId[r]] = r;
        }

        int[] start = new int[conversations + 1];
        for (int i = 0; i < limit; i++)
        {
            start[rankOf[DocConversation[i]] + 1]++;
        }

        for (int r = 0; r < conversations; r++)
        {
            start[r + 1] += start[r];
        }

        int[] order = new int[limit];
        for (int i = 0; i < limit; i++)
        {
            order[start[rankOf[DocConversation[i]]]++] = i;
        }

        return order;
    }
}

/// <summary>Walker's alias method: O(1) draws from a discrete distribution.</summary>
internal sealed class AliasTable
{
    private readonly double[] _probability;
    private readonly int[] _alias;

    public AliasTable(IReadOnlyList<double> weights)
    {
        int n = weights.Count;
        _probability = new double[n];
        _alias = new int[n];
        double sum = weights.Sum();
        double[] scaled = [.. weights.Select(w => w * n / sum)];
        var small = new Stack<int>();
        var large = new Stack<int>();
        for (int i = 0; i < n; i++)
        {
            (scaled[i] < 1 ? small : large).Push(i);
        }

        while (small.Count > 0 && large.Count > 0)
        {
            int s = small.Pop();
            int l = large.Pop();
            _probability[s] = scaled[s];
            _alias[s] = l;
            scaled[l] = scaled[l] + scaled[s] - 1;
            (scaled[l] < 1 ? small : large).Push(l);
        }

        while (large.Count > 0)
        {
            _probability[large.Pop()] = 1;
        }

        while (small.Count > 0)
        {
            _probability[small.Pop()] = 1;
        }
    }

    public int Next(ref SplitMix rng)
    {
        int column = rng.NextInt(_probability.Length);
        return rng.NextDouble() < _probability[column] ? column : _alias[column];
    }
}
