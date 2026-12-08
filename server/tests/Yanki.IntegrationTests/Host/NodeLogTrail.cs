using System.Globalization;
using Xunit.Abstractions;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The log files of the nodes a test starts, written into the test's own output only when the test fails, so the result
/// file the job already uploads carries what each node said (a node's log otherwise stays in its data directory on the
/// runner and is deleted with it). A passing test writes nothing, unless it calls <see cref="Write"/> because it passed
/// only after trying an answer again. Use it from an exception filter, which runs before the
/// test's <c>finally</c> disposes the nodes and deletes their folders:
/// <code>
/// try { ... }
/// catch (Exception) when (trail.WriteOnFailure()) { throw; }
/// finally { dispose the nodes }
/// </code>
/// </summary>
/// <remarks>
/// What a node writes there is what it writes in production at the level the test gives it (warnings and above for the
/// upload nodes): event lines, the request line of a 5xx (method, path, status, time; never a header, so never a token),
/// exception types and messages. The product logs no token, password or connection string; <see cref="LooksSecret"/> is a
/// last guard that drops a line which would carry one anyway. At most <see cref="MaxLinesPerNode"/> lines per node (the
/// last ones: the failure is at the end) and <see cref="MaxLineChars"/> characters per line.
/// </remarks>
internal sealed class NodeLogTrail(ITestOutputHelper output)
{
    /// <summary>Lines kept per node (the last ones).</summary>
    public const int MaxLinesPerNode = 200;

    /// <summary>Characters kept per line (an exception's stack can be long).</summary>
    public const int MaxLineChars = 4000;

    private readonly List<(string Name, string Directory)> _nodes = [];
    private int _written;

    /// <summary>Watches the log folder <paramref name="logDirectory"/> of node <paramref name="name"/>.</summary>
    public void Watch(string name, string logDirectory)
    {
        lock (_nodes)
        {
            _nodes.Add((name, logDirectory));
        }
    }

    /// <summary>
    /// Writes every watched node's log into the test's output (once per test) and returns false, so an exception filter
    /// that calls it lets the failure go on unchanged.
    /// </summary>
    public bool WriteOnFailure()
    {
        Write();
        return false;
    }

    /// <summary>
    /// Writes every watched node's log into the test's output now (once per test): for a test that passes only after it
    /// met an answer it had to try again, so the run says which cause the nodes logged.
    /// </summary>
    public void Write()
    {
        if (Interlocked.Exchange(ref _written, 1) != 0)
        {
            return;
        }

        (string Name, string Directory)[] nodes;
        lock (_nodes)
        {
            nodes = [.. _nodes];
        }

        foreach ((string name, string directory) in nodes)
        {
            foreach (string line in Read(name, directory))
            {
                output.WriteLine(line);
            }
        }
    }

    /// <summary>The lines <see cref="WriteOnFailure"/> writes for one node, each prefixed with the node's name.</summary>
    internal static List<string> Read(string name, string directory)
    {
        var lines = new List<string>();
        if (!Directory.Exists(directory))
        {
            lines.Add($"{name}: no log folder");
            return lines;
        }

        var tail = new Queue<string>(MaxLinesPerNode);
        int total = 0;
        int dropped = 0;
        foreach (string file in Directory.GetFiles(directory, "*.log").Order(StringComparer.Ordinal))
        {
            try
            {
                // The node is still running: its sink holds the file open for writing.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (LooksSecret(line))
                    {
                        dropped++;
                        continue;
                    }

                    total++;
                    if (tail.Count == MaxLinesPerNode)
                    {
                        tail.Dequeue();
                    }

                    tail.Enqueue(line.Length > MaxLineChars ? string.Concat(line.AsSpan(0, MaxLineChars), "...") : line);
                }
            }
            catch (IOException ex)
            {
                lines.Add($"{name}: log not readable ({ex.GetType().Name})");
            }
        }

        lines.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"--- {name}: the last {tail.Count} of {total} log lines{(dropped > 0 ? $"; {dropped} dropped as possibly secret" : string.Empty)} ---"));
        lines.AddRange(tail.Select(line => name + ": " + line));
        return lines;
    }

    /// <summary>A line that names a credential: never written, whatever wrote it.</summary>
    internal static bool LooksSecret(string line) =>
        line.Contains("Password=", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Pwd=", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Bearer ", StringComparison.OrdinalIgnoreCase);
}
