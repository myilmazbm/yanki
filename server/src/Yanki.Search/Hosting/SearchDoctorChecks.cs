using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Diagnostics;
using Yanki.Core.Hosting;
using Yanki.Core.Search;

namespace Yanki.Search.Hosting;

/// <summary>
/// <c>yanki doctor</c>'s <c>search-index</c> check (T9), on a node with the <c>search</c> role: the index directory resolves
/// to a fully qualified path, can be written, and is not readable by broad groups (its files hold message text: only the
/// service account and administrators may read them).
/// </summary>
public sealed class SearchIndexDoctorCheck(INodeInfo node, IOptions<SearchOptions> options) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "search-index";

    /// <inheritdoc />
    public Task<DoctorResult> RunAsync(CancellationToken cancellationToken) => Task.FromResult(Run());

    private DoctorResult Run()
    {
        if (!node.HasRole(NodeRole.Search))
        {
            return DoctorResult.Ok("Not a search node.");
        }

        if (SearchIndexRoot.Resolve(options.Value.IndexDirectory) is not { } path)
        {
            return DoctorResult.Error("Yanki:Search:IndexDirectory does not resolve to a fully qualified path.");
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal) { ["directory"] = path };
        if (!Directory.Exists(path))
        {
            return DoctorResult.Warning("The index directory does not exist yet; the node creates it with a protected ACL when it starts.", details);
        }

        var root = new SearchIndexRoot(path);
        details["current"] = root.ReadCurrent() ?? "(none: the node builds one when it starts)";
        if (root.ReadCurrent() is { } current && root.MeasureBytes(current) is { } bytes)
        {
            details["size"] = string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MiB");
        }

        try
        {
            string probe = Path.Combine(path, "doctor-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DoctorResult.Error("The index directory cannot be written by this account.", details);
        }

        if (OperatingSystem.IsWindows())
        {
            List<string> exposed = BroadReaders(path);
            if (exposed.Count > 0)
            {
                details["readable by"] = string.Join(", ", exposed);
                return DoctorResult.Error(
                    "The index directory holds message text but is readable by broad groups; allow only the service account, SYSTEM and Administrators.",
                    details);
            }
        }

        return DoctorResult.Ok("The index directory is usable.", details);
    }

    [SupportedOSPlatform("windows")]
    private static List<string> BroadReaders(string path)
    {
        const FileSystemRights Read = FileSystemRights.ReadData | FileSystemRights.ListDirectory;
        // Groups whose read access exposes the index to ordinary users.
        var broad = new Dictionary<SecurityIdentifier, string>
        {
            [new SecurityIdentifier(WellKnownSidType.WorldSid, null)] = "Everyone",
            [new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null)] = "Authenticated Users",
            [new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)] = "BUILTIN\\Users",
            [new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)] = "INTERACTIVE",
            [new SecurityIdentifier(WellKnownSidType.AnonymousSid, null)] = "ANONYMOUS LOGON",
            [new SecurityIdentifier(WellKnownSidType.BuiltinGuestsSid, null)] = "BUILTIN\\Guests",
            [new SecurityIdentifier(WellKnownSidType.NetworkSid, null)] = "NETWORK",
        };
        var exposed = new List<string>();
        AuthorizationRuleCollection rules = new DirectoryInfo(path).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && (rule.FileSystemRights & Read) != 0
                && rule.IdentityReference is SecurityIdentifier sid
                && broad.TryGetValue(sid, out string? name)
                && !exposed.Contains(name))
            {
                exposed.Add(name);
            }
        }

        return exposed;
    }
}

/// <summary>
/// <c>yanki doctor</c>'s <c>search-feed</c> check, on a node with the <c>search</c> role: the recheck read's margin
/// (<c>FeedRecheckMarginMs</c>, P20 (et)) is above the allowed clock skew and below the settle margin
/// (<see cref="Feed.SearchFeedSettings.RecheckMarginProblem"/>). A Warning: the feed stays correct, only rows that commit
/// out of id order become searchable after about <c>FeedMarginMs</c> instead of about a second.
/// </summary>
public sealed class SearchFeedDoctorCheck(INodeInfo node, IOptions<SearchOptions> options, IOptions<ClusterOptions> cluster) : IDoctorCheck
{
    /// <inheritdoc />
    public string Name => "search-feed";

    /// <inheritdoc />
    public Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!node.HasRole(NodeRole.Search))
        {
            return Task.FromResult(DoctorResult.Ok("Not a search node."));
        }

        SearchOptions search = options.Value;
        int skew = cluster.Value.MaxClockSkewMs;
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["feedRecheckMarginMs"] = search.FeedRecheckMarginMs.ToString(CultureInfo.InvariantCulture),
            ["feedMarginMs"] = search.FeedMarginMs.ToString(CultureInfo.InvariantCulture),
            ["maxClockSkewMs"] = skew.ToString(CultureInfo.InvariantCulture),
        };
        return Task.FromResult(Feed.SearchFeedSettings.RecheckMarginProblem(search.FeedRecheckMarginMs, search.FeedMarginMs, skew) is { } problem
            ? DoctorResult.Warning(problem, details)
            : DoctorResult.Ok(search.FeedRecheckMarginMs == 0 ? "The recheck read is off (FeedRecheckMarginMs = 0)." : "The feed's margins are consistent.", details));
    }
}

/// <summary>
/// <c>yanki doctor</c>'s <c>search-retention</c> check (T9): <c>message_changes</c> is kept longer than the longest measured
/// rebuild plus the allowed outage (<see cref="AllowedOutage"/>), and every search node is ready. Read from
/// <c>search_nodes</c>; runs on every node (the retention is a cluster setting).
/// </summary>
/// <remarks>
/// A row not written for longer than the retention is ignored in the readiness line (and named under "stale rows"): it
/// belongs to a process that is gone (a node id that was not pinned, a removed node), no longer holds the sweep, and the
/// node's next start deletes it if it opens that index.
/// </remarks>
public sealed class SearchRetentionDoctorCheck(ISearchNodeStatusStore status, IOptions<SearchOptions> options, INodeInfo node, TimeProvider time) : IDoctorCheck
{
    /// <summary>How long a search node may be down and still catch up without a rebuild, as this check assumes it.</summary>
    public static readonly TimeSpan AllowedOutage = TimeSpan.FromHours(24);

    /// <inheritdoc />
    public string Name => "search-retention";

    /// <inheritdoc />
    public async Task<DoctorResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!node.HasRole(NodeRole.Search) && !node.HasRole(NodeRole.Worker))
        {
            return DoctorResult.Ok("Not a search or worker node.");
        }

        TimeSpan retention = TimeSpan.FromHours(options.Value.ChangeRetentionHours);
        IReadOnlyList<SearchNodeStatus> rows;
        try
        {
            rows = await status.ReadAllAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is Yanki.Core.Data.DataUnavailableException or InvalidOperationException or Microsoft.Data.SqlClient.SqlException)
        {
            return DoctorResult.Warning("search_nodes could not be read (see the sql check).");
        }

        TimeSpan longest = rows
            .Where(row => row.RebuildStartedAt is not null && row.RebuildCompletedAt >= row.RebuildStartedAt)
            .Select(row => row.RebuildCompletedAt!.Value - row.RebuildStartedAt!.Value)
            .DefaultIfEmpty(TimeSpan.Zero)
            .Max();

        // Rows older than the retention belong to processes that are gone (the clock skew between this node and SQL
        // Server is negligible against a retention of at least an hour).
        DateTime staleBefore = time.GetUtcNow().UtcDateTime - retention;
        List<SearchNodeStatus> stale = [.. rows.Where(row => row.UpdatedAt < staleBefore)];
        rows = [.. rows.Where(row => row.UpdatedAt >= staleBefore)];
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["retention"] = Hours(retention),
            ["longest rebuild"] = longest > TimeSpan.Zero ? Hours(longest) : "not measured yet",
            ["search nodes"] = string.Create(CultureInfo.InvariantCulture, $"{rows.Count(row => row.Ready)} ready of {rows.Count}"),
        };
        if (stale.Count > 0)
        {
            details["stale rows (ignored)"] = string.Join(", ", stale.Select(row => row.NodeId));
        }

        if (longest > TimeSpan.Zero && retention <= longest)
        {
            return DoctorResult.Error(
                "Yanki:Search:ChangeRetentionHours is not longer than the longest rebuild: a node that rebuilds can fall behind retention again.",
                details);
        }

        if (longest > TimeSpan.Zero && retention < longest + AllowedOutage)
        {
            return DoctorResult.Warning(
                "Yanki:Search:ChangeRetentionHours leaves less than a day of outage beyond the longest rebuild (T9: retention > rebuild + allowed outage).",
                details);
        }

        if (rows.Any(row => !row.Ready))
        {
            details["not ready"] = string.Join(", ", rows.Where(row => !row.Ready).Select(row => row.NodeId));
            return DoctorResult.Warning("Some search nodes take no queries (rebuilding, catching up, or behind retention).", details);
        }

        return DoctorResult.Ok("The change table's retention covers the rebuilds measured so far.", details);
    }

    private static string Hours(TimeSpan span) => string.Create(CultureInfo.InvariantCulture, $"{span.TotalHours:F1} h");
}
