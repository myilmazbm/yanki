using System.Buffers.Binary;
using Yanki.Core.Data;
using Yanki.Core.Text;

namespace Yanki.Core.Users;

/// <summary>
/// An immutable in-memory index of the active users for the directory search (docs/protocol.md "Kullanıcı dizini"):
/// every entry folded once with <see cref="NameFolding.Fold"/> when the index is built, held in two arrays sorted
/// ordinally, one by the folded display name (then the canonical id string: the protocol's result order) and one by the
/// folded UPN. A prefix is a contiguous range of an ordinally sorted array, so a search is two binary searches and a
/// walk over at most the matching entries: no folding of stored names and no SQL per keystroke. Thread-safe (read only).
/// </summary>
/// <remarks>
/// Why in memory: the folding is .NET's invariant lower-casing plus the protocol's Turkish letters, which T-SQL cannot
/// reproduce exactly, and <c>users</c> has no index on a name; a SQL-served prefix search would fold every row per
/// keystroke (a scan). At 50,000 users the index holds about 100,000 short strings.
/// </remarks>
public sealed class UserDirectoryIndex
{
    private readonly Entry[] _byName;
    private readonly UpnEntry[] _byUpn;

    private UserDirectoryIndex(Entry[] byName, UpnEntry[] byUpn)
    {
        _byName = byName;
        _byUpn = byUpn;
    }

    /// <summary>An index with no user.</summary>
    public static UserDirectoryIndex Empty { get; } = new([], []);

    /// <summary>Number of users held.</summary>
    public int Count => _byName.Length;

    /// <summary>
    /// Builds the index from the active users (<see cref="DirectoryUserRecord.Active"/> must be true; the caller reads
    /// only active rows). Each id at most once.
    /// </summary>
    public static UserDirectoryIndex Build(IReadOnlyCollection<DirectoryUserRecord> activeUsers)
    {
        ArgumentNullException.ThrowIfNull(activeUsers);

        var byName = new Entry[activeUsers.Count];
        int n = 0;
        Span<byte> id = stackalloc byte[16];
        foreach (DirectoryUserRecord user in activeUsers)
        {
            if (!user.Active)
            {
                throw new ArgumentException("Only active users are indexed.", nameof(activeUsers));
            }

            user.Id.TryWriteBytes(id, bigEndian: true, out _);
            byName[n++] = new Entry(user, NameFolding.Fold(user.DisplayName), BinaryPrimitives.ReadUInt64BigEndian(id), BinaryPrimitives.ReadUInt64BigEndian(id[8..]));
        }

        Array.Sort(byName, CompareEntries);

        var byUpn = new List<UpnEntry>(byName.Length);
        for (int rank = 0; rank < byName.Length; rank++)
        {
            if (byName[rank].User.Upn is { } upn)
            {
                byUpn.Add(new UpnEntry(NameFolding.Fold(upn), rank));
            }
        }

        UpnEntry[] upns = byUpn.ToArray();
        Array.Sort(upns, static (a, b) => string.CompareOrdinal(a.FoldedUpn, b.FoldedUpn));
        return new UserDirectoryIndex(byName, upns);
    }

    /// <summary>
    /// The users whose folded display name or folded UPN starts with <paramref name="foldedPrefix"/>, ordered by the
    /// folded display name (ordinal), ties by the canonical id string; at most <paramref name="limit"/>.
    /// </summary>
    /// <param name="foldedPrefix">The folded query (<see cref="NameFolding.Fold"/> of the trimmed text); not empty.</param>
    /// <param name="limit">At least 1.</param>
    public IReadOnlyList<DirectoryUserRecord> Search(string foldedPrefix, int limit)
    {
        ArgumentException.ThrowIfNullOrEmpty(foldedPrefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        // The display name matches: ranks [nameStart, nameEnd), already in result order.
        int nameStart = LowerBound(_byName, foldedPrefix, static e => e.FoldedName);
        int nameEnd = PrefixEnd(_byName, nameStart, foldedPrefix, static e => e.FoldedName);

        // The UPN matches outside that range: keep the `limit` smallest ranks (a max-heap on the rank).
        int upnStart = LowerBound(_byUpn, foldedPrefix, static e => e.FoldedUpn);
        PriorityQueue<int, int>? best = null;
        for (int i = upnStart; i < _byUpn.Length && _byUpn[i].FoldedUpn.StartsWith(foldedPrefix, StringComparison.Ordinal); i++)
        {
            int rank = _byUpn[i].Rank;
            if (rank >= nameStart && rank < nameEnd)
            {
                continue; // found by its name already
            }

            best ??= new PriorityQueue<int, int>(limit + 1);
            if (best.Count < limit)
            {
                best.Enqueue(rank, -rank);
            }
            else if (best.TryPeek(out int worst, out _) && rank < worst)
            {
                best.EnqueueDequeue(rank, -rank);
            }
        }

        int[] upnRanks = [];
        if (best is not null)
        {
            upnRanks = new int[best.Count];
            for (int i = upnRanks.Length - 1; i >= 0; i--)
            {
                upnRanks[i] = best.Dequeue(); // largest first
            }
        }

        // Merge the two ascending rank lists (disjoint) and take `limit`.
        var result = new List<DirectoryUserRecord>(Math.Min(limit, (nameEnd - nameStart) + upnRanks.Length));
        int a = nameStart;
        int b = 0;
        while (result.Count < limit && (a < nameEnd || b < upnRanks.Length))
        {
            int next = b >= upnRanks.Length || (a < nameEnd && a < upnRanks[b]) ? a++ : upnRanks[b++];
            result.Add(_byName[next].User);
        }

        return result;
    }

    /// <summary>
    /// The protocol's order: folded display name (ordinal), then the canonical (lower-case D) id string. That string
    /// spells the RFC 4122 byte order in hex digits whose ordinal order is their value, so comparing the two big-endian
    /// halves is comparing the strings, without formatting them.
    /// </summary>
    private static int CompareEntries(Entry x, Entry y)
    {
        int byName = string.CompareOrdinal(x.FoldedName, y.FoldedName);
        if (byName != 0)
        {
            return byName;
        }

        int high = x.IdHigh.CompareTo(y.IdHigh);
        return high != 0 ? high : x.IdLow.CompareTo(y.IdLow);
    }

    /// <summary>First index whose key is ordinally at or after <paramref name="prefix"/>.</summary>
    private static int LowerBound<T>(T[] items, string prefix, Func<T, string> key)
    {
        int low = 0;
        int high = items.Length;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (string.CompareOrdinal(key(items[mid]), prefix) < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    /// <summary>
    /// From <paramref name="start"/> (a lower bound of <paramref name="prefix"/>), the first index whose key does not
    /// start with it: the keys starting with a prefix are contiguous in ordinal order.
    /// </summary>
    private static int PrefixEnd<T>(T[] items, int start, string prefix, Func<T, string> key)
    {
        int low = start;
        int high = items.Length;
        while (low < high)
        {
            int mid = low + ((high - low) / 2);
            if (key(items[mid]).StartsWith(prefix, StringComparison.Ordinal))
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private readonly record struct Entry(DirectoryUserRecord User, string FoldedName, ulong IdHigh, ulong IdLow);

    private readonly record struct UpnEntry(string FoldedUpn, int Rank);
}
