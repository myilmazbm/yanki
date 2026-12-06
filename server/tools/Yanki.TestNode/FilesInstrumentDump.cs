using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Yanki.Core.Diagnostics;

namespace Yanki.TestNode;

/// <summary>
/// The files module's instruments (meter <c>Yanki.Files</c>) for M4's line-8 measurement (<c>--testnode-files-dump
/// &lt;file&gt;</c>): the node's instrument dump listens to the M2 and M3 meters only, so the scan durations, the
/// verdicts and the stalled parts of a run are collected here, in the same process, and written when the node has
/// stopped. Every scan duration is kept with its end time (a run scans a few hundred files), so the measurement can cut
/// them by phase. Tags come from the product's closed sets; nothing names a user, a file or a conversation.
/// </summary>
internal sealed class FilesInstrumentDump : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, double> _counters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(DateTime Utc, double Ms)>> _histograms = new(StringComparer.Ordinal);
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    /// <summary>The node's file share status over the run (written with the instruments).</summary>
    public ShareStatusRecorder Share { get; } = new();

    public FilesInstrumentDump()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == YankiInstruments.Meters.Files)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    /// <summary>Writes every series (<c>yanki-testnode-files/1</c>).</summary>
    public void Write(string path)
    {
        using FileStream file = File.Create(path);
        using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
        lock (_gate)
        {
            json.WriteStartObject();
            json.WriteString("format", "yanki-testnode-files/1");
            json.WriteString("startedUtc", _startedUtc);
            json.WriteString("writtenUtc", DateTime.UtcNow);
            json.WriteStartObject("counters");
            foreach ((string key, double value) in _counters.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                json.WriteNumber(key, value);
            }

            json.WriteEndObject();
            json.WriteStartObject("histograms");
            foreach ((string key, List<(DateTime Utc, double Ms)> samples) in _histograms.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                json.WriteStartObject(key);
                json.WriteNumber("count", samples.Count);
                json.WriteString("columns", "endUtc, ms");
                json.WriteStartArray("samples");
                foreach ((DateTime utc, double ms) in samples)
                {
                    json.WriteStartArray();
                    json.WriteStringValue(utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                    json.WriteNumberValue(Math.Round(ms, 3));
                    json.WriteEndArray();
                }

                json.WriteEndArray();
                json.WriteEndObject();
            }

            json.WriteEndObject();
            Share.Write(json);
            json.WriteEndObject();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _listener.Dispose();

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string key = instrument.Name;
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            key += string.Create(CultureInfo.InvariantCulture, $"|{tag.Key}={tag.Value}");
        }

        DateTime now = DateTime.UtcNow;
        lock (_gate)
        {
            if (instrument is Histogram<double> or Histogram<long>)
            {
                if (!_histograms.TryGetValue(key, out List<(DateTime, double)>? samples))
                {
                    samples = [];
                    _histograms[key] = samples;
                }

                samples.Add((now, value));
            }
            else
            {
                _counters[key] = _counters.GetValueOrDefault(key) + value;
            }
        }
    }
}
