using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Yanki.Cluster;

/// <summary>
/// M4 line 8 on the item-3 load (<c>load --files</c>; docs/load-tools.md "M4 eklemeleri", docs/m4-measurements.md): node
/// 0 runs as the test node (<c>yanki-testnode</c>: the product's composition root with the measurement scanner) in the
/// roles <c>api,worker</c>, with files on and its share a folder of this tool on the system disk; the generator adds the
/// file messages and the upload phase. While the run goes, the scan queue's depth and the node's memory are sampled once a
/// second; after it, the queue is drained, every attachment of the run is read from SQL by state, the test node's scan
/// timings and the node dump's collections are cut by phase, and the share folder is removed (also when the run failed).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FilesLoad
{
    private const string CheckJobType = "file-check";
    private readonly List<Sample> _samples = [];
    private readonly Lock _gate = new();

    private FilesLoad()
    {
    }

    /// <summary><c>amsi</c> (the product's scanner on the real buffer; default) or <c>stand-in</c> (reads every byte, no provider).</summary>
    public required string Scanner { get; init; }

    public required string BlobRoot { get; init; }

    public required string FilesDumpPath { get; init; }

    /// <summary>The share folder is the tool's default one, <c>&lt;cluster root&gt;\files\&lt;run&gt;</c> (its parent is removed with it once empty; 'down' removes what a killed driver left).</summary>
    public bool DefaultRoot { get; init; }

    public double FileRate { get; init; }

    public TimeSpan UploadAt { get; init; }

    public TimeSpan UploadDuration { get; init; }

    public int UploadConcurrency { get; init; }

    public long UploadBytes { get; init; }

    public double UploadRate { get; init; }

    public double MinFreeGb { get; init; }

    /// <summary>What the run writes to the share at most: every slot's pace over the phase plus one more upload each, and the file messages.</summary>
    public double PlannedGb { get; init; }

    /// <summary>The free space the run needs: <see cref="MinFreeGb"/>, but never less than twice <see cref="PlannedGb"/>.</summary>
    public double RequiredFreeGb => Math.Max(MinFreeGb, 2 * PlannedGb);

    public TimeSpan DrainTimeout { get; init; }

    /// <summary>When the run started: attachments created from here on are the run's.</summary>
    public DateTime SinceUtc { get; private set; }

    public double FreeGbAtStart { get; private set; }

    /// <summary>The options of <c>load --files</c>; null without <c>--files</c> (and then none of them may be given).</summary>
    public static FilesLoad? From(ClusterArguments arguments, string folder, string clusterRoot, string runId, TimeSpan duration)
    {
        bool on = arguments.Has("--files");
        double fileRate = arguments.Double("--file-rate", 5);
        TimeSpan uploadDuration = arguments.Duration("--upload-duration", TimeSpan.FromMinutes(5));
        TimeSpan uploadAt = arguments.Duration("--upload-at", TimeSpan.FromSeconds(Math.Floor(Math.Max(0, (duration - uploadDuration).TotalSeconds) / 2)));
        int concurrency = arguments.Int("--upload-concurrency", 10);
        long bytes = arguments.Int("--upload-bytes", 104_857_600);
        double rate = arguments.Double("--upload-rate", 12_500_000);
        string scanner = arguments.String("--scanner", "amsi");
        double minFree = arguments.Double("--min-free-gb", 80);
        TimeSpan drain = arguments.Duration("--scan-drain-timeout", TimeSpan.FromMinutes(10));
        string? root = arguments.String("--blob-root");
        if (!on)
        {
            return null;
        }

        if (scanner is not ("amsi" or "stand-in"))
        {
            throw new UsageException("--scanner must be amsi or stand-in.");
        }

        string blobs = root is null ? Path.Combine(DefaultShares(clusterRoot), runId) : Path.GetFullPath(root);

        // A file message is a 256 KiB file and its thumbnail (wsload's defaults); 300 KB each is an upper bound.
        double planned = (concurrency * ((rate * uploadDuration.TotalSeconds) + bytes)) + (fileRate * duration.TotalSeconds * 300_000);
        return new FilesLoad
        {
            Scanner = scanner,
            BlobRoot = blobs,
            DefaultRoot = root is null,
            FilesDumpPath = Path.Combine(folder, "node-files.json"),
            FileRate = fileRate,
            UploadAt = uploadAt,
            UploadDuration = uploadDuration,
            UploadConcurrency = concurrency,
            UploadBytes = bytes,
            UploadRate = rate,
            MinFreeGb = minFree,
            PlannedGb = planned / 1e9,
            DrainTimeout = drain,
        };
    }

    /// <summary>The folder the default share folders of a cluster's runs are made in (inside the cluster's own folder).</summary>
    public static string DefaultShares(string clusterRoot) => Path.Combine(clusterRoot, "files");

    /// <summary>
    /// The share folder: on the system disk only, new, and with at least <see cref="RequiredFreeGb"/> free (a recorded
    /// run writes about 40 GB: --min-free-gb cannot go below twice what the run plans to write). Created here;
    /// <see cref="RemoveBlobs"/> takes it away.
    /// </summary>
    public void Prepare()
    {
        string system = Path.GetPathRoot(Environment.SystemDirectory)!;
        string root = Path.GetPathRoot(BlobRoot)!;
        if (!string.Equals(system, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new UsageException($"The file share folder must be on the system disk ({system}), not {root}: give --blob-root on it.");
        }

        if (Directory.Exists(BlobRoot) && Directory.EnumerateFileSystemEntries(BlobRoot).Any())
        {
            throw new UsageException($"The file share folder {BlobRoot} is not empty; give a new --blob-root.");
        }

        FreeGbAtStart = new DriveInfo(root).AvailableFreeSpace / 1e9;
        if (FreeGbAtStart < RequiredFreeGb)
        {
            throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"{FreeGbAtStart:F0} GB free on {root}; the file load needs at least {RequiredFreeGb:F0} GB (--min-free-gb {MinFreeGb:F0}, and twice the {PlannedGb:F1} GB the run plans to write)."));
        }

        Directory.CreateDirectory(BlobRoot);
        SinceUtc = DateTime.UtcNow.AddSeconds(-1);
    }

    public NodeLaunch Launch() => new(
        "yanki-testnode",
        "api,worker",
        ["--testnode-scanner", Scanner == "amsi" ? "amsi-measure" : "fake", "--testnode-files-dump", FilesDumpPath],
        ["Yanki:Files:ShareUnc=" + BlobRoot, "Yanki:Files:ScanWithAmsi=true"]);

    public IEnumerable<string> WsloadArguments() =>
    [
        "--file-rate", RunSupport.Num(FileRate),
        "--upload-at", ClusterArguments.Seconds(UploadAt),
        "--upload-duration", ClusterArguments.Seconds(UploadDuration),
        "--upload-concurrency", UploadConcurrency.ToString(CultureInfo.InvariantCulture),
        "--upload-bytes", UploadBytes.ToString(CultureInfo.InvariantCulture),
        "--upload-rate", RunSupport.Num(UploadRate),
    ];

    /// <summary>Once a second until cancelled: the scan queue (file checks queued and running) and the node's memory.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A sample that could not be taken is skipped; the next second takes one.")]
    public async Task SampleAsync(NodeInfo node, string connection, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        using Process? process = NodeHost.Find(node);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    (int queued, int running) = await QueueAsync(connection, cancellationToken);
                    double workingSet = 0;
                    double privateBytes = 0;
                    if (process is { HasExited: false })
                    {
                        process.Refresh();
                        workingSet = process.WorkingSet64 / (1024.0 * 1024);
                        privateBytes = process.PrivateMemorySize64 / (1024.0 * 1024);
                    }

                    lock (_gate)
                    {
                        _samples.Add(new Sample(DateTime.UtcNow, queued, running, workingSet, privateBytes));
                    }
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                {
                    // Skipped.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    /// <summary>After the generator: waits until no file check is queued or running and no attachment of the run is pending.</summary>
    public async Task<(bool Drained, double Seconds)> DrainAsync(string connection, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < DrainTimeout)
        {
            (int queued, int running) = await QueueAsync(connection, cancellationToken);
            if (queued + running == 0 && await PendingAsync(connection, cancellationToken) == 0)
            {
                return (true, clock.Elapsed.TotalSeconds);
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        return (false, clock.Elapsed.TotalSeconds);
    }

    /// <summary>Every attachment the run created, by kind, state, detail, bound and deleted.</summary>
    public async Task<List<AttachmentGroup>> AttachmentsAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT kind, scan_status, ISNULL(CONVERT(int, scan_detail), -1), CASE WHEN message_id IS NULL THEN 0 ELSE 1 END,
                   CASE WHEN deleted_at IS NULL THEN 0 ELSE 1 END, COUNT_BIG(*), ISNULL(SUM(size_bytes), 0)
            FROM dbo.attachments WHERE created_at >= @since
            GROUP BY kind, scan_status, scan_detail, CASE WHEN message_id IS NULL THEN 0 ELSE 1 END, CASE WHEN deleted_at IS NULL THEN 0 ELSE 1 END;
            """,
            sql);
        command.Parameters.Add("@since", System.Data.SqlDbType.DateTime2).Value = SinceUtc;
        var groups = new List<AttachmentGroup>();
        await using SqlDataReader row = await command.ExecuteReaderAsync(cancellationToken);
        while (await row.ReadAsync(cancellationToken))
        {
            groups.Add(new AttachmentGroup(row.GetByte(0), row.GetByte(1), row.GetInt32(2), row.GetInt32(3) == 1, row.GetInt32(4) == 1, row.GetInt64(5), row.GetInt64(6)));
        }

        return groups;
    }

    /// <summary>The provider the node proved (the record names it): identity and version as the product stored them.</summary>
    public static async Task<(string? Provider, string? Version)> ProviderAsync(string connection, string nodeId, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT provider, provider_version FROM dbo.scanner_proofs WHERE node_id = @node AND detected = 1;", sql);
        command.Parameters.AddWithValue("@node", nodeId);
        await using SqlDataReader row = await command.ExecuteReaderAsync(cancellationToken);
        return await row.ReadAsync(cancellationToken) ? (row.GetString(0), row.GetString(1)) : (null, null);
    }

    /// <summary>The run's facts for <see cref="FilesRule"/>.</summary>
    public FilesFacts Facts(List<AttachmentGroup> groups, bool drained)
    {
        FilesDump? dump = FilesDump.Read(FilesDumpPath);
        var couldNot = new Dictionary<string, long>(StringComparer.Ordinal);
        var notScanned = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (AttachmentGroup group in groups.Where(static g => !g.Deleted))
        {
            if (group.State == 3)
            {
                couldNot[DetailName(group.Detail)] = couldNot.GetValueOrDefault(DetailName(group.Detail)) + group.Count;
            }
            else if (group.State == 4)
            {
                notScanned[DetailName(group.Detail)] = notScanned.GetValueOrDefault(DetailName(group.Detail)) + group.Count;
            }
        }

        return new FilesFacts
        {
            FilesDumpPresent = dump is not null,
            Drained = drained,
            Pending = groups.Where(static g => g.State == 0 && !g.Deleted).Sum(static g => g.Count),
            Clean = groups.Where(static g => g.State == 1).Sum(static g => g.Count),
            Harmful = groups.Where(static g => g.State == 2).Sum(static g => g.Count),
            CouldNotScan = couldNot,
            NotScanned = notScanned,
            UnboundFiles = groups.Where(static g => g.Kind == 0 && !g.Bound && !g.Deleted).Sum(static g => g.Count),
            ScansDone = dump?.Samples("yanki.files.scan_duration").Count ?? 0,
            StalledParts = dump?.CounterSum("yanki.files.upload.stalled_parts") ?? 0,
            ShareStatusRead = dump?.ShareRead ?? false,
        };
    }

    /// <summary>Removes the share folder (retrying while the scanner or the node still holds a file); its size first.</summary>
    public (long Bytes, bool Removed) RemoveBlobs()
    {
        long bytes = 0;
        if (Directory.Exists(BlobRoot))
        {
            bytes = new DirectoryInfo(BlobRoot).EnumerateFiles("*", SearchOption.AllDirectories).Sum(static f => f.Length);
        }

        for (int attempt = 0; attempt < 60; attempt++)
        {
            try
            {
                if (Directory.Exists(BlobRoot))
                {
                    Directory.Delete(BlobRoot, recursive: true);
                }

                // The default folder's parent (<cluster root>\files) is this tool's too: gone once empty.
                string? parent = DefaultRoot ? Path.GetDirectoryName(BlobRoot) : null;
                if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    Directory.Delete(parent);
                }

                return (bytes, !Directory.Exists(BlobRoot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(1000);
            }
        }

        return (bytes, !Directory.Exists(BlobRoot));
    }

    /// <summary>The report's <c>files</c> object (no local path: the share is named by what it is).</summary>
    public void Write(Utf8JsonWriter json, string wsReport, string? nodeDump, FilesWriteInput input)
    {
        Phases phases = Phases.Read(wsReport);
        FilesDump? dump = FilesDump.Read(FilesDumpPath);
        json.WriteStartObject("files");
        json.WriteStartObject("config");
        json.WriteString("scanner", Scanner == "amsi"
            ? "amsi: the product's AmsiScanner, the registered provider, the whole buffer of every file and thumbnail; the proof made with a harmless marker at the end of its buffer instead of the standard test string (K8)"
            : "stand-in (deviation): reads every byte of the buffer, no provider is called");
        json.WriteString("provider", input.Provider ?? "none proved");
        json.WriteString("providerVersion", input.ProviderVersion ?? string.Empty);
        json.WriteString("share", "a new folder of the tool on the system disk (a local folder; the real SMB share is the laboratory's)");
        json.WriteNumber("freeGbAtStart", Math.Round(FreeGbAtStart, 1));
        json.WriteNumber("minFreeGb", MinFreeGb);
        json.WriteNumber("plannedWriteGb", Math.Round(PlannedGb, 1));
        json.WriteNumber("requiredFreeGb", Math.Round(RequiredFreeGb, 1));
        json.WriteNumber("fileRate", FileRate);
        json.WriteNumber("uploadAtSeconds", UploadAt.TotalSeconds);
        json.WriteNumber("uploadDurationSeconds", UploadDuration.TotalSeconds);
        json.WriteNumber("uploadConcurrency", UploadConcurrency);
        json.WriteNumber("uploadBytes", UploadBytes);
        json.WriteNumber("uploadBytesPerSecond", UploadRate);
        json.WriteString("nodeRoles", "api,worker");
        json.WriteEndObject();

        WriteShare(json, dump, phases, input, ReadUnavailableAnswers(wsReport));

        json.WriteStartObject("drain");
        json.WriteBoolean("drained", input.Drained);
        json.WriteNumber("seconds", Math.Round(input.DrainSeconds, 1));
        json.WriteEndObject();

        json.WriteStartArray("attachments");
        foreach (AttachmentGroup group in input.Groups.OrderBy(static g => g.Kind).ThenBy(static g => g.State))
        {
            json.WriteStartObject();
            json.WriteString("kind", group.Kind == 0 ? "file" : "thumbnail");
            json.WriteString("state", StateName(group.State));
            json.WriteString("detail", group.Detail < 0 ? null : DetailName(group.Detail));
            json.WriteBoolean("bound", group.Bound);
            json.WriteBoolean("deleted", group.Deleted);
            json.WriteNumber("count", group.Count);
            json.WriteNumber("bytes", group.Bytes);
            json.WriteEndObject();
        }

        json.WriteEndArray();

        json.WriteStartObject("scans");
        json.WriteBoolean("instrumentsPresent", dump is not null);
        List<(DateTime Utc, double Ms)> scans = dump?.Samples("yanki.files.scan_duration") ?? [];
        WriteDurations(json, "all", scans);
        WriteDurations(json, "inUploadPhase", [.. scans.Where(s => phases.InUpload(s.Utc))]);
        WriteDurations(json, "outsideUploadPhase", [.. scans.Where(s => phases.Outside(s.Utc))]);
        WriteDurations(json, "checkWithScan", dump?.Samples("yanki.files.check_duration|mode=scan") ?? []);
        WriteDurations(json, "checkHashOnly", dump?.Samples("yanki.files.check_duration|mode=hash") ?? []);
        json.WriteStartObject("verdicts");
        foreach ((string key, double value) in dump?.Counters("yanki.files.verdicts") ?? [])
        {
            json.WriteNumber(key, value);
        }

        json.WriteEndObject();
        json.WriteNumber("stalledParts", dump?.CounterSum("yanki.files.upload.stalled_parts") ?? 0);
        json.WriteEndObject();

        List<Sample> samples;
        lock (_gate)
        {
            samples = [.. _samples];
        }

        json.WriteStartObject("node");
        json.WriteString("note", "working set and private bytes sampled by the driver once a second; collections from the node dump's collection log, by the time each one started");
        foreach ((string name, Func<DateTime, bool> inPhase) in new (string, Func<DateTime, bool>)[] { ("inUploadPhase", phases.InUpload), ("outsideUploadPhase", phases.Outside) })
        {
            json.WriteStartObject(name);
            List<Sample> cut = [.. samples.Where(s => inPhase(s.Utc))];
            WriteSpread(json, "workingSetMb", [.. cut.Select(static s => s.WorkingSetMb)]);
            WriteSpread(json, "privateMb", [.. cut.Select(static s => s.PrivateMb)]);
            WriteSpread(json, "scanQueueQueued", [.. cut.Select(static s => (double)s.Queued)]);
            WriteSpread(json, "scanQueueRunning", [.. cut.Select(static s => (double)s.Running)]);
            WriteCollections(json, nodeDump, inPhase);
            json.WriteEndObject();
        }

        json.WriteEndObject();

        json.WriteStartObject("timeline");
        json.WriteString("columns", "secondsFromSteadyStart, fileChecksQueued, fileChecksRunning, nodeWorkingSetMb, nodePrivateMb");
        json.WriteStartArray("rows");
        foreach (Sample sample in samples)
        {
            json.WriteStartArray();
            json.WriteNumberValue(Math.Round((sample.Utc - phases.SteadyFrom).TotalSeconds, 1));
            json.WriteNumberValue(sample.Queued);
            json.WriteNumberValue(sample.Running);
            json.WriteNumberValue(Math.Round(sample.WorkingSetMb, 1));
            json.WriteNumberValue(Math.Round(sample.PrivateMb, 1));
            json.WriteEndArray();
        }

        json.WriteEndArray();
        json.WriteEndObject();

        json.WriteStartObject("shareFolder");
        json.WriteNumber("bytesAtEnd", input.BlobBytes);
        json.WriteBoolean("removed", input.BlobsRemoved);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>
    /// The sentence of the run's summary line about the share (<see cref="FilesRule.ShareSentence"/>): the node's own
    /// unavailability inside the run (traffic start to the generator's end) and the generator's 503 answers.
    /// </summary>
    public string? ShareSummary(string wsReport, DateTime runToUtc)
    {
        FilesDump? dump = FilesDump.Read(FilesDumpPath);
        Phases phases = Phases.Read(wsReport);
        ShareOutages run = dump is null ? new ShareOutages(0, 0, 0) : ShareOutages.Cut(dump.ShareChanges, dump.WrittenUtc, phases.RunFrom, runToUtc);
        return FilesRule.ShareSentence(run, ReadUnavailableAnswers(wsReport));
    }

    /// <summary>The upload slots' idles for want of a free chat sender (<c>files.uploadPhase.noFreeSender</c> of the generator's report).</summary>
    public static (long Times, double Seconds, double LongestMs) ReadNoFreeSender(string wsReport)
    {
        if (!File.Exists(wsReport))
        {
            return (0, 0, 0);
        }

        using FileStream stream = File.OpenRead(wsReport);
        using JsonDocument document = JsonDocument.Parse(stream);
        if (document.RootElement.TryGetProperty("files", out JsonElement files)
            && files.TryGetProperty("uploadPhase", out JsonElement phase)
            && phase.TryGetProperty("noFreeSender", out JsonElement idle))
        {
            return (
                idle.GetProperty("times").GetInt64(),
                idle.GetProperty("seconds").ValueKind == JsonValueKind.Number ? idle.GetProperty("seconds").GetDouble() : 0,
                idle.GetProperty("longestMs").ValueKind == JsonValueKind.Number ? idle.GetProperty("longestMs").GetDouble() : 0);
        }

        return (0, 0, 0);
    }

    /// <summary>The generator's 503 and UNAVAILABLE answers by step (<c>files.unavailableAnswers</c> of its report).</summary>
    public static Dictionary<string, long> ReadUnavailableAnswers(string wsReport)
    {
        var answers = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(wsReport))
        {
            return answers;
        }

        using FileStream stream = File.OpenRead(wsReport);
        using JsonDocument document = JsonDocument.Parse(stream);
        if (document.RootElement.TryGetProperty("files", out JsonElement files) && files.TryGetProperty("unavailableAnswers", out JsonElement byStep))
        {
            foreach (JsonProperty step in byStep.EnumerateObject().Where(static p => p.Name != "total"))
            {
                answers[step.Name] = step.Value.GetInt64();
            }
        }

        return answers;
    }

    /// <summary>
    /// <c>files.share</c>: the node's own share status (read inside the test node, the object its endpoints ask before
    /// they answer 503) cut by the run, the steady window and the upload phase, every change inside the run, and the 503
    /// answers the generator received by step.
    /// </summary>
    private static void WriteShare(Utf8JsonWriter json, FilesDump? dump, Phases phases, FilesWriteInput input, Dictionary<string, long> answers)
    {
        json.WriteStartObject("share");
        json.WriteString("source", "the node's own share status (IFileShareStatus), read inside the test node every 10 ms; an interval runs from the change to unavailable to the change back (or the node's stop)");
        json.WriteBoolean("statusRead", dump?.ShareRead ?? false);
        foreach ((string name, DateTime from, DateTime to) in new[]
        {
            ("run", phases.RunFrom, input.RunToUtc),
            ("steady", phases.SteadyFrom, phases.SteadyTo),
            ("uploadPhase", phases.UploadFrom, phases.UploadTo),
        })
        {
            ShareOutages cut = dump is null || from == DateTime.MaxValue ? new ShareOutages(0, 0, 0) : ShareOutages.Cut(dump.ShareChanges, dump.WrittenUtc, from, to);
            json.WriteStartObject(name);
            json.WriteNumber("timesUnavailable", cut.Count);
            json.WriteNumber("secondsUnavailable", Math.Round(cut.Seconds, 2));
            json.WriteNumber("longestSeconds", Math.Round(cut.LongestSeconds, 2));
            json.WriteEndObject();
        }

        json.WriteString("runWindow", "from the generator's traffic start to its end");
        json.WriteStartArray("changesInRun");
        foreach ((DateTime utc, bool available) in dump?.ShareChanges.Where(c => c.Utc >= phases.RunFrom && c.Utc < input.RunToUtc) ?? [])
        {
            json.WriteStartArray();
            json.WriteNumberValue(Math.Round((utc - phases.SteadyFrom).TotalSeconds, 2));
            json.WriteBooleanValue(available);
            json.WriteEndArray();
        }

        json.WriteEndArray();
        json.WriteString("changesColumns", "secondsFromSteadyStart, available");
        json.WriteStartObject("unavailableAnswers");
        json.WriteNumber("total", answers.Values.Sum());
        foreach ((string step, long count) in answers.OrderBy(static p => p.Key, StringComparer.Ordinal))
        {
            json.WriteNumber(step, count);
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    internal static string StateName(int state) => state switch
    {
        0 => "pending",
        1 => "clean",
        2 => "harmful",
        3 => "couldNotScan",
        4 => "notScanned",
        _ => "state" + state.ToString(CultureInfo.InvariantCulture),
    };

    internal static string DetailName(int detail) => detail switch
    {
        0 => "partMismatch",
        1 => "scannerError",
        2 => "timedOut",
        3 => "deadLettered",
        4 => "noProof",
        5 => "scanningOff",
        _ => "detail" + detail.ToString(CultureInfo.InvariantCulture),
    };

    private static async Task<(int Queued, int Running)> QueueAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT ISNULL(SUM(CASE WHEN state = 0 THEN 1 ELSE 0 END), 0), ISNULL(SUM(CASE WHEN state = 1 THEN 1 ELSE 0 END), 0) FROM dbo.jobs WITH (READUNCOMMITTED) WHERE type = @type AND state < 2;",
            sql);
        command.Parameters.AddWithValue("@type", CheckJobType);
        await using SqlDataReader row = await command.ExecuteReaderAsync(cancellationToken);
        await row.ReadAsync(cancellationToken);
        return (row.GetInt32(0), row.GetInt32(1));
    }

    private async Task<long> PendingAsync(string connection, CancellationToken cancellationToken)
    {
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT COUNT_BIG(*) FROM dbo.attachments WITH (READUNCOMMITTED) WHERE created_at >= @since AND scan_status = 0 AND deleted_at IS NULL;", sql);
        command.Parameters.Add("@since", System.Data.SqlDbType.DateTime2).Value = SinceUtc;
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static void WriteDurations(Utf8JsonWriter json, string name, List<(DateTime Utc, double Ms)> samples)
    {
        double[] sorted = [.. samples.Select(static s => s.Ms).Order()];
        json.WriteStartObject(name);
        json.WriteNumber("count", sorted.Length);
        if (sorted.Length > 0)
        {
            json.WriteNumber("p50Ms", Math.Round(Rank(sorted, 0.50), 3));
            json.WriteNumber("p99Ms", Math.Round(Rank(sorted, 0.99), 3));
            json.WriteNumber("maxMs", Math.Round(sorted[^1], 3));
        }

        json.WriteEndObject();
    }

    private static void WriteSpread(Utf8JsonWriter json, string name, double[] values)
    {
        json.WriteStartObject(name);
        json.WriteNumber("samples", values.Length);
        if (values.Length > 0)
        {
            json.WriteNumber("min", Math.Round(values.Min(), 1));
            json.WriteNumber("avg", Math.Round(values.Average(), 1));
            json.WriteNumber("max", Math.Round(values.Max(), 1));
        }

        json.WriteEndObject();
    }

    private static void WriteCollections(Utf8JsonWriter json, string? nodeDump, Func<DateTime, bool> inPhase)
    {
        json.WriteStartObject("gc");
        if (nodeDump is null || !File.Exists(nodeDump))
        {
            json.WriteBoolean("present", false);
            json.WriteEndObject();
            return;
        }

        using FileStream stream = File.OpenRead(nodeDump);
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement? log = document.RootElement.EnumerateArray()
            .Where(static s => s.TryGetProperty("runtime", out _))
            .Select(static s => s.GetProperty("runtime"))
            .Where(static r => r.TryGetProperty("gc", out JsonElement gc) && gc.TryGetProperty("collectionLog", out _))
            .Select(static r => (JsonElement?)r.GetProperty("gc").GetProperty("collectionLog"))
            .FirstOrDefault();
        if (log is not { } collections)
        {
            json.WriteBoolean("present", false);
            json.WriteEndObject();
            return;
        }

        int count = 0;
        int gen2 = 0;
        double total = 0;
        double max = 0;
        foreach (JsonElement row in collections.GetProperty("rows").EnumerateArray())
        {
            DateTime utc = row[1].GetDateTime().ToUniversalTime();
            if (!inPhase(utc))
            {
                continue;
            }

            double pause = row[8].GetDouble();
            count++;
            gen2 += row[3].GetInt32() == 2 ? 1 : 0;
            total += pause;
            max = Math.Max(max, pause);
        }

        json.WriteBoolean("present", true);
        json.WriteNumber("collections", count);
        json.WriteNumber("gen2", gen2);
        json.WriteNumber("totalPauseMs", Math.Round(total, 3));
        json.WriteNumber("maxPauseMs", Math.Round(max, 3));
        json.WriteNumber("notKeptInLog", collections.GetProperty("notKept").GetInt64());
        json.WriteEndObject();
    }

    private static double Rank(double[] sorted, double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];

    private readonly record struct Sample(DateTime Utc, int Queued, int Running, double WorkingSetMb, double PrivateMb);

    /// <summary>The run's windows (UTC) from the generator's report: steady, and the upload phase inside it.</summary>
    private sealed record Phases(DateTime RunFrom, DateTime SteadyFrom, DateTime SteadyTo, DateTime UploadFrom, DateTime UploadTo)
    {
        public bool InUpload(DateTime utc) => utc >= UploadFrom && utc < UploadTo;

        public bool Outside(DateTime utc) => utc >= SteadyFrom && utc < SteadyTo && !InUpload(utc);

        public static Phases Read(string wsReport)
        {
            if (!File.Exists(wsReport))
            {
                return new Phases(DateTime.MaxValue, DateTime.MaxValue, DateTime.MaxValue, DateTime.MaxValue, DateTime.MaxValue);
            }

            using FileStream stream = File.OpenRead(wsReport);
            using JsonDocument document = JsonDocument.Parse(stream);
            JsonElement root = document.RootElement;
            DateTime runFrom = root.GetProperty("trafficStartUtc").GetDateTime().ToUniversalTime();
            DateTime steadyFrom = runFrom.AddSeconds(root.GetProperty("config").GetProperty("warmupSeconds").GetDouble());
            DateTime steadyTo = steadyFrom.AddSeconds(root.GetProperty("steadySeconds").GetDouble());
            DateTime from = DateTime.MaxValue;
            DateTime to = DateTime.MaxValue;
            if (root.TryGetProperty("files", out JsonElement files) && files.GetProperty("uploadPhase").GetProperty("configured").GetBoolean())
            {
                JsonElement phase = files.GetProperty("uploadPhase");
                from = phase.GetProperty("nominalFromUtc").GetDateTime().ToUniversalTime();
                to = phase.GetProperty("phaseToUtc").GetDateTime().ToUniversalTime();
            }

            return new Phases(runFrom, steadyFrom, steadyTo, from, to);
        }
    }
}

/// <summary>One group of the run's attachments (<c>dbo.attachments</c>).</summary>
internal sealed record AttachmentGroup(int Kind, int State, int Detail, bool Bound, bool Deleted, long Count, long Bytes);

/// <summary>What <see cref="FilesLoad.Write"/> takes from the run.</summary>
internal sealed record FilesWriteInput(List<AttachmentGroup> Groups, bool Drained, double DrainSeconds, string? Provider, string? ProviderVersion, long BlobBytes, bool BlobsRemoved, DateTime RunToUtc);

/// <summary>The test node's files instruments (<c>yanki-testnode-files/1</c>).</summary>
internal sealed class FilesDump
{
    private readonly Dictionary<string, double> _counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(DateTime Utc, double Ms)>> _histograms = new(StringComparer.Ordinal);

    public static FilesDump? Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using FileStream stream = File.OpenRead(path);
        using JsonDocument document = JsonDocument.Parse(stream);
        var dump = new FilesDump();
        foreach (JsonProperty counter in document.RootElement.GetProperty("counters").EnumerateObject())
        {
            dump._counters[counter.Name] = counter.Value.GetDouble();
        }

        foreach (JsonProperty histogram in document.RootElement.GetProperty("histograms").EnumerateObject())
        {
            dump._histograms[histogram.Name] = [.. histogram.Value.GetProperty("samples").EnumerateArray()
                .Select(static s => (s[0].GetDateTime().ToUniversalTime(), s[1].GetDouble()))];
        }

        dump.WrittenUtc = document.RootElement.GetProperty("writtenUtc").GetDateTime().ToUniversalTime();
        if (document.RootElement.TryGetProperty("shareStatus", out JsonElement share))
        {
            dump.ShareRead = share.GetProperty("read").GetBoolean();
            dump.ShareChanges = [.. share.GetProperty("changes").EnumerateArray()
                .Select(static c => (c[0].GetDateTime().ToUniversalTime(), c[1].GetBoolean()))];
        }

        return dump;
    }

    /// <summary>When the test node wrote the dump (after it stopped): the last share state lasts until then.</summary>
    public DateTime WrittenUtc { get; private set; }

    /// <summary>The test node read its share status (false: no status in the node, or an older test node).</summary>
    public bool ShareRead { get; private set; }

    /// <summary>Every change of the node's share status: UTC and whether the endpoints took file traffic.</summary>
    public IReadOnlyList<(DateTime Utc, bool Available)> ShareChanges { get; private set; } = [];

    /// <summary>The samples of every series whose key starts with <paramref name="key"/> (instrument, then its tags).</summary>
    public List<(DateTime Utc, double Ms)> Samples(string key) =>
        [.. _histograms.Where(p => p.Key == key || p.Key.StartsWith(key + "|", StringComparison.Ordinal)).SelectMany(static p => p.Value)];

    public double CounterSum(string key) => Counters(key).Sum(static p => p.Value);

    public IEnumerable<(string Key, double Value)> Counters(string key) =>
        _counters.Where(p => p.Key == key || p.Key.StartsWith(key + "|", StringComparison.Ordinal)).Select(static p => (p.Key, p.Value));
}
