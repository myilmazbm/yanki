using System.Globalization;
using System.Net;

namespace Yanki.WsLoad;

/// <summary>Limits a run is judged against; defaults are the targets of plan §1.3.</summary>
internal sealed record Thresholds
{
    public double FanoutP99Ms { get; init; } = 150;

    public double AckP99Ms { get; init; } = 30;

    public double HistoryP99Ms { get; init; } = 50;

    public double SyncP99Ms { get; init; } = 100;

    public double ReconnectWelcomeMaxMs { get; init; } = 5_000;

    public double ReconnectSyncMaxMs { get; init; } = 15_000;

    /// <summary>Generator saturation: scheduler lag p99 above this (ms) invalidates the run.</summary>
    public double MaxSchedulerLagP99Ms { get; init; } = 5;

    /// <summary>Generator saturation: average CPU above this share of the allotted cores invalidates the run.</summary>
    public double MaxCpuPercent { get; init; } = 80;

    /// <summary>
    /// M4 upload phase: the release clock's own lateness (a tick against the due time of the blocks it released) above
    /// this p99 (ms) in the phase means the generator was late, and the run is invalid (the lead's decision of 2026-12-06).
    /// </summary>
    public double MaxReleaseClockLatenessP99Ms { get; init; } = 50;

    /// <summary>
    /// Steady load run (no reconnect wave, no <c>--allow-resync</c>): the largest share of the steady window's first
    /// arrivals that may come off the live path (plan §1.3 item 3: one in ten thousand).
    /// </summary>
    public double MaxOffLiveShare { get; init; } = 0.0001;

    /// <summary>Shortest steady state of a valid run.</summary>
    public TimeSpan MinSteady { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>Allowed deviation of an achieved rate from its target (fraction).</summary>
    public double RateTolerance { get; init; } = 0.01;
}

/// <summary>Command line configuration of the load generator (docs/load-tools.md, "yanki-wsload").</summary>
internal sealed record LoadOptions
{
    public required IReadOnlyList<Uri> Endpoints { get; init; }

    public required Uri HttpBase { get; init; }

    /// <summary>True when <c>--http</c> named one HTTP base for every client; otherwise each client calls the origin of its current endpoint.</summary>
    public bool HttpFixed { get; init; }

    /// <summary>First endpoint of client <c>o</c> is <c>o mod n</c> (<c>--first-endpoint spread</c>) instead of a random one.</summary>
    public bool SpreadEndpoints { get; init; }

    public int Users { get; init; } = 100;

    public long UserOffset { get; init; }

    public int RampPerSecond { get; init; } = 200;

    public TimeSpan Warmup { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan Duration { get; init; } = TimeSpan.FromMinutes(20);

    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(10);

    public string? FanoutChannel { get; init; }

    public double FanoutRate { get; init; }

    public int FanoutSenders { get; init; } = 50;

    public double ChatRate { get; init; }

    /// <summary>Per client, how many of its most recently active DMs and groups the chat stream sends in.</summary>
    public int ChatTargets { get; init; } = 10;

    public TimeSpan? ReconnectAt { get; init; }

    public double ReconnectFraction { get; init; } = 1.0 / 3;

    /// <summary>
    /// M5 (m5-calls): whether a reconnecting client reads its ringing and live calls after <c>Welcome</c>: <c>off</c> (not
    /// at all) or <c>http</c> (<c>GET /api/v1/calls</c> at once, docs/protocol.md "Arama ipucu" rule 6, what a client does).
    /// Reported under <c>reconnect.callsMs</c>, never judged.
    /// </summary>
    public string CallsRead { get; init; } = "off";

    /// <summary>
    /// M5 (m5-measure-load, docs/m5-plan.md 1.3 line 9 and P57 c): calls set up per second, open loop, each in a DM
    /// between two connected clients of the run, doing on the wire what a device does without media
    /// (<see cref="CallTraffic"/>). 0: no calls.
    /// </summary>
    public double CallRate { get; init; }

    /// <summary>M5: how long an answered call is talked through, from the accept to the hang-up.</summary>
    public TimeSpan CallTalk { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>M5: shares of the calls the callee declines, the caller cancels while it rings, and nobody answers (the rest are answered).</summary>
    public double CallDeclineShare { get; init; } = 0.07;

    public double CallCancelShare { get; init; } = 0.07;

    public double CallMissShare { get; init; } = 0.06;

    /// <summary>M5 (the re-announce measure): record the gaps between a ringing call's ring hints on the callee's connection.</summary>
    public bool CallRingGaps { get; init; }

    /// <summary>
    /// M5 (P39 b): devices per person. Each device is a virtual client of its own with its own seeded session
    /// (<c>yanki-seed sessions --devices n</c>); clients <c>2k</c> and <c>2k+1</c> are the two devices of user
    /// <c>--user-offset + k</c> when this is 2. The chat and fan-out streams send from every device.
    /// </summary>
    public int Devices { get; init; } = 1;

    /// <summary>The longest random wait before a client reconnects after an uncontrolled close (the client's [0, 2 s]; 0: at once).</summary>
    public TimeSpan ReconnectDelayMax { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>M3 rev scenario: reactions per second on the fan-out channel (toggling add and remove).</summary>
    public double ReactionRate { get; init; }

    /// <summary>M3 rev scenario: edits per second of the fan-out channel's newest messages, by their senders.</summary>
    public double EditRate { get; init; }

    /// <summary>M3 rev scenario: at steady + this, every connected member of the fan-out channel reacts to one message.</summary>
    public TimeSpan? ReactBurstAt { get; init; }

    /// <summary>The window the burst's reactions are spread over (§6: ten seconds).</summary>
    public TimeSpan ReactBurstWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// M4 line 8 (docs/m4-plan.md, wave 3): file messages per second over the whole traffic, split between the fan-out
    /// channel and the chats in the proportion of <see cref="FanoutRate"/> to <see cref="ChatRate"/>. Each is what a
    /// client does: open an upload of <see cref="FileBytes"/> generated bytes, send its part, complete; the same for a
    /// thumbnail of <see cref="ThumbnailBytes"/>; then the message with the attachment.
    /// </summary>
    public double FileRate { get; init; }

    public int FileBytes { get; init; } = 262_144;

    public int ThumbnailBytes { get; init; } = 4_096;

    /// <summary>M4 line 8: the upload phase starts at steady + this (null: no upload phase).</summary>
    public TimeSpan? UploadAt { get; init; }

    /// <summary>How long new uploads keep starting (the phase's nominal window).</summary>
    public TimeSpan UploadDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Uploads in flight at every moment of the nominal window (each slot replaces a finished one at once).</summary>
    public int UploadConcurrency { get; init; } = 10;

    public long UploadBytes { get; init; } = 104_857_600;

    /// <summary>Each slot's pace on the wire, bytes per second (12.5 MB/s: ten of them are one gigabit per second).</summary>
    public double UploadBytesPerSecond { get; init; } = 12_500_000;

    public double HttpRate { get; init; }

    /// <summary>Share of history requests in the HTTP stream; the rest are <c>/sync</c>.</summary>
    public double HttpHistoryShare { get; init; } = 0.5;

    /// <summary>Share of history requests with a <c>beforeSeq</c> cursor; the rest read the last page.</summary>
    public double HttpBeforeShare { get; init; } = 0.5;

    /// <summary>Every history request goes to a conversation no earlier request touched (cold cache, §6).</summary>
    public bool HttpDistinct { get; init; }

    public int HttpConnections { get; init; } = 256;

    public IReadOnlyList<IPAddress> SourceAddresses { get; init; } = [];

    /// <summary>
    /// With <see cref="SourceAddresses"/>: local ports the tool binds itself, per source address, instead of the
    /// system's dynamic range (null: the system picks, with <c>SO_REUSE_UNICASTPORT</c>).
    /// </summary>
    public (int From, int To)? SourcePorts { get; init; }

    public int? AllottedCores { get; init; }

    public string? ReportPath { get; init; }

    public string? LedgerPath { get; init; }

    /// <summary>Per-connection event log and arrival timeline written at the end (<c>yanki-wsload-events/1</c>, chaos driver).</summary>
    public string? EventsPath { get; init; }

    /// <summary>Live status file rewritten every half second (<c>yanki-wsload-status/1</c>, chaos driver).</summary>
    public string? StatusPath { get; init; }

    /// <summary>Control file the chaos driver writes (<c>yanki-wsload-control/1</c>: rehome requests), read every 250 ms.</summary>
    public string? ControlPath { get; init; }

    public bool Insecure { get; init; }

    public string RunId { get; init; } = Yanki.Core.Ids.UuidV7.Shared.Next().ToString("N")[..12];

    public bool AllowResync { get; init; }

    public Thresholds Thresholds { get; init; } = new();

    public bool HasFanout => FanoutRate > 0 && FanoutChannel is not null;

    public bool HasChat => ChatRate > 0;

    public bool HasHttp => HttpRate > 0;

    public bool HasWave => ReconnectAt is not null;

    public bool HasRev => ReactionRate > 0 || EditRate > 0 || ReactBurstAt is not null;

    public bool HasFiles => FileRate > 0;

    public bool HasUploads => UploadAt is not null && UploadConcurrency > 0;

    public bool HasCalls => CallRate > 0;

    public const string Usage = """
        yanki-wsload - Yanki realtime load generator v1 (docs/load-tools.md)

        Usage: yanki-wsload --endpoints ws://host:port/ws[,ws://...] [options]
        Sessions come from yanki-seed: set YANKILOAD_RUN_SECRET to the seed's run secret.

        Connections
          --endpoints <url>[,<url>]   WebSocket endpoint list (reconnects go to the next)
          --first-endpoint random|spread (random)   spread: client o starts at endpoint o mod n
          --http <url>                One HTTP base for every client (default: the origin of the client's current endpoint)
          --users <n> (100)           Virtual clients = seeded users --user-offset .. +n-1, one connection each
          --user-offset <n> (0)
          --ramp <n>/s (200)
          --source-addresses <a>[,<a>] or <a>-<b>   Loopback source addresses (127.0.0.x) for >16k local sockets
          --source-ports <a>-<b>      With --source-addresses: bind these local ports per address (outside the dynamic range)
          --http-connections <n> (256)

        Timeline
          --warmup <t> (2m)   after all clients are connected and synced and the traffic started
          --duration <t> (20m) steady state; every number comes from it
          --settle <t> (10s)  after the traffic stops, before the ledger is taken

        Traffic (open loop; any combination; none = hold idle connections)
          --fanout-channel <title> --fanout-rate <msg/s> [--fanout-senders <n> (50)]
          --chat-rate <msg/s> [--chat-targets <n> (10)]       DMs and groups of the clients
          --http-rate <req/s> [--http-history-share <x> (0.5)] [--http-before-share <x> (0.5)] [--http-distinct]
          --reconnect-at <t> [--reconnect-fraction <x> (0.333)]  abort that share of connections at steady + t
          --calls <off|http> (off)   M5: after a reconnect's Welcome, read the calls (GET /api/v1/calls at once);
                                      reported as reconnect.callsMs
          --call-rate <n/s> [--call-talk <t> (20s)] [--call-decline-share 0.07] [--call-cancel-share 0.07]
                [--call-miss-share 0.06]   M5 calls in the clients' DMs, no media: invite, ring hint, accept or decline or
                                      cancel or no answer, hang-up, the end hint and the card (docs/load-tools.md, M5)
          --call-ring-gaps            M5: report the gaps between a ringing call's ring hints at the callee (re-announce)
          --devices <n> (1)           M5: devices (sessions) per person; needs yanki-seed sessions --devices n
          --reconnect-delay-max <t> (2s)  the random wait before reconnecting after an uncontrolled close (0: none)
          --reaction-rate <n/s> --edit-rate <n/s>   M3 rev traffic on the fan-out channel (needs --fanout-channel)
          --react-burst-at <t> [--react-burst-window <t> (10s)]  every member reacts to one message at steady + t
          --file-rate <n/s> [--file-bytes 262144] [--thumbnail-bytes 4096]   M4 file messages (upload, thumbnail, message),
                                      split like the fan-out and chat rates (needs one of them)
          --upload-at <t> [--upload-duration <t> (5m)] [--upload-concurrency 10] [--upload-bytes 104857600]
                [--upload-rate <bytes/s> (12500000)]   M4 upload phase at steady + t: that many uploads in flight, each paced
                                      on the wire, each completed and bound to a message (docs/load-tools.md, M4)

        Judgement (defaults: plan §1.3)
          --fanout-p99-ms 150  --ack-p99-ms 30  --history-p99-ms 50  --sync-p99-ms 100
          --reconnect-max-ms 5000  --reconnect-sync-max-ms 15000  --max-sched-lag-ms 5  --max-cpu-percent 80
          --max-clock-lateness-ms 50 (upload phase: the release clock's lateness p99 above it = the generator was late)
          --min-steady <t> (20m)  --rate-tolerance <x> (0.01)  --allow-resync  --cores <n> (process affinity)

        Output
          --report <file.json>  --ledger <file.json> (for 'yanki-seed audit')  --run-id <id>  --insecure
          --events <file.json>  per-connection events and the arrival timeline (chaos driver)
          --status <file.json>  live status, rewritten every 500 ms (chaos driver)
          --control <file.json> rehome requests of the chaos driver, read every 250 ms

        Exit codes: 0 valid and every check passed, 1 a check failed, 3 the run is invalid, 2 usage, 130 interrupted,
        4 refused before the traffic (an upload phase with fewer than twice --upload-concurrency welcomed chat senders).
        Durations accept ms, s, m or h suffixes.
        """;

    /// <summary>Parses the command line; null and the reason on <paramref name="error"/> when it is invalid.</summary>
    public static LoadOptions? Parse(string[] args, TextWriter error)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        string[] flagNames = ["--insecure", "--http-distinct", "--allow-resync", "--call-ring-gaps"];
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            if (flagNames.Contains(name))
            {
                flags.Add(name);
                continue;
            }

            if (!name.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            {
                error.WriteLine($"Unexpected or incomplete argument '{name}'.");
                return null;
            }

            values[name] = args[++i];
        }

        try
        {
            return Build(values, flags, error);
        }
        catch (FormatException ex)
        {
            error.WriteLine(ex.Message);
            return null;
        }
    }

    private static LoadOptions? Build(Dictionary<string, string> v, HashSet<string> flags, TextWriter error)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        string? Get(string name)
        {
            used.Add(name);
            return v.TryGetValue(name, out string? value) ? value : null;
        }

        double Number(string name, double fallback) => Get(name) is { } text
            ? double.TryParse(text.TrimEnd('/', 's'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value >= 0
                ? value
                : throw new FormatException($"{name} must be a non-negative number, got '{text}'.")
            : fallback;

        TimeSpan Duration(string name, TimeSpan fallback) => Get(name) is { } text
            ? TryParseDuration(text, out TimeSpan value) ? value : throw new FormatException($"{name} must look like 30s or 20m, got '{text}'.")
            : fallback;

        string? endpointList = Get("--endpoints") ?? Get("--url");
        if (endpointList is null)
        {
            error.WriteLine("--endpoints is required.");
            return null;
        }

        var endpoints = new List<Uri>();
        foreach (string part in endpointList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(part, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("ws" or "wss"))
            {
                error.WriteLine($"'{part}' is not a ws:// or wss:// URL.");
                return null;
            }

            endpoints.Add(uri);
        }

        Uri httpBase;
        bool httpFixed = false;
        if (Get("--http") is { } http)
        {
            if (!Uri.TryCreate(http.EndsWith('/') ? http : http + "/", UriKind.Absolute, out Uri? parsed) || parsed.Scheme is not ("http" or "https"))
            {
                error.WriteLine($"--http must be an http(s) URL, got '{http}'.");
                return null;
            }

            httpBase = parsed;
            httpFixed = true;
        }
        else
        {
            var builder = new UriBuilder(endpoints[0]) { Scheme = endpoints[0].Scheme == "wss" ? "https" : "http", Path = "/", Query = string.Empty };
            httpBase = builder.Uri;
        }

        var thresholds = new Thresholds
        {
            FanoutP99Ms = Number("--fanout-p99-ms", 150),
            AckP99Ms = Number("--ack-p99-ms", 30),
            HistoryP99Ms = Number("--history-p99-ms", 50),
            SyncP99Ms = Number("--sync-p99-ms", 100),
            ReconnectWelcomeMaxMs = Number("--reconnect-max-ms", 5_000),
            ReconnectSyncMaxMs = Number("--reconnect-sync-max-ms", 15_000),
            MaxSchedulerLagP99Ms = Number("--max-sched-lag-ms", 5),
            MaxCpuPercent = Number("--max-cpu-percent", 80),
            MaxReleaseClockLatenessP99Ms = Number("--max-clock-lateness-ms", 50),
            MinSteady = Duration("--min-steady", TimeSpan.FromMinutes(20)),
            RateTolerance = Number("--rate-tolerance", 0.01),
        };

        var options = new LoadOptions
        {
            Endpoints = endpoints,
            HttpBase = httpBase,
            HttpFixed = httpFixed,
            Users = (int)Number("--users", 100),
            UserOffset = (long)Number("--user-offset", 0),
            RampPerSecond = Math.Max(1, (int)Number("--ramp", 200)),
            Warmup = Duration("--warmup", TimeSpan.FromMinutes(2)),
            Duration = Duration("--duration", TimeSpan.FromMinutes(20)),
            Settle = Duration("--settle", TimeSpan.FromSeconds(10)),
            FanoutChannel = Get("--fanout-channel"),
            FanoutRate = Number("--fanout-rate", 0),
            FanoutSenders = Math.Max(1, (int)Number("--fanout-senders", 50)),
            ChatRate = Number("--chat-rate", 0),
            ChatTargets = Math.Max(1, (int)Number("--chat-targets", 10)),
            ReconnectAt = Get("--reconnect-at") is null ? null : Duration("--reconnect-at", TimeSpan.Zero),
            ReconnectFraction = Math.Clamp(Number("--reconnect-fraction", 1.0 / 3), 0, 1),
            CallsRead = Get("--calls") is { } calls && calls is "off" or "http"
                ? calls
                : Get("--calls") is null ? "off" : throw new ArgumentException("--calls is off or http."),
            CallRate = Number("--call-rate", 0),
            CallTalk = Duration("--call-talk", TimeSpan.FromSeconds(20)),
            CallDeclineShare = Math.Clamp(Number("--call-decline-share", 0.07), 0, 1),
            CallCancelShare = Math.Clamp(Number("--call-cancel-share", 0.07), 0, 1),
            CallMissShare = Math.Clamp(Number("--call-miss-share", 0.06), 0, 1),
            Devices = Math.Clamp((int)Number("--devices", 1), 1, 4),
            ReconnectDelayMax = Duration("--reconnect-delay-max", TimeSpan.FromSeconds(2)),
            ReactionRate = Number("--reaction-rate", 0),
            EditRate = Number("--edit-rate", 0),
            ReactBurstAt = Get("--react-burst-at") is null ? null : Duration("--react-burst-at", TimeSpan.Zero),
            ReactBurstWindow = Duration("--react-burst-window", TimeSpan.FromSeconds(10)),
            FileRate = Number("--file-rate", 0),
            FileBytes = (int)Math.Clamp(Number("--file-bytes", 262_144), 1, 134_217_728),
            ThumbnailBytes = (int)Math.Clamp(Number("--thumbnail-bytes", 4_096), 1, 262_144),
            UploadAt = Get("--upload-at") is null ? null : Duration("--upload-at", TimeSpan.Zero),
            UploadDuration = Duration("--upload-duration", TimeSpan.FromMinutes(5)),
            UploadConcurrency = (int)Number("--upload-concurrency", 10),
            UploadBytes = (long)Math.Clamp(Number("--upload-bytes", 104_857_600), 1, 134_217_728),
            UploadBytesPerSecond = Math.Max(1, Number("--upload-rate", 12_500_000)),
            HttpRate = Number("--http-rate", 0),
            HttpHistoryShare = Math.Clamp(Number("--http-history-share", 0.5), 0, 1),
            HttpBeforeShare = Math.Clamp(Number("--http-before-share", 0.5), 0, 1),
            HttpDistinct = flags.Contains("--http-distinct"),
            HttpConnections = Math.Max(1, (int)Number("--http-connections", 256)),
            SourceAddresses = ParseSources(Get("--source-addresses")),
            SourcePorts = ParsePorts(Get("--source-ports")),
            AllottedCores = Get("--cores") is null ? null : Math.Max(1, (int)Number("--cores", 1)),
            ReportPath = Get("--report"),
            LedgerPath = Get("--ledger"),
            EventsPath = Get("--events"),
            StatusPath = Get("--status"),
            ControlPath = Get("--control"),
            Insecure = flags.Contains("--insecure"),
            AllowResync = flags.Contains("--allow-resync"),
            CallRingGaps = flags.Contains("--call-ring-gaps"),
            Thresholds = thresholds,
        };
        switch (Get("--first-endpoint"))
        {
            case null or "random":
                break;
            case "spread":
                options = options with { SpreadEndpoints = true };
                break;
            case { } other:
                error.WriteLine($"--first-endpoint must be random or spread, got '{other}'.");
                return null;
        }

        if (Get("--run-id") is { } runId)
        {
            if (runId.Length is 0 or > 32 || !runId.All(char.IsAsciiLetterOrDigit))
            {
                error.WriteLine("--run-id must be 1-32 ASCII letters or digits.");
                return null;
            }

            options = options with { RunId = runId };
        }

        if (options.FanoutRate > 0 && options.FanoutChannel is null)
        {
            error.WriteLine("--fanout-rate needs --fanout-channel <title>.");
            return null;
        }

        if (options.HasRev && !options.HasFanout)
        {
            error.WriteLine("--reaction-rate, --edit-rate and --react-burst-at act on the fan-out channel: they need --fanout-channel and --fanout-rate.");
            return null;
        }

        if (options.HasFiles && !options.HasFanout && !options.HasChat)
        {
            error.WriteLine("--file-rate is split like the fan-out and chat rates: it needs --fanout-rate or --chat-rate.");
            return null;
        }

        if (options.HasUploads && options.UploadAt!.Value + options.UploadDuration + FileMetrics.Tail(options) > options.Duration)
        {
            error.WriteLine("The upload phase (--upload-at + --upload-duration + the time one upload takes at its pace + 5 s) must end inside --duration.");
            return null;
        }

        if (options.CallDeclineShare + options.CallCancelShare + options.CallMissShare > 1)
        {
            error.WriteLine("--call-decline-share, --call-cancel-share and --call-miss-share add up to more than 1.");
            return null;
        }

        if (options.Users < 1 && (options.HasFanout || options.HasChat || options.HasWave || options.HasHttp))
        {
            error.WriteLine("--users must be at least 1 when traffic is configured.");
            return null;
        }

        List<string> unknown = [.. v.Keys.Where(key => !used.Contains(key))];
        if (unknown.Count > 0)
        {
            error.WriteLine($"Unknown option(s): {string.Join(", ", unknown)}.");
            return null;
        }

        return options;
    }

    internal static (int From, int To)? ParsePorts(string? text)
    {
        if (text is null)
        {
            return null;
        }

        string[] parts = text.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out int from) || !int.TryParse(parts[1], CultureInfo.InvariantCulture, out int to)
            || from < 1024 || to > 65535 || from > to)
        {
            throw new FormatException($"--source-ports: '{text}' is not a range a-b within 1024-65535.");
        }

        return (from, to);
    }

    internal static IReadOnlyList<IPAddress> ParseSources(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var list = new List<IPAddress>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] range = part.Split('-');
            if (range.Length == 2 && IPAddress.TryParse(range[0], out IPAddress? first) && IPAddress.TryParse(range[1], out IPAddress? last)
                && first.GetAddressBytes() is { Length: 4 } a && last.GetAddressBytes() is { Length: 4 } b && a[0] == b[0] && a[1] == b[1] && a[2] == b[2] && a[3] <= b[3])
            {
                for (int x = a[3]; x <= b[3]; x++)
                {
                    list.Add(new IPAddress(new[] { a[0], a[1], a[2], (byte)x }));
                }
            }
            else if (IPAddress.TryParse(part, out IPAddress? single))
            {
                list.Add(single);
            }
            else
            {
                throw new FormatException($"--source-addresses: '{part}' is neither an address nor a range a.b.c.x-a.b.c.y.");
            }
        }

        return list;
    }

    internal static bool TryParseDuration(string value, out TimeSpan result)
    {
        result = default;
        (string suffix, double factor)[] units = [("ms", 1), ("s", 1_000), ("m", 60_000), ("h", 3_600_000)];
        foreach ((string suffix, double factor) in units)
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && double.TryParse(value[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out double scaled)
                && scaled >= 0)
            {
                result = TimeSpan.FromMilliseconds(scaled * factor);
                return true;
            }
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds >= 0)
        {
            result = TimeSpan.FromSeconds(seconds);
            return true;
        }

        return false;
    }
}
