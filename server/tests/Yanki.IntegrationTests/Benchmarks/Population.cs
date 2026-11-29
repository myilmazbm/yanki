using System.Data;
using System.Data.SqlTypes;
using Microsoft.Data.SqlClient;
using Yanki.Data.ValueGeneration;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// Users, conversations and memberships of a spike database, plus the per-conversation message
/// counts the bulk load writes and the weights the send phase samples from.
/// </summary>
/// <remarks>
/// Shape per 20k users (scales linearly): 150k DMs, 45k groups of 3..50 members, 5k channels of
/// 20..400 members, of which 20 have 1,000 and 2 have 5,000 members; about 120 memberships per user.
/// Activity is skewed: each conversation gets a log-normal weight (sigma 1.5; channels x3), the hot
/// channel (1,000 members) gets twice the largest weight. Message counts of the bulk load and the
/// target of every later send are drawn from these weights.
/// </remarks>
internal sealed class Population
{
    public const byte Dm = 0;
    public const byte Group = 1;
    public const byte Channel = 2;

    private Population(Guid[] users, Guid[] conversations, byte[] types, int[][] members, long[] counts, double[] cumulative, int hotChannel)
    {
        Users = users;
        Conversations = conversations;
        Types = types;
        Members = members;
        Counts = counts;
        Cumulative = cumulative;
        HotChannel = hotChannel;
    }

    /// <summary>User ids, ascending in SQL Server order.</summary>
    public Guid[] Users { get; }

    /// <summary>Conversation ids, ascending in SQL Server order (the bulk load relies on it).</summary>
    public Guid[] Conversations { get; }

    public byte[] Types { get; }

    /// <summary>Member user indexes per conversation, ascending (= SQL order of the user ids).</summary>
    public int[][] Members { get; }

    /// <summary>Messages the bulk load writes per conversation.</summary>
    public long[] Counts { get; }

    public double[] Cumulative { get; }

    /// <summary>Index of a 1,000-member channel with the highest activity weight.</summary>
    public int HotChannel { get; }

    public long TotalMessages => Counts.Sum();

    public long MemberRows => Members.Sum(m => (long)m.Length);

    public static Population Build(int userCount, long totalMessages, int seed)
    {
        var rng = new Random(seed);
        var users = Enumerable.Range(0, userCount).Select(_ => SequentialGuid.Next()).ToArray();
        Array.Sort(users, CompareSql);

        var dms = userCount * 15 / 2;
        var groups = userCount * 9 / 4;
        var channels = Math.Max(30, userCount / 4);
        var total = dms + groups + channels;

        var conversations = Enumerable.Range(0, total).Select(_ => SequentialGuid.Next()).ToArray();
        Array.Sort(conversations, CompareSql);

        // Types interleaved in creation order, as in a real system.
        var types = new byte[total];
        for (var i = 0; i < total; i++)
        {
            types[i] = i < dms ? Dm : i < dms + groups ? Group : Channel;
        }

        rng.Shuffle(types);

        var members = new int[total][];
        var weights = new double[total];
        var channelOrdinal = 0;
        var hot = -1;
        for (var c = 0; c < total; c++)
        {
            int size;
            switch (types[c])
            {
                case Dm:
                    size = 2;
                    break;
                case Group:
                    size = rng.Next(3, 51);
                    break;
                default:
                    size = channelOrdinal < 2 ? 5000 : channelOrdinal < 22 ? 1000 : rng.Next(20, 401);
                    if (channelOrdinal == 2)
                    {
                        hot = c;
                    }

                    channelOrdinal++;
                    break;
            }

            members[c] = Sample(rng, userCount, Math.Min(size, userCount));
            var normal = Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2.0 * Math.PI * rng.NextDouble());
            weights[c] = Math.Exp(1.5 * normal) * (types[c] == Channel ? 3.0 : 1.0);
        }

        weights[hot] = 2.0 * weights.Max();

        var weightSum = weights.Sum();
        var counts = new long[total];
        var cumulative = new double[total];
        var running = 0.0;
        for (var c = 0; c < total; c++)
        {
            var expected = totalMessages * weights[c] / weightSum;
            counts[c] = (long)Math.Floor(expected) + (rng.NextDouble() < expected - Math.Floor(expected) ? 1 : 0);
            running += weights[c] / weightSum;
            cumulative[c] = running;
        }

        return new Population(users, conversations, types, members, counts, cumulative, hot);
    }

    /// <summary>A conversation index drawn by activity weight.</summary>
    public int NextConversation(Random rng)
    {
        var index = Array.BinarySearch(Cumulative, rng.NextDouble());
        if (index < 0)
        {
            index = ~index;
        }

        return Math.Min(index, Cumulative.Length - 1);
    }

    public Guid NextSender(Random rng, int conversation)
    {
        var list = Members[conversation];
        return Users[list[rng.Next(list.Length)]];
    }

    public static int CompareSql(Guid a, Guid b) => new SqlGuid(a).CompareTo(new SqlGuid(b));

    /// <summary>Writes users-independent conversation and member rows (no FK to users in the spike).</summary>
    public async Task LoadConversationsAsync(SpikeDatabase db, DateTime createdAt, CancellationToken ct)
    {
        var c = -1;
        using (var conversations = new RowReader(13, values =>
        {
            if (++c >= Conversations.Length)
            {
                return false;
            }

            values[0] = Conversations[c];
            values[1] = Types[c];
            values[2] = "corp.example";
            values[3] = DBNull.Value;
            values[4] = DBNull.Value;
            values[5] = Types[c] == Dm ? DBNull.Value : "conversation";
            values[6] = Counts[c];
            values[7] = createdAt;
            values[8] = false;
            values[9] = createdAt;
            values[10] = createdAt;
            values[11] = 1L;
            values[12] = 0L;
            return true;
        }))
        {
            await BulkAsync(db, "conversations", conversations, ["id"], ct);
        }

        var conv = 0;
        var position = -1;
        using var memberRows = new RowReader(10, values =>
        {
            while (conv < Members.Length && ++position >= Members[conv].Length)
            {
                conv++;
                position = -1;
            }

            if (conv >= Members.Length)
            {
                return false;
            }

            values[0] = Conversations[conv];
            values[1] = Users[Members[conv][position]];
            values[2] = (byte)(position == 0 ? 2 : 0);
            values[3] = Counts[conv];
            values[4] = 0;
            values[5] = false;
            values[6] = (byte)0;
            values[7] = createdAt;
            values[8] = createdAt;
            values[9] = 0L;
            return true;
        });
        await BulkAsync(db, "conversation_members", memberRows, ["conversation_id", "user_id"], ct);
    }

    public static async Task BulkAsync(SpikeDatabase db, string table, IDataReader rows, string[] orderedBy, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        using var bulk = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, null)
        {
            DestinationTableName = "dbo." + table,
            BatchSize = 500_000,
            BulkCopyTimeout = 0,
            EnableStreaming = true,
        };
        for (var i = 0; i < rows.FieldCount; i++)
        {
            bulk.ColumnMappings.Add(i, i);
        }

        foreach (var column in orderedBy)
        {
            bulk.ColumnOrderHints.Add(column, SortOrder.Ascending);
        }

        await bulk.WriteToServerAsync(rows, ct);
    }

    private static int[] Sample(Random rng, int userCount, int size)
    {
        var chosen = new HashSet<int>();
        while (chosen.Count < size)
        {
            chosen.Add(rng.Next(userCount));
        }

        var result = chosen.ToArray();
        Array.Sort(result);
        return result;
    }
}
