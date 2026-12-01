using System.Diagnostics.Metrics;
using Yanki.Core.Operations;

namespace Yanki.Server.Diagnostics.Metrics;

/// <summary>
/// The node's always-on listener behind <c>metrics_1m</c> (T11). It enables only the instruments of
/// <see cref="MinuteSeriesCatalog"/>; each enabled instrument carries its routes as the listener state, so a measurement
/// costs a tag check per route, a short lock and a few additions: no dictionary lookup, no allocation, no clock read.
/// <see cref="Rotate"/> (once a minute, from <see cref="MinuteMetricsService"/>) reads the observable instruments, takes
/// every series' minute and starts the next.
/// </summary>
/// <remarks>Thread-safe. Measurements of instruments outside the catalog are never delivered to it.</remarks>
public sealed class MinuteMetricsCollector : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Dictionary<(string Meter, string Instrument), MinuteSeries[]> _catalog;
    private readonly Dictionary<string, SeriesState> _states = new(StringComparer.Ordinal);
    private readonly Lock _rotation = new();
    private bool _started;

    /// <summary>Creates a collector for <paramref name="series"/> (the catalog in production). Call <see cref="Start"/>.</summary>
    public MinuteMetricsCollector(IReadOnlyList<MinuteSeries> series)
    {
        ArgumentNullException.ThrowIfNull(series);
        foreach (MinuteSeries s in series)
        {
            if (s.Name.Length > MinuteSeriesCatalog.MaxNameLength || s.Name.Any(static c => c > 127))
            {
                throw new ArgumentException($"Series name '{s.Name}' is not ASCII within {MinuteSeriesCatalog.MaxNameLength} characters.", nameof(series));
            }

            if (!_states.TryAdd(s.Name, new SeriesState(s)))
            {
                throw new ArgumentException($"Series name '{s.Name}' is not unique.", nameof(series));
            }
        }

        _catalog = series
            .GroupBy(static s => (s.Meter, s.Instrument))
            .ToDictionary(static g => g.Key, static g => g.ToArray());

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (_catalog.TryGetValue((instrument.Meter.Name, instrument.Name), out MinuteSeries[]? routes))
            {
                listener.EnableMeasurementEvents(instrument, Array.ConvertAll(routes, s => _states[s.Name]));
            }
        };
        _listener.SetMeasurementEventCallback<double>(static (_, value, tags, state) => Record(state, value, tags));
        _listener.SetMeasurementEventCallback<float>(static (_, value, tags, state) => Record(state, value, tags));
        _listener.SetMeasurementEventCallback<long>(static (_, value, tags, state) => Record(state, value, tags));
        _listener.SetMeasurementEventCallback<int>(static (_, value, tags, state) => Record(state, value, tags));
        _listener.SetMeasurementEventCallback<short>(static (_, value, tags, state) => Record(state, value, tags));
        _listener.SetMeasurementEventCallback<byte>(static (_, value, tags, state) => Record(state, value, tags));
        _listener.SetMeasurementEventCallback<decimal>(static (_, value, tags, state) => Record(state, (double)value, tags));
    }

    /// <summary>Starts listening (idempotent): instruments created before and after are both picked up.</summary>
    public void Start()
    {
        lock (_rotation)
        {
            if (!_started)
            {
                _started = true;
                _listener.Start();
            }
        }
    }

    /// <summary>
    /// Ends the minute that started at <paramref name="bucket"/>: reads the observable instruments, then returns one row
    /// per series that has something to say (a distribution or total with measurements; every level, gauge and increase)
    /// and resets the minute. <paramref name="nodeId"/> goes into every row.
    /// </summary>
    public IReadOnlyList<MetricRow> Rotate(DateTime bucket, string nodeId)
    {
        lock (_rotation)
        {
            _listener.RecordObservableInstruments();
            var rows = new List<MetricRow>(_states.Count);
            foreach (SeriesState state in _states.Values)
            {
                if (state.TakeMinute(bucket, nodeId) is { } row)
                {
                    rows.Add(row);
                }
            }

            return rows;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _listener.Dispose();

    private static void Record(object? state, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (state is not SeriesState[] routes)
        {
            return;
        }

        foreach (SeriesState route in routes)
        {
            if (route.Matches(tags))
            {
                route.Add(value * route.Series.Scale);
            }
        }
    }

    /// <summary>One series' running minute.</summary>
    private sealed class SeriesState
    {
        private readonly Lock _gate = new();
        private readonly int[]? _buckets;
        private long _count;
        private double _sum;
        private double _min;
        private double _max;

        // Level: the running level (kept across minutes). Gauge and Increase: this observation's total.
        private double _level;
        private double _observed;
        private double? _previousTotal;

        public SeriesState(MinuteSeries series)
        {
            Series = series;
            _buckets = series.Kind == MinuteSeriesKind.Distribution ? new int[LogBuckets.Count] : null;
            Reset();
        }

        public MinuteSeries Series { get; }

        public bool Matches(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (Series.TagKey is not { } key)
            {
                return true;
            }

            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (string.Equals(tag.Key, key, StringComparison.Ordinal))
                {
                    return Series.TagFilter?.Invoke(tag.Value) ?? true;
                }
            }

            return Series.TagFilter?.Invoke(null) ?? false;
        }

        public void Add(double value)
        {
            if (!double.IsFinite(value))
            {
                return;
            }

            lock (_gate)
            {
                switch (Series.Kind)
                {
                    case MinuteSeriesKind.Distribution:
                        _count++;
                        _sum += value;
                        _min = Math.Min(_min, value);
                        _max = Math.Max(_max, value);
                        _buckets![LogBuckets.IndexOf(value)]++;
                        break;
                    case MinuteSeriesKind.Total:
                        _count++;
                        _sum += value;
                        break;
                    case MinuteSeriesKind.Occurrences:
                        _count++;
                        _sum += 1d;
                        break;
                    case MinuteSeriesKind.Level:
                        _count++;
                        _level += value;
                        _min = Math.Min(_min, _level);
                        _max = Math.Max(_max, _level);
                        break;
                    case MinuteSeriesKind.Gauge:
                    case MinuteSeriesKind.Increase:
                        _observed += value;
                        _count++;
                        break;
                }
            }
        }

        public MetricRow? TakeMinute(DateTime bucket, string nodeId)
        {
            lock (_gate)
            {
                try
                {
                    return Series.Kind switch
                    {
                        MinuteSeriesKind.Distribution when _count > 0 => new MetricRow(
                            bucket, nodeId, Series.Name, _count, _sum, _min, _max,
                            Percentile(0.50), Percentile(0.95), Percentile(0.99)),
                        MinuteSeriesKind.Total or MinuteSeriesKind.Occurrences when _count > 0 => new MetricRow(
                            bucket, nodeId, Series.Name, _count, _sum, _sum, _sum, null, null, null),
                        MinuteSeriesKind.Level => new MetricRow(bucket, nodeId, Series.Name, _count, _level, _min, _max, null, null, null),
                        MinuteSeriesKind.Gauge when _count > 0 => new MetricRow(
                            bucket, nodeId, Series.Name, 1, _observed, _observed, _observed, null, null, null),
                        MinuteSeriesKind.Increase when _count > 0 => Increase(bucket, nodeId),
                        _ => null,
                    };
                }
                finally
                {
                    Reset();
                }
            }
        }

        /// <summary>Starts a minute; a level's range starts at its current value.</summary>
        private void Reset()
        {
            _count = 0;
            _sum = 0d;
            _observed = 0d;
            _min = Series.Kind == MinuteSeriesKind.Level ? _level : double.PositiveInfinity;
            _max = Series.Kind == MinuteSeriesKind.Level ? _level : double.NegativeInfinity;
            if (_buckets is not null)
            {
                Array.Clear(_buckets);
            }
        }

        private MetricRow? Increase(DateTime bucket, string nodeId)
        {
            double total = _observed;
            double? previous = _previousTotal;
            _previousTotal = total;

            // The first observation has nothing to compare with; a total that went down (a counter reset) starts over.
            if (previous is not { } before || total < before)
            {
                return null;
            }

            double increase = total - before;
            return new MetricRow(bucket, nodeId, Series.Name, 1, increase, increase, increase, null, null, null);
        }

        private double Percentile(double quantile)
        {
            long rank = Math.Max(1L, (long)Math.Ceiling(quantile * _count));
            long seen = 0;
            for (int i = 0; i < _buckets!.Length; i++)
            {
                seen += _buckets[i];
                if (seen >= rank)
                {
                    return Math.Clamp(LogBuckets.Midpoint(i), _min, _max);
                }
            }

            return _max;
        }
    }
}

/// <summary>
/// The histogram buckets of a distribution: eight per power of two (bucket width at most 12.5 %, so a percentile is
/// within about 6 % of the true value) from 2^-10 to 2^22 (about 1 µs to 70 minutes in ms), plus one bucket for zero and
/// below. The index comes from the double's exponent and top mantissa bits: no logarithm per measurement.
/// </summary>
internal static class LogBuckets
{
    private const int MinExponent = -10;
    private const int MaxExponent = 21;
    private const int PerOctave = 8;

    /// <summary>The number of buckets.</summary>
    public const int Count = 1 + ((MaxExponent - MinExponent + 1) * PerOctave);

    /// <summary>The bucket of <paramref name="value"/>.</summary>
    public static int IndexOf(double value)
    {
        if (!(value > 0d))
        {
            return 0;
        }

        long bits = BitConverter.DoubleToInt64Bits(value);
        int exponent = (int)((bits >> 52) & 0x7FF) - 1023;
        if (exponent < MinExponent)
        {
            return 1;
        }

        if (exponent > MaxExponent)
        {
            return Count - 1;
        }

        int sub = (int)((bits >> 49) & 0x7);
        return 1 + ((exponent - MinExponent) * PerOctave) + sub;
    }

    /// <summary>The middle of bucket <paramref name="index"/> (0 for the zero bucket).</summary>
    public static double Midpoint(int index)
    {
        if (index <= 0)
        {
            return 0d;
        }

        int offset = index - 1;
        int exponent = (offset / PerOctave) + MinExponent;
        int sub = offset % PerOctave;
        return Math.ScaleB(1d + ((sub + 0.5d) / PerOctave), exponent);
    }
}
