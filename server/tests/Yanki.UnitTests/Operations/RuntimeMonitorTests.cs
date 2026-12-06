using System.Text.Json;
using Yanki.Core.Diagnostics;

namespace Yanki.UnitTests.Operations;

/// <summary>
/// The monitor's collection log (m3-gc): each suspension for a collection becomes one row that says what the collection
/// was and where its pause went, from the runtime's own events.
/// </summary>
/// <remarks>
/// Not run in parallel with other tests (m4-files-integration D): the log records every collection of the process, and a
/// blocking generation-2 collection another test caused at the same moment (not compacting) was once taken for this
/// class's forced compacting one ("a forced compacting collection compacted", three whole-suite runs). Alone, the only
/// blocking generation-2 collections are the ones the tests force.
/// </remarks>
[Collection(Name)]
public sealed class RuntimeMonitorTests
{
    /// <summary>The non-parallel collection of these tests.</summary>
    public const string Name = "RuntimeMonitor (alone)";

    [Fact]
    public async Task A_collection_becomes_a_row_with_its_generation_its_pause_and_its_parts()
    {
        using var monitor = new RuntimeMonitor(new RuntimeMonitorOptions { CollectionLogMax = RuntimeMonitorOptions.DumpCollectionLogMax });
        var keep = new List<byte[]>();
        long first = GC.CollectionCount(0);
        for (int i = 0; i < 3; i++)
        {
            keep.AddRange(Enumerable.Range(0, 1_000).Select(static _ => new byte[1_000]));
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        }

        // The runtime's events reach the listener a little after the fact.
        JsonElement[] rows = [];
        for (int attempt = 0; attempt < 100 && rows.Length == 0; attempt++)
        {
            await Task.Delay(50);
            rows = [.. Log(monitor).EnumerateArray().Where(r => r[0].GetInt64() >= first && r[4].GetString() == "Induced" && r[5].GetString() == "blocking")];
        }

        Assert.NotEmpty(rows);
        Assert.True(keep.Count > 0);
        foreach (JsonElement row in rows)
        {
            Assert.InRange(row[3].GetInt32(), 0, 2);
            double pause = row[8].GetDouble();
            Assert.True(pause > 0);
            // The parts the events give lie inside the pause.
            Assert.InRange(row[9].GetDouble(), 0, pause);
            Assert.InRange(row[10].GetDouble(), 0, pause);
            Assert.Equal(10, row[13].GetArrayLength());
            Assert.Equal(5, row[17].GetArrayLength());
            Assert.True(row[17][0].GetDouble() >= 0, "generation 0's size after the collection");
        }
    }

    [Fact]
    public async Task A_row_says_how_short_of_memory_the_collector_found_the_machine()
    {
        // m3-memory: the memory load and the high-memory threshold of the collection itself, and its condemn conditions.
        using var monitor = new RuntimeMonitor(new RuntimeMonitorOptions { CollectionLogMax = RuntimeMonitorOptions.DumpCollectionLogMax });
        // The load and the threshold come from GC.GetGCMemoryInfo while it still describes this collection; the events
        // arrive late, and in a parallel test run another test's collection can replace it first (the row then says -1,
        // as documented). So up to five forced collections: one of them must carry both.
        JsonElement row = default;
        long seen = -1;
        for (int round = 0; round < 5 && (row.ValueKind == JsonValueKind.Undefined || row[24].GetDouble() < 0); round++)
        {
            long first = GC.CollectionCount(2);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            row = default;
            for (int attempt = 0; attempt < 100 && row.ValueKind == JsonValueKind.Undefined; attempt++)
            {
                await Task.Delay(50);
                row = Log(monitor).EnumerateArray().FirstOrDefault(r => r[0].GetInt64() >= first && r[0].GetInt64() > seen && r[3].GetInt32() == 2 && r[5].GetString() == "blocking");
            }

            Assert.NotEqual(JsonValueKind.Undefined, row.ValueKind);
            seen = row[0].GetInt64();
        }

        double total = Gc(monitor).GetProperty("collectionLog").GetProperty("totalAvailableMemoryMb").GetDouble();
        Assert.True(row[20].GetBoolean(), "a forced compacting collection compacted");
        Assert.InRange(row[24].GetDouble(), 1, total);
        Assert.InRange(row[25].GetDouble(), 1, total);
        Assert.True(row[26].GetInt64() >= 0, "the per-heap history gave the condemn conditions");
    }

    [Fact]
    public void Without_the_option_the_report_has_no_collection_log()
    {
        // The load generator's monitor: its report must stay as it was.
        using var monitor = new RuntimeMonitor();
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        Assert.False(Gc(monitor).TryGetProperty("collectionLog", out _));
    }

    private static JsonElement Log(RuntimeMonitor monitor) => Gc(monitor).GetProperty("collectionLog").GetProperty("rows");

    private static JsonElement Gc(RuntimeMonitor monitor)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            monitor.WriteTo(json);
            json.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.GetProperty("gc").Clone();
    }
}

/// <summary>Runs <see cref="RuntimeMonitorTests"/> after every parallel collection, alone.</summary>
[CollectionDefinition(RuntimeMonitorTests.Name, DisableParallelization = true)]
public sealed class RuntimeMonitorAlone;
