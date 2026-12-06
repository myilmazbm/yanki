using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Search;
using Yanki.Data;
using Yanki.Data.Search;
using Yanki.Data.SearchScopes;
using Yanki.Search;
using Yanki.Search.Hosting;

namespace Yanki.Seed;

/// <summary>
/// <c>yanki-seed search-bench</c> (m4-search-files): the index's answer time for a query mix, in process, on the
/// product's own index of an <c>--index-only</c> seed. Every request goes through the product's
/// <see cref="ISearchIndexHandle.SearchAsync"/> with the scopes the product's <see cref="SqlSearchScopeReader"/> reads for
/// the user (read once per user, before the timing: the api node's read is not what changes); one request at a time,
/// so the numbers are the index's own work. A diagnostic before/after tool, not the recorded measurement.
/// </summary>
/// <remarks>
/// The mix file is <c>yanki-searchbench product-mix</c>'s (name, kind, q, filter none/in/from/recent, pages, weight),
/// with one more optional field, <c>"has": "file"</c>. <c>in</c> is the user's busiest visible conversation, <c>from</c>
/// another member of it, <c>recent</c> the last 30 days of the corpus (it ends an hour before the seed's anchor). Every
/// entry runs for every sampled user in every round; a later page is timed from its own request.
/// </remarks>
internal static class SearchQueryBench
{
    public static async Task<int> RunAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? directory = arguments.String("--index-dir");
        string? mixPath = arguments.String("--mix");
        string? reportPath = arguments.String("--report");
        int userCount = arguments.Int("--users", 200);
        int rounds = arguments.Int("--rounds", 3);
        int limit = arguments.Int("--limit", 20);
        arguments.String("--connection");
        List<string> unused = [.. arguments.Unused()];
        if (unused.Count > 0 || directory is null || mixPath is null || userCount < 1 || rounds < 1)
        {
            await error.WriteLineAsync(unused.Count > 0
                ? $"Unknown option(s) for 'search-bench': {string.Join(", ", unused)}."
                : "--index-dir <dir> and --mix <file> are required.");
            return 2;
        }

        SeedState state = await database.RequireMarkedAsync(cancellationToken);
        if (state.Parameters is null || state.Anchor is not { } anchor)
        {
            await error.WriteLineAsync("The seed is not complete; run 'run' first.");
            return 2;
        }

        SeedParameters parameters = SeedParameters.FromJson(state.Parameters);
        SeedPlan plan = SeedPlan.Build(parameters);
        var ids = new SeedIds(state.MarkerId);
        var conversationIndex = new Dictionary<Guid, int>(plan.ConversationCount);
        for (int c = 0; c < plan.ConversationCount; c++)
        {
            conversationIndex[ids.Conversation(c)] = c;
        }

        List<MixEntry> mix = MixEntry.Read(await File.ReadAllTextAsync(mixPath, cancellationToken));
        var connections = new SqlConnectionSource(Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString }));
        var scopeReader = new SqlSearchScopeReader(connections);

        // Users: evenly spaced ordinals, the ones whose scopes fit (the heavy and over-limit tails are not sampled).
        var users = new List<BenchUser>();
        int population = parameters.Users;
        for (int i = 0; i < userCount; i++)
        {
            long ordinal = (long)i * population / userCount;
            Guid id = ids.User(ordinal);
            SearchScopeRead read = await scopeReader.ReadScopesAsync(id, null, SearchOptions.MaxScopes, cancellationToken);
            if (read.TooMany || read.Scopes.Count == 0)
            {
                continue;
            }

            SearchScope busiest = read.Scopes.MaxBy(s => s.LastSeq - s.VisibleFromSeq)!;
            Guid? other = null;
            if (conversationIndex.TryGetValue(busiest.ConversationId, out int c))
            {
                foreach (int member in plan.MembersOf(c))
                {
                    if (member != ordinal)
                    {
                        other = ids.User(member);
                        break;
                    }
                }
            }

            users.Add(new BenchUser(id, read.Scopes, busiest, other));
        }

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IMeterFactory, BenchMeterFactory>();
        services.AddSingleton(Options.Create(new SearchOptions { IndexDirectory = directory }));
        services.AddYankiSearchIndex(new ConfigurationBuilder().Build());
        await using ServiceProvider provider = services.BuildServiceProvider();
        ISearchIndexEngine engine = provider.GetRequiredService<ISearchIndexEngine>();
        var root = new SearchIndexRoot(directory);
        string generation = root.ReadCurrent() ?? throw new InvalidOperationException("The index directory has no current generation.");
        long? bytes = root.MeasureBytes(generation);
        await using ISearchIndexHandle handle = await engine.OpenAsync(root.GenerationPath(generation), cancellationToken);
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"search-bench: {handle.DocumentCount:N0} documents, {bytes / (double)(1L << 30):F2} GiB, {users.Count} users, {mix.Count} entries, {rounds} rounds (the first is a warm-up)"));

        DateTime recent = anchor - TimeSpan.FromHours(1) - TimeSpan.FromDays(30);
        var timings = mix.ToDictionary(e => e.Name, _ => new List<double>());
        var hits = mix.ToDictionary(e => e.Name, _ => 0L);
        for (int round = 0; round < rounds; round++)
        {
            foreach (MixEntry entry in mix)
            {
                foreach (BenchUser user in users)
                {
                    SearchIndexQuery query = entry.Query(user, limit, recent);
                    ReadOnlyMemory<byte> cursor = ReadOnlyMemory<byte>.Empty;
                    for (int page = 1; page <= entry.Pages; page++)
                    {
                        long started = Stopwatch.GetTimestamp();
                        SearchIndexPage result = await handle.SearchAsync(query with { Cursor = cursor }, cancellationToken);
                        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        if (result.Status != SearchIndexStatus.Ok)
                        {
                            throw new InvalidOperationException($"{entry.Name}: {result.Status}");
                        }

                        // The page a request asked for is what is timed: the first page, or the entry's last page.
                        if (round > 0 && page == entry.Pages)
                        {
                            timings[entry.Name].Add(ms);
                            hits[entry.Name] += result.Hits.Count;
                        }

                        if (result.NextCursor.IsEmpty)
                        {
                            break;
                        }

                        cursor = result.NextCursor;
                    }
                }
            }
        }

        var rows = new List<BenchRow>();
        foreach (MixEntry entry in mix)
        {
            List<double> list = timings[entry.Name];
            list.Sort();
            rows.Add(new BenchRow(entry.Name, entry.Kind, list.Count, Quantile(list, 0.5), Quantile(list, 0.99), list.Count == 0 ? 0 : list[^1], list.Count == 0 ? 0 : hits[entry.Name] / (double)list.Count));
        }

        List<double> all = [.. timings.Values.SelectMany(v => v)];
        all.Sort();
        var report = new BenchReport(generation, handle.DocumentCount, bytes, users.Count, rounds, limit, Quantile(all, 0.5), Quantile(all, 0.99), rows);
        string json = JsonSerializer.Serialize(report, SearchMeasurementJson.Default.BenchReport);
        if (reportPath is not null)
        {
            await File.WriteAllTextAsync(reportPath, json, cancellationToken);
        }

        var table = new StringBuilder();
        table.AppendLine(CultureInfo.InvariantCulture, $"{"entry",-12} {"kind",-12} {"n",6} {"p50 ms",9} {"p99 ms",9} {"max ms",9} {"hits",6}");
        foreach (BenchRow row in rows)
        {
            table.AppendLine(CultureInfo.InvariantCulture, $"{row.Name,-12} {row.Kind,-12} {row.Count,6} {row.P50Ms,9:F2} {row.P99Ms,9:F2} {row.MaxMs,9:F2} {row.MeanHits,6:F1}");
        }

        table.AppendLine(CultureInfo.InvariantCulture, $"{"all",-12} {string.Empty,-12} {all.Count,6} {report.P50Ms,9:F2} {report.P99Ms,9:F2}");
        await output.WriteAsync(table.ToString());
        return 0;
    }

    private static double Quantile(List<double> sorted, double q) =>
        sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];

    internal sealed record BenchUser(Guid Id, IReadOnlyList<SearchScope> Scopes, SearchScope Busiest, Guid? Other);

    internal sealed record MixEntry(string Name, string Kind, string Q, string Filter, int Pages, bool HasFile)
    {
        public static List<MixEntry> Read(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            var list = new List<MixEntry>();
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                list.Add(new MixEntry(
                    item.GetProperty("name").GetString()!,
                    item.GetProperty("kind").GetString()!,
                    item.GetProperty("q").GetString()!,
                    item.TryGetProperty("filter", out JsonElement filter) ? filter.GetString()! : "none",
                    item.TryGetProperty("pages", out JsonElement pages) ? pages.GetInt32() : 1,
                    item.TryGetProperty("has", out JsonElement has) && has.GetString() == "file"));
            }

            return list;
        }

        public SearchIndexQuery Query(BenchUser user, int limit, DateTime recent)
        {
            IReadOnlyList<SearchScope> scopes = Filter == "in" ? [user.Busiest] : user.Scopes;
            IReadOnlyList<Guid> senders = Filter == "from" && user.Other is { } other ? [other] : [];
            DateTime? after = Filter == "recent" ? recent : null;
            return HasFile
                ? new SearchIndexQuery(Q, scopes, senders, after, null, limit, ReadOnlyMemory<byte>.Empty, HasFile: true)
                : new SearchIndexQuery(Q, scopes, senders, after, null, limit, ReadOnlyMemory<byte>.Empty);
        }
    }

    private sealed class BenchMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            lock (_meters)
            {
                _meters.Add(meter);
            }

            return meter;
        }

        public void Dispose()
        {
            foreach (Meter meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}

/// <summary>
/// <c>yanki-seed feed-bench</c> (m4-search-files): the search feed's rebuild read (<see cref="SqlSearchFeedReader"/>,
/// the product's statement) over the messages of a seed that wrote them, page by page in id order, each page's time
/// with the number of its file messages. <c>--prepare-files n</c> first turns the n oldest text messages into file
/// messages with one bound attachment each (once; the seed's own database only), so the pages at the start hold file
/// messages and the later ones none: a page with attachments against a page without, on one database.
/// </summary>
internal static class FeedReadBench
{
    public static async Task<int> RunAsync(SeedDatabase database, SeedArguments arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        int prepare = arguments.Int("--prepare-files", 0);
        int pages = arguments.Int("--pages", 40);
        int limit = arguments.Int("--limit", new SearchOptions().FeedBatchSize);
        int rounds = arguments.Int("--rounds", 5);
        string? reportPath = arguments.String("--report");
        arguments.String("--connection");
        List<string> unused = [.. arguments.Unused()];
        if (unused.Count > 0 || pages < 1 || limit < 1 || rounds < 2)
        {
            await error.WriteLineAsync($"Unknown or bad option(s) for 'feed-bench': {string.Join(", ", unused)}.");
            return 2;
        }

        SeedState state = await database.RequireMarkedAsync(cancellationToken);
        if (state.Parameters is null || SeedParameters.FromJson(state.Parameters).IndexOnly)
        {
            await error.WriteLineAsync("'feed-bench' reads the messages of a seed that wrote them (not --index-only).");
            return 2;
        }

        if (prepare > 0)
        {
            await PrepareAsync(database, prepare, output, cancellationToken);
        }

        var reader = new SqlSearchFeedReader(new SqlConnectionSource(Options.Create(new DatabaseOptions { ConnectionString = database.ConnectionString })));
        var times = new List<double>[pages];
        var files = new int[pages];
        for (int p = 0; p < pages; p++)
        {
            times[p] = [];
        }

        for (int round = 0; round < rounds; round++)
        {
            Guid? after = null;
            for (int p = 0; p < pages; p++)
            {
                long started = Stopwatch.GetTimestamp();
                SearchFeedPage page = await reader.ReadForRebuildAsync(after, limit, cancellationToken);
                double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (round > 0)
                {
                    times[p].Add(ms);
                }

                files[p] = page.Documents.Count(d => d.Attachments is { Count: > 0 });
                after = page.LastMessageId;
                if (after is null)
                {
                    break;
                }
            }
        }

        var rows = new List<FeedRow>();
        for (int p = 0; p < pages; p++)
        {
            if (times[p].Count == 0)
            {
                continue;
            }

            times[p].Sort();
            rows.Add(new FeedRow(p, files[p], times[p][times[p].Count / 2], times[p][0], times[p][^1]));
        }

        string json = JsonSerializer.Serialize(new FeedReport(limit, rounds - 1, rows), SearchMeasurementJson.Default.FeedReport);
        if (reportPath is not null)
        {
            await File.WriteAllTextAsync(reportPath, json, cancellationToken);
        }

        foreach (IGrouping<bool, FeedRow> group in rows.GroupBy(r => r.FileMessages > 0))
        {
            List<double> medians = [.. group.Select(r => r.MedianMs).Order()];
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{(group.Key ? "pages with files" : "pages without files"),-20} {medians.Count,3} pages of {limit}: page median {medians[medians.Count / 2]:F2} ms (pages' medians {medians[0]:F2}-{medians[^1]:F2} ms), file messages per page {group.Average(r => r.FileMessages):F0}"));
        }

        return 0;
    }

    private static async Task PrepareAsync(SeedDatabase database, int count, TextWriter output, CancellationToken cancellationToken)
    {
        const string Sql = """
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            BEGIN TRAN;
            SELECT TOP (@n) m.id, m.conversation_id, m.seq, m.sender_id, m.created_at
            INTO #f
            FROM dbo.messages AS m WITH (FORCESEEK (IX_messages_id (id)))
            WHERE m.kind = 0 AND m.deleted_at IS NULL
            ORDER BY m.id;
            INSERT INTO dbo.attachments
                (id, kind, thumbnail_of, conversation_id, uploader_id, message_id, position, object_key, stored_at,
                 file_name, media_type, size_bytes, sha256, scan_status, has_preview, created_at)
            SELECT CAST(NEWID() AS binary(16)), 0, NULL, f.conversation_id, f.sender_id, f.id, 0,
                   'bench/' + CONVERT(varchar(36), NEWID()), f.created_at,
                   N'Rapor_' + CONVERT(nvarchar(20), f.seq) + N'.final.xlsx', 'application/pdf', 1234, NULL, 1, 0, f.created_at
            FROM #f AS f;
            UPDATE m SET kind = 2
            FROM dbo.messages AS m JOIN #f AS f ON m.conversation_id = f.conversation_id AND m.seq = f.seq;
            SELECT COUNT(*) FROM #f;
            COMMIT;
            """;
        await using SqlConnection connection = await database.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(Sql, connection) { CommandTimeout = 600 };
        command.Parameters.Add("@n", SqlDbType.Int).Value = count;
        object? done = await command.ExecuteScalarAsync(cancellationToken);
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"feed-bench: {done} text messages became file messages with one attachment each"));
    }
}

internal sealed record BenchRow(string Name, string Kind, int Count, double P50Ms, double P99Ms, double MaxMs, double MeanHits);

internal sealed record BenchReport(string Generation, long Documents, long? Bytes, int Users, int Rounds, int Limit, double P50Ms, double P99Ms, IReadOnlyList<BenchRow> Entries);

internal sealed record FeedRow(int Page, int FileMessages, double MedianMs, double MinMs, double MaxMs);

internal sealed record FeedReport(int Limit, int Rounds, IReadOnlyList<FeedRow> Pages);

[System.Text.Json.Serialization.JsonSerializable(typeof(BenchReport))]
[System.Text.Json.Serialization.JsonSerializable(typeof(FeedReport))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SearchMeasurementJson : System.Text.Json.Serialization.JsonSerializerContext;
