using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Yanki.Cluster;

/// <summary>
/// M5 (m5-measure-load): the processor time of a run's own processes, read every 250 ms from each process's
/// <see cref="Process.TotalProcessorTime"/> (user + kernel, the process's own accounting; nothing of the system is
/// changed or read beyond the processes named). A process is named by its role in the run (<c>node-0</c>, <c>sql</c>,
/// <c>livekit</c>, <c>generator</c>) and found by its process id, so another package's <c>yanki</c> or the shared LocalDB's
/// <c>sqlservr</c> is never counted. Windows are given in UTC; the value of a window is cores (processor seconds over wall
/// seconds), interpolated linearly between the samples around its edges.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class CpuSampler : IAsyncDisposable
{
    private const int PeriodMs = 250;
    private readonly Dictionary<string, Process> _processes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(DateTime Utc, double Seconds)>> _samples = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    /// <summary>Adds a process by id under <paramref name="role"/> (ignored when the id is gone).</summary>
    public void Watch(string role, int pid)
    {
        try
        {
            Process process = Process.GetProcessById(pid);
            lock (_gate)
            {
                _processes[role] = process;
                _samples.TryAdd(role, []);
            }
        }
        catch (ArgumentException)
        {
            // Gone already.
        }
    }

    public void Start() => _loop = LoopAsync(_stop.Token);

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(PeriodMs));
        try
        {
            do
            {
                DateTime now = DateTime.UtcNow;
                lock (_gate)
                {
                    foreach ((string role, Process process) in _processes)
                    {
                        try
                        {
                            process.Refresh();
                            if (!process.HasExited)
                            {
                                _samples[role].Add((now, process.TotalProcessorTime.TotalSeconds));
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // Exited between the check and the read.
                        }
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    /// <summary>Cores <paramref name="role"/> used in [<paramref name="from"/>, <paramref name="to"/>); NaN without samples around it.</summary>
    public double Cores(string role, DateTime from, DateTime to)
    {
        lock (_gate)
        {
            if (!_samples.TryGetValue(role, out List<(DateTime Utc, double Seconds)>? list) || to <= from)
            {
                return double.NaN;
            }

            double? a = At(list, from);
            double? b = At(list, to);
            return a is { } x && b is { } y ? (y - x) / (to - from).TotalSeconds : double.NaN;
        }
    }

    /// <summary>Processor seconds <paramref name="role"/> used in the window.</summary>
    public double Seconds(string role, DateTime from, DateTime to) => Cores(role, from, to) * (to - from).TotalSeconds;

    private static double? At(List<(DateTime Utc, double Seconds)> list, DateTime at)
    {
        for (int i = 1; i < list.Count; i++)
        {
            if (list[i].Utc >= at && list[i - 1].Utc <= at)
            {
                (DateTime t0, double s0) = list[i - 1];
                (DateTime t1, double s1) = list[i];
                double span = (t1 - t0).TotalSeconds;
                return span <= 0 ? s1 : s0 + ((s1 - s0) * (at - t0).TotalSeconds / span);
            }
        }

        return null;
    }

    /// <summary>
    /// Writes <c>cpu</c>: per role, the cores of each named window and a one-second timeline (cores per second from the
    /// first sample).
    /// </summary>
    public void Write(Utf8JsonWriter json, IReadOnlyList<(string Name, DateTime From, DateTime To)> windows)
    {
        json.WriteStartObject("cpu");
        json.WriteString("source", "each process's TotalProcessorTime every 250 ms; cores = processor seconds / wall seconds");
        json.WriteNumber("logicalProcessors", Environment.ProcessorCount);
        json.WriteStartArray("windows");
        foreach ((string name, DateTime from, DateTime to) in windows)
        {
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("fromUtc", from);
            json.WriteString("toUtc", to);
            json.WriteNumber("seconds", Math.Round((to - from).TotalSeconds, 3));
            json.WriteStartObject("cores");
            foreach (string role in Roles())
            {
                double cores = Cores(role, from, to);
                if (double.IsNaN(cores))
                {
                    json.WriteNull(role);
                }
                else
                {
                    json.WriteNumber(role, Math.Round(cores, 3));
                }
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteStartObject("timelines");
        foreach (string role in Roles())
        {
            List<(DateTime Utc, double Seconds)> list;
            lock (_gate)
            {
                list = [.. _samples[role]];
            }

            json.WriteStartObject(role);
            json.WriteString("startUtc", list.Count > 0 ? list[0].Utc : DateTime.MinValue);
            json.WriteStartArray("coresPerSecond");
            if (list.Count > 1)
            {
                DateTime start = list[0].Utc;
                for (DateTime t = start; t + TimeSpan.FromSeconds(1) <= list[^1].Utc; t += TimeSpan.FromSeconds(1))
                {
                    json.WriteNumberValue(Math.Round(Cores(role, t, t + TimeSpan.FromSeconds(1)), 3));
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    /// <summary>A short console form of one window.</summary>
    public string Line(string name, DateTime from, DateTime to) =>
        name + ": " + string.Join(", ", Roles().Select(r => string.Create(CultureInfo.InvariantCulture, $"{r} {Cores(r, from, to):F2}"))) + " cores";

    private List<string> Roles()
    {
        lock (_gate)
        {
            return [.. _samples.Keys.Order(StringComparer.Ordinal)];
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            await _loop;
        }

        lock (_gate)
        {
            foreach (Process process in _processes.Values)
            {
                process.Dispose();
            }
        }

        _stop.Dispose();
    }
}
