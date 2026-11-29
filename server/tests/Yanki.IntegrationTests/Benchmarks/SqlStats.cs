using System.Globalization;
using System.Text;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// Database-scoped counters, so other work on the shared instance does not leak into a number:
/// per-index operational stats and per-file I/O of this database only.
/// </summary>
internal sealed class SqlStats
{
    private const string IndexSql = """
        SELECT OBJECT_NAME(s.object_id) + '.' + ISNULL(i.name, 'heap'),
               s.leaf_insert_count, s.leaf_update_count, s.leaf_allocation_count, s.nonleaf_allocation_count,
               s.page_io_latch_wait_count, s.page_io_latch_wait_in_ms,
               s.page_latch_wait_count, s.page_latch_wait_in_ms,
               s.row_lock_wait_count, s.row_lock_wait_in_ms
        FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) AS s
        JOIN sys.indexes AS i ON i.object_id = s.object_id AND i.index_id = s.index_id
        WHERE OBJECTPROPERTY(s.object_id, 'IsUserTable') = 1;
        """;

    private const string FileSql = """
        SELECT file_id, num_of_reads, num_of_bytes_read, io_stall_read_ms, num_of_writes, num_of_bytes_written, io_stall_write_ms
        FROM sys.dm_io_virtual_file_stats(DB_ID(), NULL);
        """;

    private readonly Dictionary<string, long[]> _index;
    private readonly Dictionary<long, long[]> _files;

    private SqlStats(Dictionary<string, long[]> index, Dictionary<long, long[]> files)
    {
        _index = index;
        _files = files;
    }

    public static async Task<SqlStats> TakeAsync(SpikeDatabase db, CancellationToken ct)
    {
        var index = new Dictionary<string, long[]>(StringComparer.Ordinal);
        foreach (var row in await db.RowsAsync(IndexSql, ct))
        {
            var values = row.Skip(1).Select(v => Convert.ToInt64(v, CultureInfo.InvariantCulture)).ToArray();
            var key = (string)row[0];
            index[key] = index.TryGetValue(key, out var existing) ? existing.Zip(values, (a, b) => a + b).ToArray() : values;
        }

        var files = new Dictionary<long, long[]>();
        foreach (var row in await db.RowsAsync(FileSql, ct))
        {
            files[Convert.ToInt64(row[0], CultureInfo.InvariantCulture)] =
                row.Skip(1).Select(v => Convert.ToInt64(v, CultureInfo.InvariantCulture)).ToArray();
        }

        return new SqlStats(index, files);
    }

    /// <summary>Data-file physical reads between two snapshots.</summary>
    public static long DataReads(SqlStats before, SqlStats after) =>
        after._files.Where(f => f.Key != 2).Sum(f => f.Value[0] - (before._files.TryGetValue(f.Key, out var b) ? b[0] : 0));

    /// <summary>Log writes and average log write stall between two snapshots.</summary>
    public static (long Writes, double AvgStallMs) LogWrites(SqlStats before, SqlStats after)
    {
        var a = after._files[2];
        var b = before._files[2];
        var writes = a[3] - b[3];
        return (writes, writes == 0 ? 0 : (a[5] - b[5]) / (double)writes);
    }

    /// <summary>Per-index deltas, one line per index that changed, normalised per operation where useful.</summary>
    public static string Delta(SqlStats before, SqlStats after, long operations)
    {
        var text = new StringBuilder();
        foreach (var (name, a) in after._index.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var b = before._index.TryGetValue(name, out var found) ? found : new long[a.Length];
            var d = a.Zip(b, (x, y) => x - y).ToArray();
            if (d.All(v => v == 0))
            {
                continue;
            }

            text.Append(CultureInfo.InvariantCulture, $"    {name}: ins={d[0]} upd={d[1]} leafAlloc={d[2]} ({1000.0 * d[2] / Math.Max(1, operations):F1}/1k ops) ")
                .Append(CultureInfo.InvariantCulture, $"ioLatch={d[4]} ({(double)d[4] / Math.Max(1, operations):F3}/op, {d[5]} ms) ")
                .Append(CultureInfo.InvariantCulture, $"pageLatch={d[6]} ({d[7]} ms) rowLock={d[8]} ({d[9]} ms)")
                .AppendLine();
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>Space per index: rows, used pages (in-row, LOB, row-overflow) and bytes per row.</summary>
    public static async Task<List<string>> SizesAsync(SpikeDatabase db, CancellationToken ct)
    {
        var rows = await db.RowsAsync(
            """
            SELECT OBJECT_NAME(p.object_id) + '.' + ISNULL(i.name, 'heap'), SUM(p.row_count),
                   SUM(p.in_row_used_page_count), SUM(p.lob_used_page_count), SUM(p.row_overflow_used_page_count),
                   SUM(p.used_page_count), SUM(p.reserved_page_count)
            FROM sys.dm_db_partition_stats AS p
            JOIN sys.indexes AS i ON i.object_id = p.object_id AND i.index_id = p.index_id
            WHERE OBJECTPROPERTY(p.object_id, 'IsUserTable') = 1
            GROUP BY p.object_id, i.name, i.index_id
            ORDER BY OBJECT_NAME(p.object_id), i.index_id;
            """,
            ct);
        return rows.Select(r =>
        {
            var count = Convert.ToInt64(r[1], CultureInfo.InvariantCulture);
            var used = Convert.ToInt64(r[5], CultureInfo.InvariantCulture);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"    {r[0]}: rows={count} usedMB={used * 8 / 1024.0:F1} inRowPages={r[2]} lobPages={r[3]} overflowPages={r[4]} bytes/row={used * 8192.0 / Math.Max(1, count):F1}");
        }).ToList();
    }

    /// <summary>Leaf-level fullness and depth of one index (SAMPLED mode).</summary>
    public static async Task<string> DensityAsync(SpikeDatabase db, string table, string index, CancellationToken ct)
    {
        var rows = await db.RowsAsync(
            """
            SELECT s.index_depth, s.page_count, s.avg_page_space_used_in_percent, s.avg_record_size_in_bytes,
                   s.avg_fragmentation_in_percent
            FROM sys.dm_db_index_physical_stats(DB_ID(), OBJECT_ID(@table), (SELECT index_id FROM sys.indexes
                 WHERE object_id = OBJECT_ID(@table) AND name = @index), NULL, 'SAMPLED') AS s
            WHERE s.index_level = 0 AND s.alloc_unit_type_desc = 'IN_ROW_DATA';
            """,
            ct,
            new Microsoft.Data.SqlClient.SqlParameter("@table", "dbo." + table),
            new Microsoft.Data.SqlClient.SqlParameter("@index", index));
        var r = rows[0];
        return string.Create(
            CultureInfo.InvariantCulture,
            $"    {table}.{index}: depth={r[0]} leafPages={r[1]} fullness={Convert.ToDouble(r[2], CultureInfo.InvariantCulture):F1}% avgRecord={Convert.ToDouble(r[3], CultureInfo.InvariantCulture):F1}B fragmentation={Convert.ToDouble(r[4], CultureInfo.InvariantCulture):F1}%");
    }
}
