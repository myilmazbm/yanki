using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// M4 (m4-stop-start-log): every node owns its logger. A test process builds many nodes at once; a node whose loggers
/// went through the process-wide Serilog logger wrote an event into whichever node was built last (event 3851 of
/// <see cref="StopDuringStartTests"/> landed in another node's folder in a whole-suite run), and its disposal closed
/// whichever logger was current instead of its own. In production one process is one node; the rule is the same.
/// </summary>
public sealed class NodeLoggerOwnershipTests : IDisposable
{
    private const string Category = "Yanki.IntegrationTests.LoggerOwnership";

    private readonly string _first = Path.Combine(Path.GetTempPath(), "yanki-tests", "logown-" + Guid.NewGuid().ToString("N"));
    private readonly string _second = Path.Combine(Path.GetTempPath(), "yanki-tests", "logown-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        RoleHost.DeleteDataDirectory(_first);
        RoleHost.DeleteDataDirectory(_second);
    }

    [Fact]
    public async Task A_node_writes_to_its_own_folder_and_its_disposal_flushes_and_closes_only_its_own_logger()
    {
        string firstEarly = "first-early-" + Guid.NewGuid().ToString("N");
        string firstLate = "first-late-" + Guid.NewGuid().ToString("N");
        string second = "second-" + Guid.NewGuid().ToString("N");

        var firstNode = RoleHost.Build("api", _first);
        try
        {
            // The second node is built after the first: a logger the first node creates from now on must still be its own.
            var secondNode = RoleHost.Build("api", _second);
            ILogger firstLogger = firstNode.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);
            ILogger secondLogger = secondNode.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Category);

            Write(firstLogger, firstEarly);
            Write(secondLogger, second);

            // Disposing the second node must not close the first node's logger.
            await secondNode.DisposeAsync();
            Write(firstLogger, firstLate);
        }
        finally
        {
            await firstNode.DisposeAsync();
        }

        // Read at once, with no wait: a disposed node has flushed and closed its own file.
        string firstText = ReadClosedLog(_first);
        string secondText = ReadClosedLog(_second);

        // Where each event landed, as one value so a failure shows all of it: (in the first folder, in the second).
        Assert.Equal(
            (FirstEarly: (true, false), FirstLate: (true, false), Second: (false, true)),
            (FirstEarly: Where(firstEarly), FirstLate: Where(firstLate), Second: Where(second)));

        (bool InFirst, bool InSecond) Where(string marker) =>
            (firstText.Contains(marker, StringComparison.Ordinal), secondText.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_request_log_goes_through_the_node_s_own_logger()
    {
        // The request logging middleware writes through Log.Logger unless it is given a logger; the process-wide one is
        // silent now, so a request line in the node's file shows the middleware was pointed at the node's logger.
        string path = "/logown-" + Guid.NewGuid().ToString("N");
        await using (var node = RoleHost.Build("api", _first, "Yanki:Logging:MinimumLevel=Information"))
        {
            await node.StartAsync(CancellationToken.None);
            using var client = new HttpClient { BaseAddress = RoleHost.ClientAddress(node) };
            using HttpResponseMessage response = await client.GetAsync(new Uri(path, UriKind.Relative));
            await node.StopAsync(CancellationToken.None);
        }

        Assert.Contains($"\"RequestPath\":\"{path}\"", ReadClosedLog(_first), StringComparison.Ordinal);
    }

    private static void Write(ILogger logger, string marker) =>
        logger.Log(LogLevel.Error, new EventId(1), marker, exception: null, static (state, _) => state);

    /// <summary>
    /// The node's log files as text, each opened without sharing: the open fails while any logger still holds the file,
    /// so a node whose own logger was left open fails here instead of in a later clean-up.
    /// </summary>
    private static string ReadClosedLog(string dataDirectory)
    {
        var text = new System.Text.StringBuilder();
        foreach (string file in Directory.GetFiles(Path.Combine(dataDirectory, "logs"), "*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            using var reader = new StreamReader(stream);
            text.Append(reader.ReadToEnd());
        }

        return text.ToString();
    }
}
