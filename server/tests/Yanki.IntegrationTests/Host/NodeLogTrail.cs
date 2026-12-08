using Xunit.Abstractions;
using Yanki.Testing;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// The log files of chosen nodes, written into the test's output on request: for a test that passes only after it met an
/// answer it had to try again, so the run says which cause the nodes logged. A failing test needs nothing of this: every
/// failing test of the suite gets its nodes' lines appended to its output by <see cref="NodeTrailFramework"/>.
/// </summary>
/// <remarks>The lines, their bounds and the guard against secrets are <see cref="NodeTrail.ReadLines"/>'s.</remarks>
internal sealed class NodeLogTrail(ITestOutputHelper output)
{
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

    /// <summary>Writes every watched node's log into the test's output now (once per test).</summary>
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
            foreach (string line in NodeTrail.ReadLines(name, directory))
            {
                output.WriteLine(line);
            }
        }
    }
}
