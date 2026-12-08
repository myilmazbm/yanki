using System.Text;

namespace Yanki.IntegrationTests.Host;

/// <summary>
/// Keeps the last lines the test process wrote to stderr, still passing everything through, so a host that ends its
/// start with an exit code can name its cause in the test's own failure. yanki reports a failed start on stderr only
/// (<c>YankiCommandLine.ReportFailureAsync</c>); in a test run that is the test host's stderr, which the runner keeps
/// in the run's output, apart from the failing test, and not in the job's log.
/// </summary>
internal static class StandardErrorTail
{
    private const int MaxLines = 400;
    private const int MaxReportChars = 16_000;

    private static readonly Lock Gate = new();
    private static readonly Queue<(long Number, string Line)> Lines = new();
    private static long _written;
    private static int _installed;

    /// <summary>Wraps <see cref="Console.Error"/> once per process.</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 0)
        {
            Console.SetError(TextWriter.Synchronized(new TeeWriter(Console.Error)));
        }
    }

    /// <summary>The number of lines written so far: <see cref="Since"/> of it returns what comes after.</summary>
    public static long Mark()
    {
        lock (Gate)
        {
            return _written;
        }
    }

    /// <summary>
    /// The complete lines written to stderr after <paramref name="mark"/> (by any thread of the process: when several
    /// hosts start at once, another one's lines may be among them), at most the last <see cref="MaxReportChars"/> characters.
    /// </summary>
    public static string Since(long mark)
    {
        var text = new StringBuilder();
        lock (Gate)
        {
            foreach ((long number, string line) in Lines)
            {
                if (number > mark)
                {
                    text.AppendLine(line);
                }
            }
        }

        return text.Length <= MaxReportChars ? text.ToString() : "..." + text.ToString(text.Length - MaxReportChars, MaxReportChars);
    }

    private static void Add(string line)
    {
        lock (Gate)
        {
            Lines.Enqueue((++_written, line));
            while (Lines.Count > MaxLines)
            {
                Lines.Dequeue();
            }
        }
    }

    private sealed class TeeWriter(TextWriter inner) : TextWriter
    {
        private readonly StringBuilder _line = new();

        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            inner.Write(value);
            if (value == '\n')
            {
                Add(_line.ToString().TrimEnd('\r'));
                _line.Clear();
            }
            else
            {
                _line.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            foreach (char c in value)
            {
                Write(c);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            for (int i = index; i < index + count; i++)
            {
                Write(buffer[i]);
            }
        }

        public override void Flush() => inner.Flush();
    }
}
