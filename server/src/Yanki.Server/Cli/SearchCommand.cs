using System.CommandLine;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Yanki.Core.Configuration;
using Yanki.Core.Data;
using Yanki.Core.Hosting;
using Yanki.Core.Ids;
using Yanki.Core.Search;
using Yanki.Data.Search;
using Yanki.Search.Feed;
using Yanki.Search.Hosting;
using Yanki.Search.Rebuild;
using Yanki.Server.Hosting;

namespace Yanki.Server.Cli;

/// <summary>
/// <c>yanki search rebuild</c> and <c>yanki search status</c> (T9; m3-search-node owns this file). Registered by
/// <see cref="YankiCommandLine"/>.
/// </summary>
/// <remarks>
/// <c>rebuild</c> runs in this process on the search node's own index directory: it builds a new generation beside the
/// serving one from SQL, catches it up and makes it current with one atomic rename. A running service keeps serving the
/// old index (and feeding it) until then, and switches within a second; a stopped one opens the new index at its next
/// start. Ctrl+C or any failure leaves the old index current and deletes the unfinished one. Only one rebuild runs at a
/// time per directory (the service's own included).
/// </remarks>
internal static class SearchCommand
{
    /// <summary>Builds the <c>search</c> command and its subcommands.</summary>
    /// <param name="arguments">Turns a parse result into the host's startup arguments (as the other commands get them).</param>
    public static Command Create(Func<ParseResult, HostStartupArguments> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var rebuild = new Command("rebuild", "Rebuild this node's search index from SQL; the old index serves until the swap.");
        rebuild.SetAction((parseResult, token) => RebuildAsync(arguments(parseResult), token));

        var status = new Command("status", "Print the index state of every search node.");
        status.SetAction((parseResult, token) => StatusAsync(arguments(parseResult), token));

        var search = new Command("search", "Search index utilities (search role).");
        search.Subcommands.Add(rebuild);
        search.Subcommands.Add(status);
        return search;
    }

    /// <summary><c>yanki search rebuild</c>.</summary>
    internal static async Task<int> RebuildAsync(HostStartupArguments arguments, CancellationToken cancellationToken)
    {
        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();
        IServiceProvider services = app.Services;

        if (!services.GetRequiredService<INodeInfo>().HasRole(NodeRole.Search))
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: this node does not run the search role (Yanki:Node:Roles).");
            return ExitCode.Failure;
        }

        if (services.GetService<ISearchIndexEngine>() is not { } engine)
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: this build has no search index engine.");
            return ExitCode.Failure;
        }

        SearchOptions options = services.GetRequiredService<IOptions<SearchOptions>>().Value;
        if (SearchIndexRoot.Resolve(options.IndexDirectory) is not { } path)
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: Yanki:Search:IndexDirectory does not resolve to a fully qualified path.");
            return ExitCode.InvalidConfiguration;
        }

        // The service creates the directory on its first start, with an ACL for its own account. Created here it would get
        // this (administrator) account's ACL instead, and the service could not open it.
        if (!Directory.Exists(path))
        {
            await Console.Error.WriteLineAsync($"yanki search rebuild: the index directory {path} does not exist yet. Start the service once: it creates the directory for its own account and builds the first index itself.");
            return ExitCode.Failure;
        }

        var root = new SearchIndexRoot(path);
        IDisposable? rebuildLock;
        try
        {
            rebuildLock = root.TryLockRebuild();
        }
        catch (UnauthorizedAccessException ex)
        {
            await Console.Error.WriteLineAsync($"yanki search rebuild: the index directory cannot be used by this account ({ex.GetType().Name}). Run it from an elevated prompt or as the service account.");
            return ExitCode.Failure;
        }

        using IDisposable? heldLock = rebuildLock;
        if (rebuildLock is null)
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: a rebuild is already running on this index directory (another 'yanki search rebuild' or the service itself).");
            return ExitCode.Failure;
        }

        TimeProvider time = services.GetRequiredService<TimeProvider>();
        var rebuilder = new SearchRebuilder(
            engine,
            services.GetRequiredService<ISearchFeedReader>(),
            services.GetRequiredService<ISearchNodeSql>(),
            time,
            services.GetService<SearchNodeMetrics>(),
            services.GetService<ILogger<SearchRebuilder>>())
        {
            RowsPerSecond = options.RebuildRowsPerSecond,
        };
        var settings = new SearchFeedSettings(TimeSpan.FromMilliseconds(options.FeedMarginMs), options.FeedBatchSize);

        Console.WriteLine($"Rebuilding the search index in {path} from SQL. The current index keeps serving until the swap; Ctrl+C cancels.");
        long lastReport = time.GetTimestamp();
        try
        {
            RebuildResult result = await rebuilder.RebuildAsync(
                root,
                rebuildLock,
                settings,
                TimeSpan.FromHours(options.ChangeRetentionHours),
                scanned =>
                {
                    if (time.GetElapsedTime(lastReport) >= TimeSpan.FromSeconds(10))
                    {
                        lastReport = time.GetTimestamp();
                        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {scanned:N0} documents scanned"));
                    }
                },
                cancellationToken);

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Done: {result.Generation} is current with {result.DocumentCount:N0} documents ({(result.CompletedAt - result.StartedAt).TotalMinutes:F1} min)."));
            Console.WriteLine("A running service switches to it within a second; a stopped one opens it at its next start.");
            return ExitCode.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: cancelled; the previous index stays current.");
            return ExitCode.Failure;
        }
        catch (DataUnavailableException)
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: SQL Server could not be reached; the previous index stays current. Run 'yanki doctor'.");
            return ExitCode.Failure;
        }
        catch (SearchRebuildExpiredException ex)
        {
            await Console.Error.WriteLineAsync("yanki search rebuild: " + ex.Message);
            return ExitCode.Failure;
        }
    }

    /// <summary><c>yanki search status</c>.</summary>
    internal static async Task<int> StatusAsync(HostStartupArguments arguments, CancellationToken cancellationToken)
    {
        var builder = YankiHostFactory.CreateBuilder(arguments);
        Modules.AddModules(builder);
        await using var app = builder.Build();

        IReadOnlyList<SearchNodeStatus> rows;
        DateTime now;
        try
        {
            rows = await app.Services.GetRequiredService<ISearchNodeStatusStore>().ReadAllAsync(cancellationToken);
            now = await app.Services.GetRequiredService<ISearchNodeSql>().ReadClockAsync(cancellationToken);
        }
        catch (DataUnavailableException)
        {
            await Console.Error.WriteLineAsync("yanki search status: SQL Server could not be reached. Run 'yanki doctor'.");
            return ExitCode.Failure;
        }

        Console.Write(Render(rows, now));
        return ExitCode.Success;
    }

    /// <summary>The status table (times relative to SQL Server's clock <paramref name="now"/>).</summary>
    internal static string Render(IReadOnlyList<SearchNodeStatus> rows, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return "No search node has written its status yet." + Environment.NewLine;
        }

        var text = new StringBuilder();
        foreach (SearchNodeStatus row in rows)
        {
            bool stale = now - row.UpdatedAt > TimeSpan.FromSeconds(30);
            string ready = row.Ready && !stale ? "ready" : "not ready";
            text.Append(CultureInfo.InvariantCulture, $"{row.NodeId}: {ready}{(stale ? " (no status for " + Age(now - row.UpdatedAt) + ")" : string.Empty)}").AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"  documents       {row.DocumentCount:N0}").AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"  new messages to {(row.Position.MessageId is { } id ? UuidV7.TimeOf(id).UtcDateTime.ToString("u", CultureInfo.InvariantCulture) : "(none)")}").AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"  change cursor   {row.Position.ChangeId}").AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"  feed lag        {(row.FeedLagMs is { } lag ? lag.ToString(CultureInfo.InvariantCulture) + " ms" : "-")}").AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"  index size      {(row.IndexBytes is { } bytes ? (bytes / (1024.0 * 1024.0)).ToString("F1", CultureInfo.InvariantCulture) + " MiB" : "-")}").AppendLine();
            text.Append(CultureInfo.InvariantCulture, $"  last rebuild    {Rebuild(row)}").AppendLine();
        }

        return text.ToString();
    }

    private static string Rebuild(SearchNodeStatus row)
    {
        if (row.RebuildStartedAt is not { } started)
        {
            return "-";
        }

        if (row.RebuildCompletedAt is { } completed && completed >= started)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{started:u} to {completed:u} ({(completed - started).TotalMinutes:F1} min, {row.RebuildDocumentCount:N0} documents)");
        }

        return string.Create(CultureInfo.InvariantCulture, $"started {started:u}, not completed (running or interrupted)");
    }

    private static string Age(TimeSpan age) =>
        age.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{age.TotalHours:F1} h")
            : string.Create(CultureInfo.InvariantCulture, $"{age.TotalSeconds:F0} s");
}
