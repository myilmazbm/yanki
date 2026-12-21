using System.Globalization;

namespace Yanki.Seed;

/// <summary>Command line of <c>yanki-seed</c>: a command, then <c>--name value</c> pairs and flags.</summary>
internal sealed class SeedArguments
{
    private static readonly HashSet<string> Flags = ["--keep-indexes", "--compression", "--m3-shape", "--index-only", "--help"];

    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    private SeedArguments(string command) => Command = command;

    public string Command { get; }

    public const string Usage = """
        yanki-seed - seeds a load-test database it marked itself (not a product; docs/load-tools.md)

        Usage: yanki-seed <command> --connection "<SQL connection string>" [options]   (plan: no --connection)
               Without --connection the string comes from YANKILOAD_CONNECTION.

        Commands:
          run        Marks an empty (or missing) database, applies the product's migrations and writes the plan.
                     Resumes where an interrupted run stopped. Needs YANKILOAD_RUN_SECRET for the sessions.
          sessions   Replaces the seeded sessions with fresh ones (after a restore). Needs YANKILOAD_RUN_SECRET.
          report     Writes the layout report (row counts, page fullness, index depth, distributions).
          backup     BACKUP DATABASE to --to <path on the SQL host> [--compression].
          restore    RESTORE DATABASE from --from <path on the SQL host> [--data-dir <dir on the SQL host>];
                     then run 'sessions'.
          audit      Compares a yanki-wsload ledger (--ledger <file>) with what SQL holds (loss criterion).
          plan       Prints the plan's distributions for the given plan options; needs no database.
          index      Builds the search index of an --index-only seed with the product's own rebuild, reading
                     generated messages (time order, RealisticText bodies) instead of 'messages':
                     --index-dir <dir> (the node's Yanki:Search:IndexDirectory)  [--rows-per-second n]
                     [--feed-batch n (the product's FeedBatchSize)]  [--report <file>]
                     [--file-fraction x (0): that share of the messages are file messages with generated names]
          search-bench  The index's answer time for a query mix (m4-search-files; in process, one request at a
                     time, the product's index and scope read): --index-dir <dir> --mix <file> [--users n (200)]
                     [--rounds n (3; the first is a warm-up)] [--limit n (20)] [--report <file>]
          feed-bench The search feed's rebuild read page by page, with the file messages per page (m4-search-files;
                     a seed that wrote its messages): [--prepare-files n (once: the n oldest text messages become
                     file messages)] [--pages n (40)] [--limit n (FeedBatchSize)] [--rounds n (5)] [--report <file>]
          reads      The reads M4 changed, before and after (m4-measure; in process, the product's data layer, one call at a
                     time; writes into the busiest group): [--warmup n (300)] [--measured n (3000)] [--rounds n (2)]
                     [--report <file>]. Never migrates; on M4's build it adds the 500-file-message catch-up read.

        Plan (run; stored at the first run, a resume must pass the same values):
          --seed <n> (1)  --users <n> (1000)  --dm-min <n> (5)  --dm-max <n> (200)  --dm-alpha <x> (1.2)
          --groups <n> (500)  --group-max <n> (250)  --channels <n> (5)  --channel-max <n> (1000)
          --channels-1k <n> (1)  --channels-5k <n> (0)  --messages <n> (1000000)  --zipf <x> (0.9)
          --max-per-conversation <n> (200000)  --days <n> (180)  --tail-days <x> (2)
          --body-median <n> (40)  --body-sigma <x> (1.0)  --metadata-fraction <x> (0.03)  --unread-fraction <x> (0.2)
          --m3-shape   M3 extreme shape: every message has an incomplete reaction summary (two reactors) and its
                       reactions rows; two of three messages are thread replies; thread_meta for every root with replies.
                       Not resumable past the start of the message phase.
          --index-only The search measurement's population: everything but the messages (last_seq at the planned
                       counts); the messages go only into the search index ('index' builds it from the same plan).
          --heavy-users <n> (0)       Users with 10,000-20,000 memberships (evenly spaced), the last ordinals but
                                      the over-limit ones; groups and channels only.
          --over-limit-users <n> (0)  Users with 20,001 memberships (the search scope limit's 422).

        Writing (run):
          --batch-rows <n> (200000)  --tail-batch <n> (2000)  --keep-indexes  --report <file>
          --schema-to <migration id>  Migrates only up to that migration (a database at an older schema, e.g. M3's last,
                                      to measure the next migration on; m4-measure-tools)

        Sessions (run, sessions):
          --session-hours <n> (48)          How long seeded sessions stay usable.
          --server-absolute-days <n> (90)   The server's Yanki:Identity:Sessions:AbsoluteLifetimeDays.
          --devices <n> (1)                 sessions only: sessions per user, one per device (yanki-wsload --devices).

        Audit:
          --ledger <file> (repeatable: merged)  --report <file>  --margin-seconds <n> (2)  --deadline-seconds <n>
          --kill <utc> (repeatable)  --rehome <utc> (repeatable: start of a rehome interval)
          --window-from <utc> --window-to <utc>

        Exit codes: 0 done, 1 audit failed, 2 usage, 3 refused (not a database this tool marked), 4 failed.
        """;

    public static SeedArguments? Parse(string[] args, TextWriter error)
    {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            error.WriteLine("A command comes first (run, sessions, report, backup, restore, audit, plan, index).");
            return null;
        }

        var parsed = new SeedArguments(args[0]);
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal))
            {
                error.WriteLine($"Unexpected argument '{name}'.");
                return null;
            }

            string value = "true";
            if (!Flags.Contains(name))
            {
                if (i + 1 >= args.Length)
                {
                    error.WriteLine($"Missing value for {name}.");
                    return null;
                }

                value = args[++i];
            }

            if (!parsed._values.TryGetValue(name, out List<string>? list))
            {
                list = [];
                parsed._values[name] = list;
            }

            list.Add(value);
        }

        return parsed;
    }

    public bool Has(string name)
    {
        _used.Add(name);
        return _values.ContainsKey(name);
    }

    public string? String(string name)
    {
        _used.Add(name);
        return _values.TryGetValue(name, out List<string>? list) ? list[^1] : null;
    }

    public IReadOnlyList<string> All(string name)
    {
        _used.Add(name);
        return _values.TryGetValue(name, out List<string>? list) ? list : [];
    }

    public int Int(string name, int fallback) => (int)Long(name, fallback);

    public long Long(string name, long fallback)
    {
        string? text = String(name);
        if (text is null)
        {
            return fallback;
        }

        return long.TryParse(text.Replace("_", string.Empty, StringComparison.Ordinal), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
            ? value
            : throw new FormatException($"{name} must be an integer, got '{text}'.");
    }

    public double Double(string name, double fallback)
    {
        string? text = String(name);
        if (text is null)
        {
            return fallback;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : throw new FormatException($"{name} must be a number, got '{text}'.");
    }

    public DateTime? Utc(string name)
    {
        string? text = String(name);
        return text is null ? null : ParseUtc(name, text);
    }

    public static DateTime ParseUtc(string name, string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime value)
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : throw new FormatException($"{name} must be a UTC time, got '{text}'.");

    /// <summary>Options that were given but never read: a typo would otherwise be silently ignored.</summary>
    public IEnumerable<string> Unused() => _values.Keys.Where(key => !_used.Contains(key));

    public SeedParameters Parameters() => new()
    {
        Seed = (ulong)Long("--seed", 1),
        Users = Int("--users", 1_000),
        DmMin = Int("--dm-min", 5),
        DmMax = Int("--dm-max", 200),
        DmAlpha = Double("--dm-alpha", 1.2),
        Groups = Int("--groups", 500),
        GroupMax = Int("--group-max", 250),
        Channels = Int("--channels", 5),
        ChannelMax = Int("--channel-max", 1_000),
        Channels1k = Int("--channels-1k", 1),
        Channels5k = Int("--channels-5k", 0),
        Messages = Long("--messages", 1_000_000),
        Zipf = Double("--zipf", 0.9),
        MaxPerConversation = Int("--max-per-conversation", 200_000),
        Days = Int("--days", 180),
        TailDays = Double("--tail-days", 2),
        BodyMedian = Int("--body-median", 40),
        BodySigma = Double("--body-sigma", 1.0),
        MetadataFraction = Double("--metadata-fraction", 0.03),
        UnreadFraction = Double("--unread-fraction", 0.2),
        M3Shape = Has("--m3-shape"),
        IndexOnly = Has("--index-only"),
        HeavyUsers = Int("--heavy-users", 0),
        OverLimitUsers = Int("--over-limit-users", 0),
    };
}
