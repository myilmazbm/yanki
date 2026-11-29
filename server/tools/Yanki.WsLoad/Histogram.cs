using System.Diagnostics;
using System.Numerics;

namespace Yanki.WsLoad;

/// <summary>
/// A log-linear latency histogram over 1 µs – 60 s with 2,048 sub-buckets per power of two (at least three
/// significant digits, as <c>docs/load-tools.md</c> requires). Recording is lock-free: a few stripes of counters,
/// chosen by the current processor, so receive loops on many cores do not contend on one cache line.
/// </summary>
internal sealed class Histogram
{
    private const int SubBuckets = 2048;
    private const int Half = SubBuckets / 2;
    private const long MaxMicros = 60_000_000;
    private static readonly int BucketCount = Index(MaxMicros) + 1;
    private static readonly int StripeCount = Math.Clamp(Environment.ProcessorCount, 1, 8);

    private readonly long[][] _stripes;
    private long _count;
    private long _maxMicros;
    private long _overflow;

    public Histogram()
    {
        _stripes = new long[StripeCount][];
        for (int i = 0; i < StripeCount; i++)
        {
            _stripes[i] = new long[BucketCount];
        }
    }

    public long Count => Interlocked.Read(ref _count);

    /// <summary>Records a duration given in <see cref="Stopwatch"/> ticks.</summary>
    public void RecordTicks(long ticks) => RecordMicros(ticks <= 0 ? 0 : (long)(ticks * 1_000_000.0 / Stopwatch.Frequency));

    public void RecordMicros(long micros)
    {
        if (micros < 0)
        {
            micros = 0;
        }

        if (micros > MaxMicros)
        {
            Interlocked.Increment(ref _overflow);
        }

        long clamped = Math.Min(micros, MaxMicros);
        long[] stripe = _stripes[Thread.GetCurrentProcessorId() % StripeCount];
        Interlocked.Increment(ref stripe[Index(clamped)]);
        Interlocked.Increment(ref _count);
        long seen = Interlocked.Read(ref _maxMicros);
        while (micros > seen)
        {
            long previous = Interlocked.CompareExchange(ref _maxMicros, micros, seen);
            if (previous == seen)
            {
                break;
            }

            seen = previous;
        }
    }

    /// <summary>The value (ms) at or below which <paramref name="percentile"/> % of the samples lie; NaN when empty.</summary>
    public double PercentileMs(double percentile)
    {
        long[] merged = Merge();
        long total = 0;
        foreach (long value in merged)
        {
            total += value;
        }

        if (total == 0)
        {
            return double.NaN;
        }

        long rank = Math.Max(1, (long)Math.Ceiling(percentile / 100.0 * total));
        long running = 0;
        for (int i = 0; i < merged.Length; i++)
        {
            running += merged[i];
            if (running >= rank)
            {
                return Math.Min(UpperMicros(i), Interlocked.Read(ref _maxMicros)) / 1000.0;
            }
        }

        return Interlocked.Read(ref _maxMicros) / 1000.0;
    }

    public double MaxMs => Count == 0 ? double.NaN : Interlocked.Read(ref _maxMicros) / 1000.0;

    private long[] Merge()
    {
        var merged = new long[BucketCount];
        foreach (long[] stripe in _stripes)
        {
            for (int i = 0; i < stripe.Length; i++)
            {
                merged[i] += Interlocked.Read(ref stripe[i]);
            }
        }

        return merged;
    }

    internal static int Index(long micros)
    {
        if (micros < SubBuckets)
        {
            return (int)micros;
        }

        int shift = 63 - BitOperations.LeadingZeroCount((ulong)micros) - 10;
        return SubBuckets + ((shift - 1) * Half) + (int)((micros >> shift) - Half);
    }

    internal static long UpperMicros(int index)
    {
        if (index < SubBuckets)
        {
            return index;
        }

        int shift = ((index - SubBuckets) / Half) + 1;
        long sub = ((index - SubBuckets) % Half) + Half;
        return ((sub + 1) << shift) - 1;
    }
}
