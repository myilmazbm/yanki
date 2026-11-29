using System.Diagnostics;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>Latency summary of one run. All times in milliseconds.</summary>
internal sealed record RunResult(long Operations, long Errors, double Seconds, double[] Latencies, double[] Lag)
{
    public double Throughput => Operations / Seconds;

    public double P(double quantile) => Percentile(Latencies, quantile);

    public double LagP99 => Percentile(Lag, 0.99);

    public string Summary()
    {
        var text = FormattableString.Invariant(
            $"n={Operations} err={Errors} {Throughput:F0}/s p50={P(0.50):F2} p90={P(0.90):F2} p99={P(0.99):F2} p99.9={P(0.999):F2} max={P(1.0):F2} ms");
        if (Lag.Length > 0)
        {
            text += FormattableString.Invariant($" | generator lag p99={LagP99:F2} max={Percentile(Lag, 1.0):F2} ms");
        }

        if (Errors > 0)
        {
            text += " | first error: " + LoadDriver.FirstError;
        }

        return text;
    }

    /// <summary>Nearest-rank percentile; sorts a copy.</summary>
    public static double Percentile(double[] values, double quantile)
    {
        if (values.Length == 0)
        {
            return double.NaN;
        }

        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        var rank = (int)Math.Ceiling(quantile * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }
}

/// <summary>Open-loop and closed-loop drivers.</summary>
internal static class LoadDriver
{
    private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

    private static string? _firstError;

    /// <summary>The first operation failure seen by any run, for the report.</summary>
    public static string? FirstError => _firstError;

    private static void Record(Exception ex) =>
        Interlocked.CompareExchange(ref _firstError, ex.GetType().Name + ": " + ex.Message, null);

    /// <summary>
    /// Open loop: operation k is due at <c>start + k / rate</c> and is started at that moment whether
    /// or not earlier ones finished. Latency is measured from the due time, not the start time, so a
    /// stalled server shows up as latency instead of silently lowering the offered rate
    /// (no coordinated omission). The lag between due time and actual start is reported to prove the
    /// generator itself kept up.
    /// </summary>
    public static async Task<RunResult> OpenLoopAsync(
        double rate,
        TimeSpan duration,
        Func<long, CancellationToken, Task> operation,
        CancellationToken ct)
    {
        var total = (long)(rate * duration.TotalSeconds);
        var latencies = new double[total];
        var lag = new double[total];
        var tasks = new Task[total];
        long errors = 0;
        var start = Stopwatch.GetTimestamp();

        for (long k = 0; k < total; k++)
        {
            var due = start + (long)(k * Stopwatch.Frequency / rate);
            long now;
            while ((now = Stopwatch.GetTimestamp()) < due)
            {
                var waitMs = (due - now) * MsPerTick;
                if (waitMs > 20)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(waitMs - 16), ct);
                }
                else
                {
                    Thread.SpinWait(30);
                }
            }

            lag[k] = (now - due) * MsPerTick;
            var index = k;
            tasks[k] = Task.Run(
                async () =>
                {
                    try
                    {
                        await operation(index, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref errors);
                        Record(ex);
                    }

                    latencies[index] = (Stopwatch.GetTimestamp() - due) * MsPerTick;
                },
                ct);
        }

        await Task.WhenAll(tasks);
        var seconds = (Stopwatch.GetTimestamp() - start) * MsPerTick / 1000.0;
        return new RunResult(total, errors, seconds, latencies, lag);
    }

    /// <summary>Closed loop: <paramref name="workers"/> loops, each issuing the next operation when the last one returned.</summary>
    public static async Task<RunResult> ClosedLoopAsync(
        int workers,
        TimeSpan duration,
        Func<int, long, CancellationToken, Task> operation,
        CancellationToken ct)
    {
        var lists = new List<double>[workers];
        long errors = 0;
        var start = Stopwatch.GetTimestamp();
        var stopAt = start + (long)(duration.TotalSeconds * Stopwatch.Frequency);

        var tasks = Enumerable.Range(0, workers).Select(w => Task.Run(
            async () =>
            {
                var list = lists[w] = new List<double>(65536);
                long k = 0;
                while (Stopwatch.GetTimestamp() < stopAt)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        await operation(w, k++, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref errors);
                        Record(ex);
                    }

                    list.Add((Stopwatch.GetTimestamp() - t0) * MsPerTick);
                }
            },
            ct)).ToArray();

        await Task.WhenAll(tasks);
        var seconds = (Stopwatch.GetTimestamp() - start) * MsPerTick / 1000.0;
        var all = lists.SelectMany(l => l).ToArray();
        return new RunResult(all.Length, errors, seconds, all, []);
    }

    /// <summary>Runs <paramref name="operation"/> sequentially <paramref name="count"/> times on one caller.</summary>
    public static async Task<RunResult> SequentialAsync(int count, Func<int, CancellationToken, Task> operation, CancellationToken ct)
    {
        var latencies = new double[count];
        long errors = 0;
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            try
            {
                await operation(i, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors++;
                Record(ex);
            }

            latencies[i] = (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        }

        var seconds = (Stopwatch.GetTimestamp() - start) * MsPerTick / 1000.0;
        return new RunResult(count, errors, seconds, latencies, []);
    }
}
