using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Yanki.Tools.Shared;

namespace Yanki.WsLoad;

/// <summary>
/// <c>yanki-wsload search</c> (docs/m3-plan.md section 6, m3-measure): open-loop <c>GET /api/v1/search</c> at a fixed
/// rate, the latency measured client-side from the request's scheduled moment to the last byte of the response, and a
/// probe that measures how long a new, edited or deleted message takes to show in (or leave) the results. Runs beside the
/// item-3 load (its own process), so the index applies the live feed while it queries.
/// </summary>
/// <remarks>
/// <para><b>Users</b> come from a tab-separated file written from SQL before the run (ordinal, user id, memberships, one of
/// the user's conversations, one member of it other than the user). A share of the queries goes to the heavy users
/// (10,000-20,000 memberships), the rest to the regular users uniformly; the over-limit user (more than 20,000) is asked
/// once every 30 s and must get 422.</para>
/// <para><b>Queries</b> come from a mix file written before the run: name, kind, text, filter (none, in, from, recent),
/// pages (later pages follow <c>nextCursor</c>), weight. Every request is timed; a later page from its own start.</para>
/// <para><b>Probe</b>: one user sends a message carrying a fresh random token to a probe conversation, polls
/// <c>q=token&amp;in=conversation</c> (rotating over the probe users, each within its search budget) until the message is
/// a result (kind new), edits it to a second token and polls until the first token no longer finds it (edit-old) and the
/// second does (edit-new), deletes it and polls until the second token no longer finds it (delete). Each lag runs from the
/// Ack's arrival (the commit is before it) to the poll response that showed the change; its resolution is the poll
/// interval.</para>
/// </remarks>
internal static class SearchTraffic
{
    public const string Usage = """
        yanki-wsload search - search queries and visibility probe (docs/m3-plan.md section 6; not a product)

          --url <http base of an api node> --ws <ws url of the same node> --users <tsv> --mix <json> --out <report.json>
          [--rate 20] [--warmup 1m] [--duration 10m] [--heavy-share 0.1] [--limit 20] [--connections 64]
          [--probe-users <ordinal,ordinal,...>] [--probe-conversation <id>] [--probe-poll-ms 125] [--probe-timeout 30s]
          [--raw <tsv>] [--run-id <id>]
        """;

    public static async Task<int> RunAsync(string[] args, byte[] secret, TextWriter output, CancellationToken cancellationToken)
    {
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            named[args[i]] = args[i + 1];
        }

        string? Get(string name) => named.TryGetValue(name, out string? value) ? value : null;
        double Num(string name, double fallback) => Get(name) is { } text ? double.Parse(text, CultureInfo.InvariantCulture) : fallback;
        TimeSpan Dur(string name, TimeSpan fallback) => Get(name) is { } text ? ParseDuration(text) : fallback;

        if (Get("--url") is not { } url || Get("--users") is not { } usersPath || Get("--mix") is not { } mixPath || Get("--out") is not { } outPath)
        {
            await output.WriteLineAsync(Usage);
            return 2;
        }

        var options = new Options(
            new Uri(url.EndsWith('/') ? url : url + "/"),
            Get("--ws") is { } ws ? new Uri(ws) : null,
            Num("--rate", 20),
            Dur("--warmup", TimeSpan.FromMinutes(1)),
            Dur("--duration", TimeSpan.FromMinutes(10)),
            Num("--heavy-share", 0.1),
            (int)Num("--limit", 20),
            Get("--probe-users") is { } probe ? [.. probe.Split(',').Select(p => long.Parse(p, CultureInfo.InvariantCulture))] : [],
            Get("--probe-conversation") is { } pc ? Guid.Parse(pc) : null,
            TimeSpan.FromMilliseconds(Num("--probe-poll-ms", 125)),
            Dur("--probe-timeout", TimeSpan.FromSeconds(30)),
            Get("--run-id") ?? DateTime.UtcNow.ToString("HHmmss", CultureInfo.InvariantCulture));

        List<SearchUser> users = ReadUsers(usersPath);
        List<MixEntry> mix = ReadMix(mixPath);
        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = (int)Num("--connections", 64),
            PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            AutomaticDecompression = DecompressionMethods.None,
        };
        using var http = new HttpClient(handler) { BaseAddress = options.Url, Timeout = TimeSpan.FromSeconds(30) };
        var run = new SearchRun(options, users, mix, secret, http);
        SearchRunReport report = await run.ExecuteAsync(output, cancellationToken);
        await File.WriteAllTextAsync(outPath, report.ToJson(), cancellationToken);
        if (Get("--raw") is { } rawPath)
        {
            await File.WriteAllLinesAsync(rawPath, run.RawLines(), cancellationToken);
        }

        await output.WriteLineAsync(report.Summary());
        return 0;
    }

    private static TimeSpan ParseDuration(string text) =>
        text.EndsWith("ms", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(double.Parse(text[..^2], CultureInfo.InvariantCulture))
        : text.EndsWith('s') ? TimeSpan.FromSeconds(double.Parse(text[..^1], CultureInfo.InvariantCulture))
        : text.EndsWith('m') ? TimeSpan.FromMinutes(double.Parse(text[..^1], CultureInfo.InvariantCulture))
        : text.EndsWith('h') ? TimeSpan.FromHours(double.Parse(text[..^1], CultureInfo.InvariantCulture))
        : TimeSpan.FromSeconds(double.Parse(text, CultureInfo.InvariantCulture));

    private static List<SearchUser> ReadUsers(string path)
    {
        var users = new List<SearchUser>();
        foreach (string line in File.ReadLines(path))
        {
            string[] cells = line.Split('\t');
            if (cells.Length < 5 || !long.TryParse(cells[0].Trim(), CultureInfo.InvariantCulture, out long ordinal))
            {
                continue;
            }

            users.Add(new SearchUser(
                ordinal,
                Guid.Parse(cells[1].Trim()),
                int.Parse(cells[2].Trim(), CultureInfo.InvariantCulture),
                Guid.TryParse(cells[3].Trim(), out Guid conversation) ? conversation : null,
                Guid.TryParse(cells[4].Trim(), out Guid other) ? other : null));
        }

        return users;
    }

    private static List<MixEntry> ReadMix(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        var mix = new List<MixEntry>();
        foreach (JsonElement entry in document.RootElement.EnumerateArray())
        {
            mix.Add(new MixEntry(
                entry.GetProperty("name").GetString()!,
                entry.GetProperty("kind").GetString()!,
                entry.GetProperty("q").GetString()!,
                entry.TryGetProperty("filter", out JsonElement filter) ? filter.GetString()! : "none",
                entry.TryGetProperty("pages", out JsonElement pages) ? pages.GetInt32() : 1,
                entry.TryGetProperty("weight", out JsonElement weight) ? weight.GetDouble() : 1));
        }

        return mix;
    }
}

internal sealed record Options(
    Uri Url,
    Uri? Ws,
    double Rate,
    TimeSpan Warmup,
    TimeSpan Duration,
    double HeavyShare,
    int Limit,
    long[] ProbeUsers,
    Guid? ProbeConversation,
    TimeSpan ProbePoll,
    TimeSpan ProbeTimeout,
    string RunId);

internal sealed record SearchUser(long Ordinal, Guid Id, int Memberships, Guid? Conversation, Guid? Other);

internal sealed record MixEntry(string Name, string Kind, string Q, string Filter, int Pages, double Weight);

/// <summary>One timed request.</summary>
internal readonly record struct SearchSample(double AtSeconds, string Query, int Page, long Ordinal, int Memberships, int Status, double Ms, int Results, bool Steady);

/// <summary>One probe lag.</summary>
internal readonly record struct ProbeSample(double AtSeconds, string Kind, double Ms, bool TimedOut, int Polls);

internal sealed class SearchRun(Options options, List<SearchUser> users, List<MixEntry> mix, byte[] secret, HttpClient http)
{
    public const int HeavyMin = 10_000;
    public const int ScopeLimit = 20_000;

    private readonly ConcurrentQueue<SearchSample> _samples = new();
    private readonly ConcurrentQueue<ProbeSample> _probes = new();
    private readonly ConcurrentDictionary<string, string> _tokens = new();
    private readonly long _start = Stopwatch.GetTimestamp();

    /// <summary>The UTC moment every <c>at_s</c> counts from (drills line their events up against it).</summary>
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    private long _lateFires;
    private long _overLimitAsked;
    private long _overLimitWrong;
    private double _schedLagMaxMs;
    private readonly List<double> _schedLag = [];

    private double Now => Stopwatch.GetElapsedTime(_start).TotalSeconds;

    private string Token(long ordinal) => _tokens.GetOrAdd(
        ordinal.ToString(CultureInfo.InvariantCulture),
        key => LoadSessionTokens.DeriveToken(secret, long.Parse(key, CultureInfo.InvariantCulture)));

    public async Task<SearchRunReport> ExecuteAsync(TextWriter output, CancellationToken cancellationToken)
    {
        SearchUser[] regular = [.. users.Where(u => u.Memberships < HeavyMin && !options.ProbeUsers.Contains(u.Ordinal))];
        SearchUser[] heavy = [.. users.Where(u => u.Memberships is >= HeavyMin and <= ScopeLimit)];
        SearchUser? over = users.FirstOrDefault(u => u.Memberships > ScopeLimit);
        double totalWeight = mix.Sum(m => m.Weight);
        TimeSpan total = options.Warmup + options.Duration;
        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"search run {options.RunId}: {options.Rate}/s, warm-up {options.Warmup.TotalSeconds:F0} s, steady {options.Duration.TotalSeconds:F0} s; {regular.Length} regular, {heavy.Length} heavy users; {mix.Count} queries; probe {(options.ProbeConversation is null ? "off" : "on")}"));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task probe = options.ProbeConversation is { } conversation && options.Ws is { } ws && options.ProbeUsers.Length > 0
            ? Task.Run(() => ProbeLoopAsync(ws, conversation, stop.Token), CancellationToken.None)
            : Task.CompletedTask;

        var inflight = new ConcurrentDictionary<Task, byte>();
        var scheduler = new Thread(() =>
        {
            using var pacer = new Pacer();
            var rng = new Random(20261201);
            long interval = (long)(Stopwatch.Frequency / options.Rate);
            long first = Stopwatch.GetTimestamp();
            long end = first + (long)(total.TotalSeconds * Stopwatch.Frequency);
            long nextOver = first;
            for (long k = 0; ; k++)
            {
                long due = first + (k * interval);
                if (due >= end || stop.IsCancellationRequested)
                {
                    break;
                }

                pacer.WaitUntil(due);
                double lagMs = (Stopwatch.GetTimestamp() - due) * 1000.0 / Stopwatch.Frequency;
                lock (_schedLag)
                {
                    _schedLag.Add(lagMs);
                    _schedLagMaxMs = Math.Max(_schedLagMaxMs, lagMs);
                }

                if (lagMs > 5)
                {
                    Interlocked.Increment(ref _lateFires);
                }

                bool steady = due - first >= (long)(options.Warmup.TotalSeconds * Stopwatch.Frequency);
                SearchUser user = heavy.Length > 0 && rng.NextDouble() < options.HeavyShare
                    ? heavy[rng.Next(heavy.Length)]
                    : regular[rng.Next(regular.Length)];
                MixEntry entry = Pick(rng, totalWeight);
                Task task = QueryAsync(user, entry, due, steady, stop.Token);
                inflight[task] = 0;
                _ = task.ContinueWith(t => inflight.TryRemove(t, out _), TaskScheduler.Default);

                if (over is not null && due >= nextOver)
                {
                    nextOver = due + (30 * Stopwatch.Frequency);
                    Task check = OverLimitAsync(over, stop.Token);
                    inflight[check] = 0;
                    _ = check.ContinueWith(t => inflight.TryRemove(t, out _), TaskScheduler.Default);
                }
            }
        })
        { IsBackground = true, Priority = ThreadPriority.Highest, Name = "search-scheduler" };
        scheduler.Start();
        await Task.Run(scheduler.Join, CancellationToken.None);
        await Task.WhenAll(inflight.Keys);
        await stop.CancelAsync();
        await probe;
        return Report();
    }

    private MixEntry Pick(Random rng, double totalWeight)
    {
        double x = rng.NextDouble() * totalWeight;
        foreach (MixEntry entry in mix)
        {
            x -= entry.Weight;
            if (x < 0)
            {
                return entry;
            }
        }

        return mix[^1];
    }

    private string QueryString(SearchUser user, MixEntry entry, string? cursor)
    {
        var builder = new StringBuilder("api/v1/search?q=");
        builder.Append(Uri.EscapeDataString(entry.Q));
        builder.Append(CultureInfo.InvariantCulture, $"&limit={options.Limit}");
        switch (entry.Filter)
        {
            case "in" when user.Conversation is { } c:
                builder.Append(CultureInfo.InvariantCulture, $"&in={c:D}");
                break;
            case "from" when user.Other is { } o:
                builder.Append(CultureInfo.InvariantCulture, $"&from={o:D}");
                break;
            case "recent":
                // The last 30 days of the corpus's history (it ends an hour before the seed's anchor).
                builder.Append("&after=").Append(Uri.EscapeDataString(DateTime.UtcNow.AddDays(-30).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
                break;
        }

        if (cursor is not null)
        {
            builder.Append("&cursor=").Append(Uri.EscapeDataString(cursor));
        }

        return builder.ToString();
    }

    private async Task QueryAsync(SearchUser user, MixEntry entry, long due, bool steady, CancellationToken cancellationToken)
    {
        await Task.Yield();
        string? cursor = null;
        long started = due;
        for (int page = 1; page <= entry.Pages; page++)
        {
            (int status, int results, string? next) = await GetAsync(QueryString(user, entry, cursor), Token(user.Ordinal), cancellationToken);
            double ms = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            _samples.Enqueue(new SearchSample((due - _start) / (double)Stopwatch.Frequency, entry.Name, page, user.Ordinal, user.Memberships, status, ms, results, steady));
            if (status != 200 || next is null)
            {
                break;
            }

            cursor = next;
            started = Stopwatch.GetTimestamp();
        }
    }

    private async Task OverLimitAsync(SearchUser user, CancellationToken cancellationToken)
    {
        (int status, _, _) = await GetAsync("api/v1/search?q=bir&limit=20", Token(user.Ordinal), cancellationToken);
        Interlocked.Increment(ref _overLimitAsked);
        if (status != 422)
        {
            Interlocked.Increment(ref _overLimitWrong);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed request is counted as status 0.")]
    private async Task<(int Status, int Results, string? Next)> GetAsync(string relative, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, relative);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return ((int)response.StatusCode, 0, null);
            }

            (int results, string? next, _) = Parse(body, null);
            return (200, results, next);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (0, 0, null);
        }
    }

    /// <summary>Result count, next cursor, and whether <paramref name="message"/> is among the results.</summary>
    private static (int Results, string? Next, bool Found) Parse(byte[] body, Guid? message)
    {
        int results = 0;
        string? next = null;
        bool found = false;
        var reader = new Utf8JsonReader(body);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.CurrentDepth == 1 && reader.ValueTextEquals("nextCursor"))
            {
                reader.Read();
                next = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
            else if (reader.CurrentDepth == 3 && reader.ValueTextEquals("messageId"))
            {
                results++;
                reader.Read();
                if (message is { } id && reader.TokenType == JsonTokenType.String && Guid.TryParse(reader.GetString(), out Guid hit) && hit == id)
                {
                    found = true;
                }
            }
        }

        return (results, next, found);
    }

    // ---- Probe ----

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The probe reconnects after any failure and counts it.")]
    private async Task ProbeLoopAsync(Uri ws, Guid conversation, CancellationToken cancellationToken)
    {
        var rng = new Random(7);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var socket = await ProbeSocket.ConnectAsync(ws, Token(options.ProbeUsers[0]), cancellationToken);
                while (!cancellationToken.IsCancellationRequested)
                {
                    string first = Word(rng);
                    string second = Word(rng);
                    (Guid message, long acked) = await socket.SendAsync(conversation, $"probe {first} {options.RunId}", cancellationToken);
                    await PollAsync("new", conversation, first, message, expectFound: true, acked, cancellationToken);
                    long edited = await socket.EditAsync(conversation, message, $"probe {second} {options.RunId}", cancellationToken);
                    Task oldGone = PollAsync("edit-old", conversation, first, message, expectFound: false, edited, cancellationToken);
                    Task newSeen = PollAsync("edit-new", conversation, second, message, expectFound: true, edited, cancellationToken);
                    await Task.WhenAll(oldGone, newSeen);
                    long deleted = await socket.DeleteAsync(conversation, message, cancellationToken);
                    await PollAsync("delete", conversation, second, message, expectFound: false, deleted, cancellationToken);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _probes.Enqueue(new ProbeSample(Now, "error:" + ex.GetType().Name, 0, true, 0));
                await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            }
        }
    }

    private int _pollTurn;

    private async Task PollAsync(string kind, Guid conversation, string word, Guid message, bool expectFound, long since, CancellationToken cancellationToken)
    {
        long deadline = since + (long)(options.ProbeTimeout.TotalSeconds * Stopwatch.Frequency);
        long interval = (long)(options.ProbePoll.TotalSeconds * Stopwatch.Frequency);
        int polls = 0;
        for (long due = since; ; due += interval)
        {
            long wait = due - Stopwatch.GetTimestamp();
            if (wait > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency), cancellationToken);
            }

            if (Stopwatch.GetTimestamp() > deadline)
            {
                _probes.Enqueue(new ProbeSample(Now, kind, options.ProbeTimeout.TotalMilliseconds, true, polls));
                return;
            }

            long ordinal = options.ProbeUsers[Interlocked.Increment(ref _pollTurn) % options.ProbeUsers.Length];
            polls++;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/search?q={Uri.EscapeDataString(word)}&in={conversation:D}&limit=50");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(ordinal));
            using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
            byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            long answered = Stopwatch.GetTimestamp();
            if (response.StatusCode != HttpStatusCode.OK)
            {
                continue;
            }

            (_, _, bool found) = Parse(body, message);
            if (found == expectFound)
            {
                _probes.Enqueue(new ProbeSample(Now, kind, (answered - since) * 1000.0 / Stopwatch.Frequency, false, polls));
                return;
            }
        }
    }

    /// <summary>A random word of ten consonants and a final x: no Turkish suffix, far from any other probe word.</summary>
    private static string Word(Random rng)
    {
        const string letters = "bcdfghjklmnpqrstvwz";
        Span<char> word = stackalloc char[11];
        for (int i = 0; i < 10; i++)
        {
            word[i] = letters[rng.Next(letters.Length)];
        }

        word[10] = 'x';
        return new string(word);
    }

    // ---- Report ----

    public IEnumerable<string> RawLines()
    {
        yield return "at_s\tquery\tpage\tordinal\tmemberships\tstatus\tms\tresults\tsteady";
        foreach (SearchSample s in _samples.OrderBy(s => s.AtSeconds))
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{s.AtSeconds:F3}\t{s.Query}\t{s.Page}\t{s.Ordinal}\t{s.Memberships}\t{s.Status}\t{s.Ms:F2}\t{s.Results}\t{(s.Steady ? 1 : 0)}");
        }

        yield return "probe_at_s\tkind\tms\ttimed_out\tpolls";
        foreach (ProbeSample p in _probes.OrderBy(p => p.AtSeconds))
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{p.AtSeconds:F3}\t{p.Kind}\t{p.Ms:F1}\t{(p.TimedOut ? 1 : 0)}\t{p.Polls}");
        }
    }

    private SearchRunReport Report()
    {
        SearchSample[] steady = [.. _samples.Where(s => s.Steady)];
        int[] regularCounts = [.. users.Where(u => u.Memberships < HeavyMin).Select(u => u.Memberships).OrderBy(m => m)];
        double[] deciles = [.. Enumerable.Range(1, 9).Select(d => (double)regularCounts[Math.Min(regularCounts.Length - 1, regularCounts.Length * d / 10)])];
        double[] lags;
        lock (_schedLag)
        {
            lags = [.. _schedLag.OrderBy(v => v)];
        }

        return new SearchRunReport(
            StartedUtc,
            options,
            steady,
            [.. _probes],
            deciles,
            Interlocked.Read(ref _lateFires),
            lags.Length == 0 ? 0 : lags[Math.Min(lags.Length - 1, (int)(lags.Length * 0.99))],
            _schedLagMaxMs,
            Interlocked.Read(ref _overLimitAsked),
            Interlocked.Read(ref _overLimitWrong));
    }
}

internal sealed record SearchRunReport(
    DateTime StartedUtc,
    Options Options,
    SearchSample[] Steady,
    ProbeSample[] Probes,
    double[] DecileBounds,
    long LateFires,
    double SchedLagP99Ms,
    double SchedLagMaxMs,
    long OverLimitAsked,
    long OverLimitWrong)
{
    private static double Percentile(double[] sorted, double p) => sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * p) - 1 < 0 ? 0 : (int)Math.Ceiling(sorted.Length * p) - 1)];

    /// <summary>
    /// One row of the report. The percentiles count every request with its own elapsed time, whatever it answered: a
    /// 503, another status or a request that never answered (status 0, its time is when it was given up) is as slow as
    /// it was (P20 (gs), decision 2). The answers that were not 200 stay counted by status beside them, and the
    /// percentiles over the 200 answers alone (the rule before m3-index4, which the earlier record used) stay under
    /// <c>only200</c>.
    /// </summary>
    private static void WriteStats(Utf8JsonWriter json, string name, IEnumerable<SearchSample> samples)
    {
        SearchSample[] all = [.. samples];
        double[] every = [.. all.Select(s => s.Ms).OrderBy(v => v)];
        double[] ok = [.. all.Where(s => s.Status == 200).Select(s => s.Ms).OrderBy(v => v)];
        json.WriteStartObject(name);
        json.WriteNumber("requests", all.Length);
        json.WriteNumber("ok", ok.Length);
        json.WriteNumber("failed", all.Length - ok.Length);
        json.WriteStartObject("statuses");
        foreach (IGrouping<int, SearchSample> group in all.GroupBy(s => s.Status).OrderBy(g => g.Key))
        {
            json.WriteNumber(group.Key.ToString(CultureInfo.InvariantCulture), group.Count());
        }

        json.WriteEndObject();
        if (every.Length > 0)
        {
            WritePercentiles(json, every);
        }

        if (ok.Length > 0)
        {
            json.WriteNumber("meanResults", Math.Round(all.Where(s => s.Status == 200).Average(s => s.Results), 2));
            json.WriteStartObject("only200");
            WritePercentiles(json, ok);
            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    private static void WritePercentiles(Utf8JsonWriter json, double[] sorted)
    {
        json.WriteNumber("p50Ms", Math.Round(Percentile(sorted, 0.50), 2));
        json.WriteNumber("p90Ms", Math.Round(Percentile(sorted, 0.90), 2));
        json.WriteNumber("p99Ms", Math.Round(Percentile(sorted, 0.99), 2));
        json.WriteNumber("maxMs", Math.Round(sorted[^1], 2));
    }

    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("runId", Options.RunId);
            json.WriteString("startedUtc", StartedUtc.ToString("O", CultureInfo.InvariantCulture));
            json.WriteNumber("rate", Options.Rate);
            json.WriteNumber("warmupSeconds", Options.Warmup.TotalSeconds);
            json.WriteNumber("steadySeconds", Options.Duration.TotalSeconds);
            json.WriteNumber("heavyShare", Options.HeavyShare);
            json.WriteNumber("lateFires", LateFires);
            json.WriteNumber("schedLagP99Ms", Math.Round(SchedLagP99Ms, 3));
            json.WriteNumber("schedLagMaxMs", Math.Round(SchedLagMaxMs, 3));
            json.WriteNumber("overLimitAsked", OverLimitAsked);
            json.WriteNumber("overLimitNot422", OverLimitWrong);
            WriteStats(json, "all", Steady);
            json.WriteStartObject("byQuery");
            foreach (IGrouping<string, SearchSample> group in Steady.GroupBy(s => s.Page == 1 ? s.Query : s.Query + "#p" + s.Page.ToString(CultureInfo.InvariantCulture)).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                WriteStats(json, group.Key, group);
            }

            json.WriteEndObject();
            json.WriteStartArray("decileBounds");
            foreach (double bound in DecileBounds)
            {
                json.WriteNumberValue(bound);
            }

            json.WriteEndArray();
            json.WriteStartObject("byMembershipDecile");
            for (int d = 0; d < 10; d++)
            {
                double low = d == 0 ? double.MinValue : DecileBounds[d - 1];
                double high = d == 9 ? SearchRun.HeavyMin : DecileBounds[d];
                int decile = d;
                WriteStats(json, "d" + (d + 1).ToString(CultureInfo.InvariantCulture), Steady.Where(s => s.Memberships < SearchRun.HeavyMin && (decile == 0 ? s.Memberships <= high : s.Memberships > low && s.Memberships <= high)));
            }

            json.WriteEndObject();
            WriteStats(json, "heavy10kTo20k", Steady.Where(s => s.Memberships is >= SearchRun.HeavyMin and <= SearchRun.ScopeLimit));
            json.WriteStartObject("probe");
            foreach (IGrouping<string, ProbeSample> group in Probes.GroupBy(p => p.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                double[] ms = [.. group.Where(p => !p.TimedOut).Select(p => p.Ms).OrderBy(v => v)];
                json.WriteStartObject(group.Key);
                json.WriteNumber("samples", group.Count());
                json.WriteNumber("timedOut", group.Count(p => p.TimedOut));
                if (ms.Length > 0)
                {
                    json.WriteNumber("p50Ms", Math.Round(Percentile(ms, 0.50), 1));
                    json.WriteNumber("p95Ms", Math.Round(Percentile(ms, 0.95), 1));
                    json.WriteNumber("p99Ms", Math.Round(Percentile(ms, 0.99), 1));
                    json.WriteNumber("maxMs", Math.Round(ms[^1], 1));
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public string Summary()
    {
        double[] every = [.. Steady.Select(s => s.Ms).OrderBy(v => v)];
        double[] ok = [.. Steady.Where(s => s.Status == 200).Select(s => s.Ms).OrderBy(v => v)];
        return string.Create(CultureInfo.InvariantCulture,
            $"search: {Steady.Length} steady requests, {Steady.Count(s => s.Status != 200)} not 200, p99 {Percentile(every, 0.99):F1} ms, max {(every.Length > 0 ? every[^1] : 0):F1} ms (every request); 200 only p99 {Percentile(ok, 0.99):F1} ms; probes {Probes.Length}; sched lag p99 {SchedLagP99Ms:F2} ms; over-limit {OverLimitAsked} asked, {OverLimitWrong} not 422");
    }
}

/// <summary>The probe's WebSocket: Hello, then one request at a time, each answered by its Ack (or an Error).</summary>
internal sealed class ProbeSocket : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly Task _receiver;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<(Guid Id, string? Error)>> _pending = new();
    private readonly TaskCompletionSource _welcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _send = new(1, 1);
    private Task? _heartbeat;

    private ProbeSocket(ClientWebSocket socket)
    {
        _socket = socket;
        _receiver = Task.Run(ReceiveAsync);
    }

    public static async Task<ProbeSocket> ConnectAsync(Uri ws, string token, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(ws, cancellationToken);
        var probe = new ProbeSocket(socket);
        await probe.WriteAsync(FrameCodec.Hello(token, "wsload-search-probe", []), cancellationToken);
        await probe._welcome.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        probe._heartbeat = Task.Run(() => probe.HeartbeatAsync(probe._stop.Token), CancellationToken.None);
        return probe;
    }

    public async Task<(Guid Message, long Acked)> SendAsync(Guid conversation, string body, CancellationToken cancellationToken)
    {
        Guid rid = Yanki.Core.Ids.UuidV7.Shared.Next();
        (Guid id, long at) = await RequestAsync(rid, FrameCodec.SendMessage(rid, conversation, Guid.NewGuid(), body, "{}"), cancellationToken);
        return (id, at);
    }

    public async Task<long> EditAsync(Guid conversation, Guid message, string body, CancellationToken cancellationToken)
    {
        Guid rid = Yanki.Core.Ids.UuidV7.Shared.Next();
        return (await RequestAsync(rid, FrameCodec.EditMessage(rid, conversation, message, body), cancellationToken)).At;
    }

    public async Task<long> DeleteAsync(Guid conversation, Guid message, CancellationToken cancellationToken)
    {
        Guid rid = Yanki.Core.Ids.UuidV7.Shared.Next();
        return (await RequestAsync(rid, FrameCodec.DeleteMessage(rid, conversation, message), cancellationToken)).At;
    }

    private async Task<(Guid Id, long At)> RequestAsync(Guid rid, byte[] frame, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<(Guid Id, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[rid.ToString("D")] = answer;
        await WriteAsync(frame, cancellationToken);
        (Guid id, string? error) = await answer.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        long at = Stopwatch.GetTimestamp();
        return error is null ? (id, at) : throw new InvalidOperationException("The probe's request was refused: " + error);
    }

    private async Task WriteAsync(byte[] frame, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken);
        try
        {
            await _socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task HeartbeatAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!cancellationToken.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                await WriteAsync(FrameCodec.Ping(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The receive loop ends on any failure; pending requests fail with it.")]
    private async Task ReceiveAsync()
    {
        var buffer = new byte[1 << 16];
        var frame = new MemoryStream();
        var view = new ServerFrameView();
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await _socket.ReceiveAsync(buffer, _stop.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                frame.Write(buffer.AsSpan(0, result.Count));
                if (!result.EndOfMessage)
                {
                    continue;
                }

                FrameCodec.Decode(frame.GetBuffer().AsSpan(0, (int)frame.Length), view);
                frame.SetLength(0);
                switch (view.Kind)
                {
                    case FrameKind.Welcome:
                        _welcome.TrySetResult();
                        break;
                    case FrameKind.Ack when view.Rid is { } rid && _pending.TryRemove(rid, out var ack):
                        ack.TrySetResult((view.AckId, null));
                        break;
                    case FrameKind.Error when view.Rid is { } rid && _pending.TryRemove(rid, out var refused):
                        refused.TrySetResult((Guid.Empty, view.ErrorCode ?? "error"));
                        break;
                }
            }
        }
        catch (Exception)
        {
        }

        foreach (var pending in _pending.Values)
        {
            pending.TrySetException(new WebSocketException("The probe's connection closed."));
        }

        _welcome.TrySetException(new WebSocketException("The probe's connection closed before Welcome."));
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_heartbeat is not null)
        {
            await _heartbeat.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await _receiver.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _socket.Dispose();
        _stop.Dispose();
        _send.Dispose();
    }
}
