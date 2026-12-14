using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Yanki.Core.Diagnostics;

namespace Yanki.Realtime.Diagnostics;

/// <summary>
/// The in-process listener that dumps the M2 instruments at the end of a run (docs/m2-plan.md section 6:
/// server instruments are diagnostic and dumped into the run report). Listens to every meter of
/// <see cref="YankiInstruments.Meters"/>, sums counters and keeps a log-bucketed histogram per instrument and
/// tag set; <see cref="ToJson"/> writes the totals. Diagnostic only: no exit number is read from it.
/// </summary>
/// <remarks>
/// Not started by default: a listener costs a little on every measurement (no allocation once a tag set was
/// seen). A load or chaos run, or a test, creates one for the run and disposes it at the end. Tag values come
/// from closed sets, so the dump carries no ids. Thread-safe.
/// </remarks>
public sealed class YankiInstrumentDump : IDisposable
{
    private static readonly HashSet<string> MeterNames =
    [
        YankiInstruments.Meters.Realtime,
        YankiInstruments.Meters.Cluster,
        YankiInstruments.Meters.Chat,
        YankiInstruments.Meters.Data,
        YankiInstruments.Meters.Identity,
        YankiInstruments.Meters.Search,

        // M5 (m5-integration): idle on a node without calls or push; a load run of calls reads them.
        YankiInstruments.Meters.Media,
        YankiInstruments.Meters.Push,
        YankiInstruments.Meters.CallJobs,
    ];

    /// <summary>The instrument name of the dump's runtime element (<see cref="Runtime"/>); it carries no count or sum of its own.</summary>
    public const string RuntimeElement = "yanki.runtime";

    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<Instrument, Series[]> _series = new();
    private readonly Lock _insert = new();

    /// <summary>Starts listening to every published and future Yanki instrument.</summary>
    public YankiInstrumentDump()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (MeterNames.Contains(instrument.Meter.Name))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    /// <summary>Sum of a counter over every tag set, or over the tag sets that carry <paramref name="tag"/>.</summary>
    public double Total(string instrumentName, KeyValuePair<string, string>? tag = null)
    {
        double total = 0;
        foreach (KeyValuePair<Instrument, Series[]> pair in _series)
        {
            if (pair.Key.Name != instrumentName)
            {
                continue;
            }

            foreach (Series series in pair.Value)
            {
                if (tag is null || series.HasTag(tag.Value))
                {
                    total += series.Sum;
                }
            }
        }

        return total;
    }

    /// <summary>
    /// The process's runtime monitor (collections, thread pool, pause detector); when set, <see cref="ToJson"/> ends the
    /// array with one element named <see cref="RuntimeElement"/> whose <c>runtime</c> object holds it.
    /// </summary>
    public RuntimeMonitor? Runtime { get; set; }

    /// <summary>
    /// Every series as JSON: instrument, tags, count, sum, and for histograms min, max, p50, p99; then, with a
    /// <see cref="Runtime"/>, the runtime element (same shape, count and sum 0, plus <c>runtime</c>).
    /// </summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (Series series in _series.Values.SelectMany(static s => s).OrderBy(static s => s.Key, StringComparer.Ordinal))
            {
                series.Write(writer);
            }

            if (Runtime is { } runtime)
            {
                writer.WriteStartObject();
                writer.WriteString("instrument", RuntimeElement);
                writer.WriteStartObject("tags");
                writer.WriteEndObject();
                writer.WriteNumber("count", 0);
                writer.WriteNumber("sum", 0);
                writer.WriteStartObject("runtime");
                runtime.WriteTo(writer);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <inheritdoc />
    public void Dispose() => _listener.Dispose();

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        Series[] known = _series.GetOrAdd(instrument, static _ => []);
        foreach (Series series in known)
        {
            if (series.Matches(tags))
            {
                series.Add(value);
                return;
            }
        }

        Series added;
        lock (_insert)
        {
            known = _series[instrument];
            foreach (Series series in known)
            {
                if (series.Matches(tags))
                {
                    series.Add(value);
                    return;
                }
            }

            added = new Series(instrument.Name, instrument is Histogram<double> or Histogram<long>, tags);
            _series[instrument] = [.. known, added];
        }

        added.Add(value);
    }

    private sealed class Series
    {
        // Log-bucketed: 8 buckets per power of two from 2^-10; relative error about 9 %.
        private const int BucketsPerOctave = 8;
        private const int MinExponent = -10;
        private const int BucketCount = 40 * BucketsPerOctave;

        private readonly Lock _gate = new();
        private readonly string[] _tagKeys;
        private readonly object?[] _tagValues;
        private readonly long[]? _buckets;
        private long _count;
        private double _sum;
        private double _min = double.MaxValue;
        private double _max = double.MinValue;

        public Series(string instrument, bool histogram, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            Instrument = instrument;
            _buckets = histogram ? new long[BucketCount] : null;
            _tagKeys = new string[tags.Length];
            _tagValues = new object?[tags.Length];
            var key = new StringBuilder(instrument);
            for (int i = 0; i < tags.Length; i++)
            {
                _tagKeys[i] = tags[i].Key;
                _tagValues[i] = tags[i].Value;
                key.Append('|').Append(tags[i].Key).Append('=').Append(Convert.ToString(tags[i].Value, CultureInfo.InvariantCulture));
            }

            Key = key.ToString();
        }

        public string Key { get; }

        public string Instrument { get; }

        public double Sum
        {
            get
            {
                lock (_gate)
                {
                    return _sum;
                }
            }
        }

        public bool Matches(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (tags.Length != _tagKeys.Length)
            {
                return false;
            }

            for (int i = 0; i < tags.Length; i++)
            {
                if (!string.Equals(tags[i].Key, _tagKeys[i], StringComparison.Ordinal) || !Equals(tags[i].Value, _tagValues[i]))
                {
                    return false;
                }
            }

            return true;
        }

        public bool HasTag(KeyValuePair<string, string> tag)
        {
            for (int i = 0; i < _tagKeys.Length; i++)
            {
                if (_tagKeys[i] == tag.Key && Convert.ToString(_tagValues[i], CultureInfo.InvariantCulture) == tag.Value)
                {
                    return true;
                }
            }

            return false;
        }

        public void Add(double value)
        {
            lock (_gate)
            {
                _count++;
                _sum += value;
                if (_buckets is not null)
                {
                    _min = Math.Min(_min, value);
                    _max = Math.Max(_max, value);
                    _buckets[Bucket(value)]++;
                }
            }
        }

        public void Write(Utf8JsonWriter writer)
        {
            lock (_gate)
            {
                writer.WriteStartObject();
                writer.WriteString("instrument", Instrument);
                writer.WriteStartObject("tags");
                for (int i = 0; i < _tagKeys.Length; i++)
                {
                    writer.WriteString(_tagKeys[i], Convert.ToString(_tagValues[i], CultureInfo.InvariantCulture));
                }

                writer.WriteEndObject();
                writer.WriteNumber("count", _count);
                writer.WriteNumber("sum", _sum);
                if (_buckets is not null && _count > 0)
                {
                    writer.WriteNumber("min", _min);
                    writer.WriteNumber("max", _max);
                    writer.WriteNumber("p50", Quantile(0.50));
                    writer.WriteNumber("p99", Quantile(0.99));
                }

                writer.WriteEndObject();
            }
        }

        private double Quantile(double q)
        {
            long rank = (long)Math.Ceiling(q * _count);
            long seen = 0;
            for (int i = 0; i < _buckets!.Length; i++)
            {
                seen += _buckets[i];
                if (seen >= rank)
                {
                    return Math.Min(_max, UpperBound(i));
                }
            }

            return _max;
        }

        private static int Bucket(double value)
        {
            if (value <= 0 || double.IsNaN(value))
            {
                return 0;
            }

            int index = (int)Math.Ceiling((Math.Log2(value) - MinExponent) * BucketsPerOctave);
            return Math.Clamp(index, 0, BucketCount - 1);
        }

        private static double UpperBound(int bucket) => Math.Pow(2, ((double)bucket / BucketsPerOctave) + MinExponent);
    }
}
