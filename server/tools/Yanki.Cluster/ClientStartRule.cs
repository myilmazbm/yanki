using System.Globalization;

namespace Yanki.Cluster;

/// <summary>What the chaos verdict reads from a client process's report about how its clients started (welcome, first /sync).</summary>
/// <param name="Target">Clients the process was to run (<c>connections.target</c>).</param>
/// <param name="EverWelcomed">Clients welcomed at least once (<c>connections.everWelcomed</c>).</param>
/// <param name="NeverWelcomedBy">
/// Clients never welcomed by the cause of their last attempt (<c>connections.neverWelcomedBy</c>); null in a report
/// written before the generator recorded it.
/// </param>
/// <param name="InitialSyncErrors">Failed first <c>/sync</c>s by the error key after <c>initialSync:</c> (a status, <c>0</c>, or <c>timeout</c>).</param>
/// <param name="HelloErrors">Hellos answered with an error frame, by error code (<c>hello:&lt;code&gt;</c>), over the whole run.</param>
internal sealed record ClientStartCounts(
    long Target,
    long EverWelcomed,
    IReadOnlyDictionary<string, long>? NeverWelcomedBy,
    IReadOnlyDictionary<string, long> InitialSyncErrors,
    IReadOnlyDictionary<string, long> HelloErrors);

/// <summary>The verdict lines of <see cref="ClientStartRule.Judge"/> and the clients they leave out of the loss audit.</summary>
internal sealed record ClientStartJudgement(IReadOnlyList<string> Failures, IReadOnlyList<string> Invalid, long LeftOutOfAudit);

/// <summary>
/// Lead decision 2 of the third block of 2026-11-30 (docs/m2-plan.md §4), as the chaos verdict applies it: what the
/// server answered with an error, or did not answer at all within the client's limit on an open connection, is the
/// product's failure (a count without a size, decision 4 of the second block); only a cause on the client's side
/// (its connect, its transport) or one the tool cannot attribute makes the run invalid. A refused Hello fails the run
/// wherever it happens (decision 6(b) of the first block: "no refused Hello"). docs/load-tools.md, "İlk /sync ve
/// denetimin kapsamı".
/// </summary>
internal static class ClientStartRule
{
    /// <summary>Never-welcomed causes that are the server's: an error frame, or no answer within 30 s on an open socket.</summary>
    private static readonly string[] ServerCauses = ["helloRefused", "helloUnanswered"];

    public static ClientStartJudgement Judge(string role, ClientStartCounts counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var failures = new List<string>();
        var invalid = new List<string>();

        // First /sync: an HTTP status is the server's answer; "timeout" is no answer within the client's 30 s (the
        // server's); "0" is a transport failure on the client's side (a port collision in m2-stab3's ramp 3), or a
        // reset the tool cannot attribute.
        var answered = counts.InitialSyncErrors.Where(static e => e.Key is not ("0" or "timeout")).ToList();
        long answeredCount = answered.Sum(static e => e.Value);
        if (answeredCount > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {answeredCount} initial /sync answered with an error by the server ({string.Join(", ", answered.Select(static e => $"{e.Key}: {e.Value}"))}); these clients are outside the loss audit"));
        }

        long timedOut = counts.InitialSyncErrors.GetValueOrDefault("timeout");
        if (timedOut > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {timedOut} initial /sync without an answer within the client's 30 s (the server's); these clients are outside the loss audit"));
        }

        long transport = counts.InitialSyncErrors.GetValueOrDefault("0");
        if (transport > 0)
        {
            invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {transport} initial /sync ended by the client's transport (in a report before the timeout was told apart, a timeout too); these clients are outside the loss audit"));
        }

        var refused = counts.HelloErrors.Where(static e => e.Key != "ERROR_CODE_UNAUTHENTICATED").ToList();
        long refusedCount = refused.Sum(static e => e.Value);
        if (refusedCount > 0)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {refusedCount} Hellos answered with an error by the server ({string.Join(", ", refused.Select(static e => $"{e.Key}: {e.Value}"))})"));
        }

        long neverWelcomed = Math.Max(0, counts.Target - counts.EverWelcomed);
        if (neverWelcomed > 0)
        {
            if (counts.NeverWelcomedBy is not { } by)
            {
                invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {neverWelcomed} of {counts.Target} clients never welcomed, cause not recorded (a report before the generator recorded it); these clients are outside the loss audit"));
            }
            else
            {
                long server = ServerCauses.Sum(c => by.GetValueOrDefault(c));
                if (server > 0)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {server} of {counts.Target} clients never welcomed by the server ({Causes(by, ServerCauses.Contains)}); these clients are outside the loss audit"));
                }

                long client = neverWelcomed - server;
                if (client > 0)
                {
                    invalid.Add(string.Create(CultureInfo.InvariantCulture, $"{role}: {client} of {counts.Target} clients never welcomed for a cause on the client's side or one the tool cannot attribute ({Causes(by, c => !ServerCauses.Contains(c))}); these clients are outside the loss audit"));
                }
            }
        }

        return new ClientStartJudgement(failures, invalid, counts.InitialSyncErrors.Values.Sum() + neverWelcomed);
    }

    /// <summary>
    /// Whether the loss audit covered every client (the loss and 10 s lines need it), and the invalidity when clients are
    /// left out that the client reports do not explain (<paramref name="explained"/>: the sum of <see cref="ClientStartJudgement.LeftOutOfAudit"/>).
    /// </summary>
    public static (bool Complete, string? Invalid) Coverage(bool hasAudit, long covered, long ledgerClients, long explained)
    {
        bool complete = hasAudit && covered == ledgerClients && ledgerClients > 0;
        string? invalid = hasAudit && ledgerClients - covered > explained
            ? string.Create(CultureInfo.InvariantCulture, $"the loss audit covered {covered} of {ledgerClients} clients and the client reports explain {explained} of the {ledgerClients - covered} left out")
            : null;
        return (complete, invalid);
    }

    /// <summary>The loss and 10 s lines of a run: met only when the audit covered every client and found nothing.</summary>
    public static (bool LossLineMet, bool DeadlineLineMet) Lines(bool coverageComplete, long missing, long mismatches, long phantoms, long late) =>
        (coverageComplete && missing == 0 && mismatches == 0 && phantoms == 0, coverageComplete && late == 0);

    private static string Causes(IReadOnlyDictionary<string, long> by, Func<string, bool> which) =>
        string.Join(", ", by.Where(e => which(e.Key) && e.Value > 0).OrderBy(static e => e.Key, StringComparer.Ordinal).Select(static e => $"{e.Key}: {e.Value}"));
}
