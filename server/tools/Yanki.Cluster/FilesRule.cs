using System.Globalization;

namespace Yanki.Cluster;

/// <summary>
/// What the node and SQL say about M4 line 8's file traffic once the run is over and the scan queue drained: every
/// attachment the run created by kind and state, the scans the test node timed, the stalled parts.
/// </summary>
internal sealed record FilesFacts
{
    /// <summary>The test node wrote its files instruments (it stopped gracefully).</summary>
    public bool FilesDumpPresent { get; init; }

    /// <summary>The scan queue was empty (no file check queued or running) and no attachment of the run pending, within the drain wait.</summary>
    public bool Drained { get; init; }

    /// <summary>Attachments of the run still "being scanned" when the node stopped.</summary>
    public long Pending { get; init; }

    public long Clean { get; init; }

    public long Harmful { get; init; }

    /// <summary>"Could not be scanned", by detail name.</summary>
    public IReadOnlyDictionary<string, long> CouldNotScan { get; init; } = new Dictionary<string, long>();

    /// <summary>"Not scanned", by detail name (no proof, scanning off).</summary>
    public IReadOnlyDictionary<string, long> NotScanned { get; init; } = new Dictionary<string, long>();

    /// <summary>Files (not thumbnails) of the run bound to no message and not cancelled.</summary>
    public long UnboundFiles { get; init; }

    /// <summary>The test node read its own share status (a run must be able to name the share's unavailability).</summary>
    public bool ShareStatusRead { get; init; } = true;

    /// <summary>Scanner calls the test node timed (<c>yanki.files.scan_duration</c>).</summary>
    public long ScansDone { get; init; }

    /// <summary><c>yanki.files.upload.stalled_parts</c>: part requests the node cut after 30 s without a byte.</summary>
    public double StalledParts { get; init; }
}

/// <summary>
/// How long the node's file share was unavailable inside a window: the periods that overlap it, the seconds inside it,
/// the longest one's seconds inside it.
/// </summary>
internal sealed record ShareOutages(int Count, double Seconds, double LongestSeconds)
{
    /// <summary>
    /// Cuts the test node's status changes (in time order; the status before the first change counts as available, and
    /// the last state lasts until <paramref name="endUtc"/>, when the node wrote them) by [<paramref name="from"/>,
    /// <paramref name="to"/>).
    /// </summary>
    public static ShareOutages Cut(IReadOnlyList<(DateTime Utc, bool Available)> changes, DateTime endUtc, DateTime from, DateTime to)
    {
        int count = 0;
        double seconds = 0;
        double longest = 0;
        for (int i = 0; i < changes.Count; i++)
        {
            if (changes[i].Available || (i > 0 && !changes[i - 1].Available))
            {
                continue;
            }

            // An outage starts here and lasts until the next change to available (or the end of the record).
            int next = i + 1;
            while (next < changes.Count && !changes[next].Available)
            {
                next++;
            }

            DateTime start = changes[i].Utc;
            DateTime stop = next < changes.Count ? changes[next].Utc : endUtc;
            DateTime a = start > from ? start : from;
            DateTime b = stop < to ? stop : to;
            if (b > a)
            {
                count++;
                double inside = (b - a).TotalSeconds;
                seconds += inside;
                longest = Math.Max(longest, inside);
            }
        }

        return new ShareOutages(count, seconds, longest);
    }
}

/// <summary>
/// The node side of line 8's decision (docs/load-tools.md "M4 eklemeleri"). The measurement's own conditions make a run
/// invalid: no files dump, a scan that did not run (an attachment "not scanned": no proof or scanning off), fewer scans
/// than clean verdicts. The product's outcome makes a valid run fail: an attachment still pending after the drain, one
/// that could not be scanned or was called harmful (the bytes are generated and harmless), a stalled part, a file of the
/// run left unbound (a file message or an upload whose binding was lost).
/// </summary>
internal static class FilesRule
{
    public static void Judge(FilesFacts facts, List<string> invalid, List<string> failures)
    {
        if (!facts.FilesDumpPresent)
        {
            invalid.Add("the test node wrote no files instruments (it did not stop gracefully): the scans cannot be counted");
        }

        if (facts.FilesDumpPresent && !facts.ShareStatusRead)
        {
            invalid.Add("the test node did not read its share status: the share's unavailability during the run cannot be named");
        }

        long notScanned = facts.NotScanned.Values.Sum();
        if (notScanned > 0)
        {
            invalid.Add(Text($"{notScanned} attachment(s) ended 'not scanned' ({Describe(facts.NotScanned)}): the scan did not run, the load is not line 8's"));
        }

        if (facts.FilesDumpPresent && facts.ScansDone < facts.Clean)
        {
            invalid.Add(Text($"{facts.ScansDone} scans timed for {facts.Clean} clean verdicts: a verdict without its scan"));
        }

        if (!facts.Drained || facts.Pending > 0)
        {
            failures.Add(Text($"files: {facts.Pending} attachment(s) still not checked when the node stopped (drained: {facts.Drained})"));
        }

        long couldNot = facts.CouldNotScan.Values.Sum();
        if (couldNot > 0)
        {
            failures.Add(Text($"files: {couldNot} attachment(s) could not be scanned ({Describe(facts.CouldNotScan)})"));
        }

        if (facts.Harmful > 0)
        {
            failures.Add(Text($"files: {facts.Harmful} attachment(s) of generated, harmless bytes called harmful"));
        }

        if (facts.StalledParts > 0)
        {
            failures.Add(Text($"files: {facts.StalledParts} stalled part(s) (must be 0)"));
        }

        if (facts.UnboundFiles > 0)
        {
            failures.Add(Text($"files: {facts.UnboundFiles} file(s) of the run bound to no message"));
        }
    }

    /// <summary>
    /// The sentence a run's summary line carries when the share was unavailable or the generator got 503 (decision 3 of
    /// 2026-12-06: a run that failed because of the share says so); null when neither happened.
    /// </summary>
    public static string? ShareSentence(ShareOutages run, IReadOnlyDictionary<string, long> unavailableAnswers)
    {
        long answers = unavailableAnswers.Values.Sum();
        if (run.Count == 0 && answers == 0)
        {
            return null;
        }

        string byStep = answers == 0
            ? "none"
            : string.Join(", ", unavailableAnswers.Where(static p => p.Value > 0).OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => Text($"{p.Key} {p.Value}")));
        return Text($"the node marked the file share unavailable {run.Count} time(s) in the run, {run.Seconds:F1} s in all (longest {run.LongestSeconds:F1} s); 503/UNAVAILABLE answers to the generator: {answers} ({byStep})");
    }

    /// <summary>
    /// The sentence a run's summary line carries when an upload slot found no welcomed, free chat sender (the lead's
    /// second decisions of 2026-12-06, 2); null when none did.
    /// </summary>
    public static string? IdleSentence((long Times, double Seconds, double LongestMs) idle) =>
        idle.Times == 0
            ? null
            : Text($"an upload slot found no welcomed free chat sender {idle.Times} time(s), {idle.Seconds:F1} s in all (longest {idle.LongestMs:F0} ms)");

    private static string Describe(IReadOnlyDictionary<string, long> counts) =>
        string.Join(", ", counts.OrderBy(static p => p.Key, StringComparer.Ordinal).Select(static p => Text($"{p.Key} {p.Value}")));

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
