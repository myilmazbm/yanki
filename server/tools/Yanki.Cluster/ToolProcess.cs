using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace Yanki.Cluster;

/// <summary>
/// Runs one of the sibling tools (<c>yanki-wsload</c>, <c>yanki-seed</c>) with an optional processor mask; its output
/// goes to a log file in the run folder and, prefixed, to the console. The run secret and the connection string reach
/// it through the environment only. It runs in the driver's kill-on-close job (<see cref="Native.JoinToolJob"/>), so a
/// driver that is killed leaves no load generator behind.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ToolProcess : IDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _log;
    private readonly Task _pump;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ToolProcess(Process process, StreamWriter log, string prefix, bool echo)
    {
        _process = process;
        _log = log;
        _pump = Task.WhenAll(PumpAsync(process.StandardOutput, prefix, echo), PumpAsync(process.StandardError, prefix, echo));
    }

    public int Id => _process.Id;

    public Process Process => _process;

    public static ToolProcess Start(string tool, IEnumerable<string> arguments, string logPath, ulong? affinity, IReadOnlyDictionary<string, string>? environment = null, bool echo = true)
    {
        // "node" is the Node.js on the PATH (the passengers' chat-probe bundle); the rest are this build's tools.
        var start = new ProcessStartInfo(tool == "node" ? "node" : NodeHost.Program(tool))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach ((string key, string value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[key] = value;
        }

        Process process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} did not start.");
        try
        {
            Native.JoinToolJob(process);
        }
        catch (InvalidOperationException)
        {
            process.Kill();
            process.Dispose();
            throw;
        }

        if (affinity is { } mask)
        {
            process.ProcessorAffinity = checked((IntPtr)(long)mask);
        }

        var log = new StreamWriter(logPath, append: true) { AutoFlush = true };
        return new ToolProcess(process, log, tool, echo);
    }

    public static async Task<int> RunAsync(string tool, IEnumerable<string> arguments, string logPath, ulong? affinity, IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        using ToolProcess process = Start(tool, arguments, logPath, affinity, environment);
        return await process.WaitAsync(cancellationToken);
    }

    public async Task<int> WaitAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _process.Kill(entireProcessTree: true);
            throw;
        }

        await _pump;
        return _process.ExitCode;
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
        }

        _process.Dispose();
        _log.Dispose();
        _gate.Dispose();
    }

    private async Task PumpAsync(StreamReader reader, string prefix, bool echo)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            await _gate.WaitAsync();
            try
            {
                await _log.WriteLineAsync(line);
            }
            finally
            {
                _gate.Release();
            }

            if (echo)
            {
                await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"  [{prefix}] {line}"));
            }
        }
    }
}
